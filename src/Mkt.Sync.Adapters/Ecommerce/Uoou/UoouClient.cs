using System.Globalization;
using System.Net;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Uoou;

internal sealed record UoouProductInfo(
    string? Slug,
    string? Ean,
    string? Brand,
    IReadOnlyList<EcommerceCategory> Categories);

/// <summary>
/// REST v1. O token não rotaciona. O limitador é do token: 3/s e 180/min.
/// </summary>
internal sealed class UoouClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly string _channelCode;
    private readonly RateGate _rate = new(new RateLimits(
        Capacity: UoouRules.MaxRequestsPerSecond,
        RefillPerSecond: UoouRules.MaxRequestsPerSecond,
        MaxPerMinute: UoouRules.MaxRequestsPerMinute,
        Safety: UoouRules.RateSafety));
    private readonly SemaphoreSlim _taxonGate = new(1, 1);
    private readonly object _cache = new();
    private readonly Dictionary<string, UoouProductInfo?> _products = new(StringComparer.Ordinal);
    private Dictionary<string, (string Name, string? Path)>? _taxons;
    private DateTime _taxonsExpireAt;

    public UoouClient(HttpClient http, string apiBase, string token, string channelCode)
    {
        _http = http;
        _baseUrl = apiBase.TrimEnd('/');
        _token = UoouRules.NormalizeToken(token);
        _channelCode = UoouRules.NormalizeChannelCode(channelCode);
        if (_token.Length == 0)
            throw new InvalidOperationException("Token de integração da Uoou não configurado.");
        if (_channelCode.Length == 0)
            throw new InvalidOperationException("channelCode da Uoou ausente.");
    }

    public async Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < UoouRules.MaxRetries; attempt++)
        {
            try
            {
                await _rate.AcquireAsync(cancellationToken);
                var (status, body, retryAfter) = await ExchangeAsync(path, cancellationToken);
                NoteOutcome(status, retryAfter);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException(
                        status == HttpStatusCode.Forbidden
                            ? "Usuário da API Uoou sem permissão para este recurso (HTTP 403)." + Suffix(body)
                            : "Token da Uoou inválido (HTTP " + (int)status + ")." + Suffix(body));
                }

                if (IsSuccess(status))
                    return ParseJson(body);

                var retryable = status == HttpStatusCode.RequestTimeout || (int)status == 429 || (int)status >= 500;
                if (!retryable || attempt == UoouRules.MaxRetries - 1)
                    throw new InvalidOperationException("Uoou respondeu HTTP " + (int)status + " para " + path + "." + Suffix(body));

                await Task.Delay(UoouRules.RetryWait((int)status == 429, retryAfter, attempt), cancellationToken);
            }
            catch (Exception error) when (ShouldRetry(error, cancellationToken))
            {
                if (attempt == UoouRules.MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException;
                    throw new InvalidOperationException(
                        aborted ? "Tempo esgotado ao consultar a API da Uoou." : "Falha ao contatar a Uoou: " + error.Message,
                        error);
                }

                await Task.Delay(UoouRules.RetryWait(tooManyRequests: false, retryAfter: null, attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("Falha inesperada ao consultar a Uoou.");
    }

    public async Task<IReadOnlyDictionary<string, UoouProductInfo?>> ProductsAsync(
        IReadOnlyList<string> productIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, UoouProductInfo?>(StringComparer.Ordinal);
        var pending = new List<string>();
        lock (_cache)
        {
            foreach (var productId in productIds)
            {
                if (_products.TryGetValue(productId, out var cached))
                    result[productId] = cached;
                else
                    pending.Add(productId);
            }
        }

        var ids = pending.Take(UoouRules.MaxProductLookups).ToArray();
        if (ids.Length == 0)
            return result;

        var taxons = await TaxonsAsync(cancellationToken);
        using var gate = new SemaphoreSlim(UoouRules.ProductLookupConcurrency);
        var tasks = ids.Select(async productId =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                lock (_cache)
                {
                    if (_products.TryGetValue(productId, out var cached))
                    {
                        result[productId] = cached;
                        return;
                    }
                }

                var info = await ProductAsync(productId, taxons, cancellationToken);
                lock (_cache)
                {
                    _products[productId] = info;
                    result[productId] = info;
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        _rate.Dispose();
        _taxonGate.Dispose();
        await ValueTask.CompletedTask;
    }

    private async Task<UoouProductInfo?> ProductAsync(
        string productId,
        IReadOnlyDictionary<string, (string Name, string? Path)> taxons,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await GetAsync("/products/" + Uri.EscapeDataString(productId), cancellationToken);
            if (body.ValueKind != JsonValueKind.Object)
                return null;

            var categories = new List<EcommerceCategory>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var taxon in UoouJson.Objects(body, "taxons"))
            {
                var id = UoouJson.FirstString(taxon, "id");
                if (id is null || !seen.Add(id))
                    continue;
                string? name;
                string? path;
                if (taxons.TryGetValue(id, out var entry))
                {
                    name = entry.Name;
                    path = entry.Path;
                }
                else
                {
                    name = UoouJson.FirstString(taxon, "code");
                    path = null;
                }

                if (name is null)
                    continue;
                categories.Add(new EcommerceCategory(id, name, path));
            }

            var translations = new List<(string Locale, string? Slug)>();
            var block = UoouJson.Object(body, "translations");
            if (block is { } locales)
            {
                foreach (var locale in locales.EnumerateObject())
                {
                    var slug = locale.Value.ValueKind == JsonValueKind.Object
                        ? UoouJson.FirstString(locale.Value, "slug")
                        : null;
                    translations.Add((locale.Name, slug));
                }
            }

            var attributes = UoouJson.Objects(body, "attributes")
                .Select(attribute => (
                    UoouJson.FirstString(attribute, "code"),
                    UoouJson.FirstString(attribute, "name"),
                    UoouJson.FirstString(attribute, "value")))
                .ToArray();

            return new UoouProductInfo(
                UoouRules.ProductSlug(
                    UoouJson.FirstString(body, "current_locale", "fallback_locale"),
                    translations),
                UoouJson.FirstString(body, "gtin"),
                UoouRules.ProductBrand(attributes),
                categories);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<string, (string Name, string? Path)>> TaxonsAsync(CancellationToken cancellationToken)
    {
        await _taxonGate.WaitAsync(cancellationToken);
        try
        {
            return await LoadTaxonsAsync(cancellationToken);
        }
        finally
        {
            _taxonGate.Release();
        }
    }

    private async Task<IReadOnlyDictionary<string, (string Name, string? Path)>> LoadTaxonsAsync(CancellationToken cancellationToken)
    {
        if (_taxons is not null && _taxonsExpireAt > DateTime.UtcNow)
            return _taxons;

        var taxons = new Dictionary<string, (string Name, string? Path)>(StringComparer.Ordinal);
        try
        {
            var taxonomyIds = await TaxonomyIdsAsync(cancellationToken);

            // Uma taxonomia não depende da outra: saem em paralelo dentro do mesmo
            // limitador. A mesclagem continua na ordem da listagem, então um taxon
            // repetido entre taxonomias fica com o mesmo vencedor de antes.
            var batches = await TaskMap.All(
                taxonomyIds,
                UoouRules.PageConcurrency,
                (taxonomyId, _) => TaxonsOfAsync(taxonomyId, cancellationToken),
                cancellationToken);

            foreach (var batch in batches)
            {
                foreach (var (id, name, path) in batch)
                    taxons[id] = (name, path);
            }
        }
        catch (InvalidOperationException)
        {
            // Sem permissão no catálogo: o pedido segue sem categorias.
        }

        _taxons = taxons;
        _taxonsExpireAt = DateTime.UtcNow.Add(UoouRules.TaxonCacheTtl);
        return taxons;
    }

    private async Task<List<string>> TaxonomyIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        for (var page = 1; page <= UoouRules.MaxTaxonomyPages; page++)
        {
            var body = await GetAsync(
                "/taxonomies/?page=" + page.ToString(CultureInfo.InvariantCulture)
                    + "&limit=" + UoouRules.TaxonomyPageSize.ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            var (items, pageInfo) = UoouJson.UnwrapList(body, null);
            foreach (var taxonomy in items)
            {
                if (taxonomy.ValueKind != JsonValueKind.Object)
                    continue;
                var taxonomyId = UoouJson.FirstString(taxonomy, "id");
                if (taxonomyId is not null)
                    ids.Add(taxonomyId);
            }

            var pages = pageInfo.Pages ?? 1;
            if (items.Count < UoouRules.TaxonomyPageSize || page >= (pages == 0 ? 1 : pages))
                break;
        }

        return ids;
    }

    private async Task<List<(string Id, string Name, string? Path)>> TaxonsOfAsync(string taxonomyId, CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string Name, string? Path)>();
        for (var page = 1; page <= UoouRules.MaxTaxonPages; page++)
        {
            var taxonBody = await GetAsync(
                "/taxonomies/" + Uri.EscapeDataString(taxonomyId) + "/taxons/?page="
                    + page.ToString(CultureInfo.InvariantCulture)
                    + "&limit=" + UoouRules.TaxonomyPageSize.ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            var (items, pageInfo) = UoouJson.UnwrapList(taxonBody, null);
            foreach (var row in items)
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;
                var id = UoouJson.FirstString(row, "id");
                var name = UoouJson.FirstString(row, "name", "code", "slug");
                if (id is null || name is null)
                    continue;
                rows.Add((id, name, UoouJson.FirstString(row, "permalink", "slug")));
            }

            var pages = pageInfo.Pages ?? 1;
            if (items.Count < UoouRules.TaxonomyPageSize || page >= (pages == 0 ? 1 : pages))
                break;
        }

        return rows;
    }

    private void NoteOutcome(HttpStatusCode status, TimeSpan? retryAfter)
    {
        if (IsSuccess(status))
        {
            _rate.NoteSuccess();
            return;
        }

        if (retryAfter is { } retry && retry > TimeSpan.Zero)
            _rate.NoteThrottled(retry);
        else if ((int)status == 429)
            _rate.NoteThrottled(null);
    }

    private async Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> ExchangeAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UoouRules.RequestTimeout);
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : _baseUrl + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("token", _token);
        request.Headers.TryAddWithoutValidation("channelCode", _channelCode);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        return (response.StatusCode, body, response.Headers.RetryAfter?.Delta);
    }

    /// <summary>
    /// Corpo malformado vira <c>null</c> em vez de subir como exceção: antes o
    /// <c>JsonException</c> caía no catch de retentativa e o mesmo corpo quebrado
    /// era buscado seis vezes.
    /// </summary>
    private static JsonElement ParseJson(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var document = JsonDocument.Parse("null");
            return document.RootElement.Clone();
        }
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    private static string Suffix(string body)
    {
        var text = body.Trim();
        if (text.Length == 0)
            return "";
        return " " + (text.Length <= 300 ? text : text[..300]);
    }

    private static bool ShouldRetry(Exception error, CancellationToken cancellationToken)
    {
        if (error is InvalidOperationException)
            return false;
        if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
            return false;
        return true;
    }
}
