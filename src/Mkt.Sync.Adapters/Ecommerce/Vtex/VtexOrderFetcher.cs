using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal sealed record VtexDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    IReadOnlyList<string> FailedOrderIds,
    string? Truncation);

/// <summary>Listagem de um dia: ids na ordem das páginas e o aviso de janela indivisível.</summary>
internal sealed record VtexListing(List<string> Ids, string? Truncation);

internal sealed class VtexSkuCache
{
    private readonly ConcurrentDictionary<string, Task<JsonElement?>> _tasks = new(StringComparer.Ordinal);

    public Task<JsonElement?> Get(string skuId, Func<Task<JsonElement?>> factory)
    {
        return _tasks.GetOrAdd(skuId, _ => Fetch());

        async Task<JsonElement?> Fetch()
        {
            try
            {
                return await factory();
            }
            catch
            {
                _tasks.TryRemove(skuId, out _);
                return null;
            }
        }
    }
}

/// <summary>
/// Espelha o <see cref="VtexSkuCache"/> para <c>/api/catalog/pvt/product/{id}</c>.
/// Vive o run inteiro: num backfill de 30 dias o mesmo productId era buscado 30 vezes.
/// Como o cache de SKU, assume que o slug não muda no meio do run.
/// </summary>
internal sealed class VtexProductLinkCache
{
    private readonly ConcurrentDictionary<string, Task<string?>> _tasks = new(StringComparer.Ordinal);

    public Task<string?> Get(string productId, Func<Task<string?>> factory)
    {
        return _tasks.GetOrAdd(productId, _ => Fetch());

        async Task<string?> Fetch()
        {
            try
            {
                return await factory();
            }
            catch
            {
                _tasks.TryRemove(productId, out _);
                return null;
            }
        }
    }
}

internal static class VtexListQuery
{
    public const int PageSize = 100;
    public const int PageLimit = 30;
    public const int MinSplitWindowMs = 1000;
    public const int PageConcurrency = 8;
    public const int DetailConcurrency = 22;
    public const int SkuConcurrency = 60;
    public const int ProductLinkConcurrency = 32;

    public static string OrdersPath(int page, int perPage, DateTime fromUtc, DateTime toUtc, string? document = null)
    {
        if (document is null)
        {
            var filter = "creationDate:[" + AccountTime.ToJsIso(fromUtc) + " TO " + AccountTime.ToJsIso(toUtc) + "]";
            return "/api/oms/pvt/orders?page=" + page.ToString(CultureInfo.InvariantCulture)
                + "&per_page=" + perPage.ToString(CultureInfo.InvariantCulture)
                + "&orderBy=" + Form("creationDate,asc")
                + "&f_creationDate=" + Form(filter);
        }

        return "/api/oms/pvt/orders?q=" + Form(document)
            + "&orderBy=" + Form("creationDate,asc")
            + "&per_page=" + perPage.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture);
    }

    public static string Form(string value)
    {
        var builder = new StringBuilder(value.Length * 2);
        foreach (var ch in value)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
                or '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')')
            {
                builder.Append(ch);
            }
            else if (ch == ' ')
            {
                builder.Append('+');
            }
            else
            {
                foreach (var b in Encoding.UTF8.GetBytes(new[] { ch }))
                    builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return builder.ToString();
    }
}

internal static class VtexOrderFetcher
{
    public static async Task<VtexDayFetch> FetchDayAsync(
        IVtexTransport transport,
        DateTime fromUtc,
        DateTime toUtc,
        string? hostname,
        VtexSkuCache skuCache,
        VtexProductLinkCache linkCache,
        IReadOnlyDictionary<string, string>? salesChannels,
        CancellationToken cancellationToken)
    {
        var channels = salesChannels ?? new Dictionary<string, string>(StringComparer.Ordinal);

        // Os três portões são do dia e repetem os tetos de sempre. Não são
        // descartados de propósito: o aquecimento pode continuar em voo se o dia
        // for cancelado, e um semáforo sem wait handle não precisa de Dispose.
        var listGate = new SemaphoreSlim(VtexListQuery.PageConcurrency);
        var skuGate = new SemaphoreSlim(VtexListQuery.SkuConcurrency);
        var linkGate = new SemaphoreSlim(VtexListQuery.ProductLinkConcurrency);

        var listing = await CollectOrderIdsAsync(transport, fromUtc, toUtc, listGate, cancellationToken);
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in listing.Ids)
        {
            if (seen.Add(id))
                unique.Add(id);
        }

        var target = VtexRules.NormalizeHostname(hostname);
        var failed = new List<string>();

        // Aquecimentos disparados à medida que cada detalhe chega. Enquanto os
        // detalhes ainda estão sendo baixados, os estágios de SKU e de link já
        // trabalham — antes ficavam parados esperando os 3.000 detalhes.
        var warmups = new ConcurrentBag<Task>();

        var details = await TaskMap.All(unique, VtexListQuery.DetailConcurrency, async (orderId, _) =>
        {
            try
            {
                var detail = await transport.GetAsync("/api/oms/pvt/orders/" + Uri.EscapeDataString(orderId), cancellationToken);
                if (Keeps(detail, target))
                    warmups.Add(WarmAsync(transport, detail, skuCache, linkCache, skuGate, linkGate, cancellationToken));
                return (JsonElement?)detail;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                lock (failed)
                    failed.Add(orderId);
                Console.WriteLine($"[VTEX] Detalhe {orderId} falhou: {error.Message}");
                return (JsonElement?)null;
            }
        }, cancellationToken);

        var filtered = new List<JsonElement>();
        foreach (var detail in details)
        {
            if (detail is null || !Keeps(detail.Value, target))
                continue;
            filtered.Add(detail.Value);
        }

        var skuIds = new List<string>();
        var skuSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var detail in filtered)
        {
            foreach (var item in VtexJson.Array(VtexJson.Child(detail, "items")))
            {
                if (!VtexJson.IsObject(item))
                    continue;
                var skuId = VtexJson.Pick(item, "id", "itemId", "skuId");
                if (skuId is not null && skuSeen.Add(skuId))
                    skuIds.Add(skuId);
            }
        }

        // Este passe é o mesmo de antes e define o resultado. O aquecimento só
        // adiantou as mesmas chamadas: aqui elas já estão no cache.
        var skuPairs = await TaskMap.All(skuIds, VtexListQuery.SkuConcurrency, async (skuId, _) =>
            (skuId, await SkuAsync(transport, skuCache, skuGate, skuId, cancellationToken)), cancellationToken);

        var skuMap = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (skuId, detail) in skuPairs)
        {
            if (detail is not null)
                skuMap[skuId] = detail.Value;
        }

        var productIds = new List<string>();
        var productSeen = new HashSet<string>(StringComparer.Ordinal);
        void AddProduct(string? id)
        {
            var trimmed = NumericId(id);
            if (trimmed is null || !productSeen.Add(trimmed))
                return;
            productIds.Add(trimmed);
        }

        foreach (var detail in filtered)
        {
            foreach (var item in VtexJson.Array(VtexJson.Child(detail, "items")))
            {
                if (VtexJson.IsObject(item))
                    AddProduct(VtexJson.Pick(item, "productId"));
            }
        }
        foreach (var sku in skuPairs)
        {
            if (sku.Item2 is null)
                continue;
            AddProduct(VtexJson.Pick(sku.Item2.Value, "ProductId", "productId"));
        }

        var links = await TaskMap.All(productIds, VtexListQuery.ProductLinkConcurrency, async (productId, _) =>
            (productId, await LinkAsync(transport, linkCache, linkGate, productId, cancellationToken)), cancellationToken);

        var linkMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (productId, link) in links)
        {
            if (!string.IsNullOrEmpty(link))
                linkMap[productId] = link;
        }

        // Os aquecimentos já terminaram neste ponto; o await só evita tarefa órfã.
        await Task.WhenAll(warmups);

        var orders = new List<EcommerceOrder>();
        foreach (var detail in filtered)
        {
            var order = VtexOrderMapper.Map(detail, skuMap, linkMap, channels);
            if (order is not null)
                orders.Add(order);
        }

        return new VtexDayFetch(orders, unique.Count, filtered.Count, skuIds.Count, failed, listing.Truncation);
    }

    public static Task<VtexListing> CollectOrderIdsAsync(
        IVtexTransport transport,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken)
        => CollectOrderIdsAsync(transport, fromUtc, toUtc, new SemaphoreSlim(VtexListQuery.PageConcurrency), cancellationToken);

    public static async Task<IReadOnlyDictionary<string, string>> LoadSalesChannelsAsync(
        IVtexTransport transport,
        CancellationToken cancellationToken)
    {
        var payload = await transport.TryGetOnceAsync(
            "/api/catalog_system/pvt/saleschannel/list",
            TimeSpan.FromSeconds(15),
            cancellationToken);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload is null)
            return map;
        foreach (var (id, name) in VtexOrderMapper.CommercialPolicies(payload.Value))
            map[id] = name;
        return map;
    }

    /// <summary>
    /// O portão de listagem é único para toda a recursão de divisão de janela.
    /// Antes, cada ramo abria o seu, e a profundidade multiplicava a concorrência real.
    /// </summary>
    private static async Task<VtexListing> CollectOrderIdsAsync(
        IVtexTransport transport,
        DateTime fromUtc,
        DateTime toUtc,
        SemaphoreSlim listGate,
        CancellationToken cancellationToken)
    {
        var first = await ListPageAsync(transport, 1, fromUtc, toUtc, listGate, cancellationToken);
        if (first.TotalPages is > VtexListQuery.PageLimit)
            return await SplitWindowAsync(transport, fromUtc, toUtc, first.TotalPages.Value, listGate, cancellationToken);

        var ids = first.Ids;
        if (first.TotalPages is null)
        {
            for (var page = 2; page <= VtexListQuery.PageLimit; page++)
            {
                var result = await ListPageAsync(transport, page, fromUtc, toUtc, listGate, cancellationToken);
                if (result.Ids.Count == 0)
                    break;
                ids.AddRange(result.Ids);
                if (result.Ids.Count < VtexListQuery.PageSize)
                    break;
            }
            return new VtexListing(ids, null);
        }

        return new VtexListing(
            await PagesAfterFirstAsync(transport, fromUtc, toUtc, ids, first.TotalPages.Value, listGate, cancellationToken),
            null);
    }

    private static async Task<VtexListing> SplitWindowAsync(
        IVtexTransport transport,
        DateTime fromUtc,
        DateTime toUtc,
        int knownTotalPages,
        SemaphoreSlim listGate,
        CancellationToken cancellationToken)
    {
        var fromMs = UnixMs(fromUtc);
        var toMs = UnixMs(toUtc);
        var span = toMs - fromMs;
        if (span <= VtexListQuery.MinSplitWindowMs)
        {
            // A janela de 1 s ainda estoura o limite de páginas: o que passa do teto
            // fica para trás. Antes isso era só um aviso no console e o dia era
            // marcado como sucesso; agora o dia volta como parcial.
            var warning =
                $"Janela {AccountTime.ToJsIso(fromUtc)} → {AccountTime.ToJsIso(toUtc)} reporta {knownTotalPages} páginas e não pode ser subdividida; pedidos além de {VtexListQuery.PageLimit * VtexListQuery.PageSize} não foram coletados.";
            Console.WriteLine("[VTEX] " + warning);
            var first = await ListPageAsync(transport, 1, fromUtc, toUtc, listGate, cancellationToken);
            var ids = await PagesAfterFirstAsync(
                transport, fromUtc, toUtc, first.Ids, VtexListQuery.PageLimit, listGate, cancellationToken);
            return new VtexListing(ids, warning);
        }

        var mid = fromMs + (long)Math.Floor(span / 2.0);
        Console.WriteLine(
            $"[VTEX] Janela com {knownTotalPages} páginas excede o limite de {VtexListQuery.PageLimit}; subdividindo {AccountTime.ToJsIso(fromUtc)} → {AccountTime.ToJsIso(toUtc)}.");
        var left = CollectOrderIdsAsync(transport, fromUtc, FromUnixMs(mid), listGate, cancellationToken);
        var right = CollectOrderIdsAsync(transport, FromUnixMs(mid + 1), toUtc, listGate, cancellationToken);
        await Task.WhenAll(left, right);
        var merged = new List<string>(left.Result.Ids);
        merged.AddRange(right.Result.Ids);
        return new VtexListing(merged, left.Result.Truncation ?? right.Result.Truncation);
    }

    private static async Task<List<string>> PagesAfterFirstAsync(
        IVtexTransport transport,
        DateTime fromUtc,
        DateTime toUtc,
        List<string> firstIds,
        int totalPages,
        SemaphoreSlim listGate,
        CancellationToken cancellationToken)
    {
        if (totalPages <= 1)
            return firstIds;

        var pages = Enumerable.Range(2, totalPages - 1).ToList();
        var rest = await TaskMap.All(pages, VtexListQuery.PageConcurrency, (page, _) =>
            ListPageAsync(transport, page, fromUtc, toUtc, listGate, cancellationToken), cancellationToken);
        foreach (var page in rest)
            firstIds.AddRange(page.Ids);
        return firstIds;
    }

    private static async Task<ListPage> ListPageAsync(
        IVtexTransport transport,
        int page,
        DateTime fromUtc,
        DateTime toUtc,
        SemaphoreSlim listGate,
        CancellationToken cancellationToken)
    {
        await listGate.WaitAsync(cancellationToken);
        try
        {
            return await transport.GetAsync(
                VtexListQuery.OrdersPath(page, VtexListQuery.PageSize, fromUtc, toUtc),
                static response => new ListPage(OrderIds(response), TotalPages(response)),
                cancellationToken);
        }
        finally
        {
            listGate.Release();
        }
    }

    private static bool Keeps(JsonElement detail, string? target)
    {
        if (detail.ValueKind != JsonValueKind.Object)
            return false;
        return target is null || VtexRules.NormalizeHostname(VtexJson.Pick(detail, "hostname")) == target;
    }

    /// <summary>
    /// Adianta SKU e link de um pedido que já passou pelo filtro de vitrine, pelos
    /// mesmos portões e com as mesmas chaves do passe determinístico. O conjunto
    /// pedido é idêntico; muda só o momento do pedido.
    /// </summary>
    private static async Task WarmAsync(
        IVtexTransport transport,
        JsonElement detail,
        VtexSkuCache skuCache,
        VtexProductLinkCache linkCache,
        SemaphoreSlim skuGate,
        SemaphoreSlim linkGate,
        CancellationToken cancellationToken)
    {
        try
        {
            var pending = new List<Task<JsonElement?>>();
            foreach (var item in VtexJson.Array(VtexJson.Child(detail, "items")))
            {
                if (!VtexJson.IsObject(item))
                    continue;
                if (VtexJson.Pick(item, "id", "itemId", "skuId") is { } skuId)
                    pending.Add(SkuAsync(transport, skuCache, skuGate, skuId, cancellationToken));
                if (NumericId(VtexJson.Pick(item, "productId")) is { } productId)
                    _ = LinkAsync(transport, linkCache, linkGate, productId, cancellationToken);
            }

            foreach (var task in pending)
            {
                var sku = await task;
                if (sku is not null && NumericId(VtexJson.Pick(sku.Value, "ProductId", "productId")) is { } fromSku)
                    _ = LinkAsync(transport, linkCache, linkGate, fromSku, cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // O aquecimento nunca decide o resultado: o passe determinístico refaz
            // o que faltar.
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static Task<JsonElement?> SkuAsync(
        IVtexTransport transport,
        VtexSkuCache cache,
        SemaphoreSlim gate,
        string skuId,
        CancellationToken cancellationToken)
        => cache.Get(skuId, async () =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var payload = await transport.GetAsync(
                    "/api/catalog_system/pvt/sku/stockkeepingunitbyid/" + Uri.EscapeDataString(skuId),
                    cancellationToken);
                return payload.ValueKind == JsonValueKind.Object && payload.EnumerateObject().Any() ? payload : null;
            }
            finally
            {
                gate.Release();
            }
        });

    private static Task<string?> LinkAsync(
        IVtexTransport transport,
        VtexProductLinkCache cache,
        SemaphoreSlim gate,
        string productId,
        CancellationToken cancellationToken)
        => cache.Get(productId, async () =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var payload = await transport.GetAsync("/api/catalog/pvt/product/" + Uri.EscapeDataString(productId), cancellationToken);
                return payload.ValueKind == JsonValueKind.Object ? VtexOrderMapper.ProductLinkId(payload)?.Trim() : null;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
                return null;
            }
            finally
            {
                gate.Release();
            }
        });

    private static string? NumericId(string? raw)
    {
        var trimmed = raw?.Trim();
        if (trimmed is null || trimmed.Length == 0 || !trimmed.All(char.IsDigit))
            return null;
        return trimmed;
    }

    private static int? TotalPages(JsonElement response)
    {
        var pages = VtexJson.AsDecimal(VtexJson.Child(response, "paging") is { } paging ? VtexJson.Child(paging, "pages") : null);
        if (pages is > 0)
            return (int)decimal.Truncate(pages.Value);
        return null;
    }

    private static List<string> OrderIds(JsonElement response)
    {
        var ids = new List<string>();
        var list = VtexJson.Child(response, "list");
        foreach (var item in VtexJson.Array(list))
        {
            if (!VtexJson.IsObject(item))
                continue;
            var id = VtexJson.AsString(VtexJson.Child(item, "orderId"));
            if (id is not null)
                ids.Add(id);
        }
        return ids;
    }

    private static long UnixMs(DateTime utc)
        => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static DateTime FromUnixMs(long ms)
        => DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, DateTimeKind.Utc);

    private readonly record struct ListPage(List<string> Ids, int? TotalPages);
}
