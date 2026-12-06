using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mkt.Sync.Core.Ga4;

namespace Mkt.Sync.Adapters.Ga4;

/// <summary>
/// Data API v1beta. Página de 100 mil, parada em 250 mil, e no máximo 8
/// requisições em voo: a propriedade aceita 10, e o sync do Next usa a mesma cota.
/// </summary>
public sealed class Ga4DataClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<bool, CancellationToken, Task<string>> _token;
    private readonly string _propertyId;
    private readonly SemaphoreSlim _gate = new(Ga4Rules.RequestConcurrency, Ga4Rules.RequestConcurrency);
    private long _resumeAtTicks;

    public Ga4DataClient(HttpClient http, Func<bool, CancellationToken, Task<string>> token, string propertyId)
    {
        _http = http;
        _token = token;
        _propertyId = propertyId;
    }

    public async Task<Ga4Report> RunAsync(JsonObject body, CancellationToken cancellationToken)
    {
        var rows = new List<Ga4RawRow>();
        var offset = 0;
        var incomplete = false;
        var truncated = false;
        var rowCount = 0;
        int? hour = null;
        int? day = null;

        while (true)
        {
            var page = await SendAsync(body, offset, cancellationToken);
            hour = page.TokensPerHourRemaining ?? hour;
            day = page.TokensPerDayRemaining ?? day;
            rows.AddRange(page.Rows);
            rowCount = page.RowCount;
            incomplete |= page.Incomplete;
            if (incomplete)
                break;

            offset += page.Rows.Count;
            if (page.Rows.Count == 0 || offset >= rowCount)
                break;
            if (offset >= Ga4Rules.MaxRows)
            {
                truncated = rowCount > offset;
                incomplete |= truncated;
                break;
            }
        }

        return new Ga4Report
        {
            Rows = rows,
            Incomplete = incomplete,
            Truncated = truncated,
            TokensPerHourRemaining = hour,
            TokensPerDayRemaining = day,
        };
    }

    public void Dispose() => _gate.Dispose();

    private async Task<Ga4Report> SendAsync(JsonObject body, int offset, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await EnterAsync(cancellationToken);
            var holds = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Ga4Rules.RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
                {
                    Content = new StringContent(Payload(body, offset), Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(false, cancellationToken));
                using var response = await _http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
                {
                    _gate.Release();
                    holds = false;
                    await _token(true, cancellationToken);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    if (attempt >= Ga4Rules.MaxAttempts)
                        throw new InvalidOperationException(Failure((int)response.StatusCode, text));
                    _gate.Release();
                    holds = false;
                    await Task.Delay(TimeSpan.FromSeconds(15 * attempt), cancellationToken);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(Failure((int)response.StatusCode, text));

                var page = Parse(text);
                NoteQuota(page.TokensPerHourRemaining, page.TokensPerDayRemaining);
                return page;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < Ga4Rules.MaxAttempts)
            {
                _gate.Release();
                holds = false;
                await Task.Delay(TimeSpan.FromSeconds(15 * attempt), cancellationToken);
            }
            finally
            {
                if (holds)
                    _gate.Release();
            }
        }
    }

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var wait = ResumeAt() - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            wait = ResumeAt() - DateTime.UtcNow;
            if (wait <= TimeSpan.Zero)
                return;
            _gate.Release();
        }
    }

    private DateTime ResumeAt()
        => new(Interlocked.Read(ref _resumeAtTicks), DateTimeKind.Utc);

    private void NoteQuota(int? hour, int? day)
    {
        if (!Ga4Rules.QuotaIsLow(hour, day))
            return;

        var resume = DateTime.UtcNow.Add(Ga4Rules.QuotaPause).Ticks;
        long current;
        while ((current = Interlocked.Read(ref _resumeAtTicks)) < resume)
        {
            if (Interlocked.CompareExchange(ref _resumeAtTicks, resume, current) == current)
                break;
        }
    }

    private Uri Endpoint()
        => new("https://analyticsdata.googleapis.com/v1beta/properties/" + Uri.EscapeDataString(_propertyId) + ":runReport");

    private static string Payload(JsonObject body, int offset)
    {
        var copy = (JsonObject)body.DeepClone();
        copy["limit"] = Ga4Rules.PageSize.ToString(CultureInfo.InvariantCulture);
        copy["offset"] = offset.ToString(CultureInfo.InvariantCulture);
        copy["returnPropertyQuota"] = true;
        return copy.ToJsonString();
    }

    private static Ga4Report Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var rows = new List<Ga4RawRow>();
        if (root.TryGetProperty("rows", out var rawRows) && rawRows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rawRows.EnumerateArray())
                rows.Add(new Ga4RawRow(Values(row, "dimensionValues"), Values(row, "metricValues")));
        }

        var sampled = root.TryGetProperty("metadata", out var metadata)
            && metadata.TryGetProperty("samplingMetadatas", out var sampling)
            && sampling.ValueKind == JsonValueKind.Array
            && sampling.GetArrayLength() > 0;
        var loss = metadata.ValueKind != JsonValueKind.Undefined
            && metadata.TryGetProperty("dataLossFromOtherRow", out var flag)
            && flag.ValueKind == JsonValueKind.True;
        int? hour = QuotaRemaining(root, "tokensPerHour");
        int? day = QuotaRemaining(root, "tokensPerDay");
        var rowCount = root.TryGetProperty("rowCount", out var count) && count.TryGetInt32(out var parsed)
            ? parsed
            : rows.Count;

        return new Ga4Report
        {
            Rows = rows,
            Incomplete = Ga4Rules.ResponseIsIncomplete(loss, sampled, rows.Select(row => row.Dimensions)),
            RowCount = rowCount,
            TokensPerHourRemaining = hour,
            TokensPerDayRemaining = day,
        };
    }

    private static IReadOnlyList<string> Values(JsonElement row, string property)
    {
        if (!row.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array)
            return [];

        return values.EnumerateArray()
            .Select(value => value.TryGetProperty("value", out var text) ? text.GetString() ?? "" : "")
            .ToArray();
    }

    private static int? QuotaRemaining(JsonElement root, string bucket)
    {
        if (!root.TryGetProperty("propertyQuota", out var quota)
            || !quota.TryGetProperty(bucket, out var item)
            || !item.TryGetProperty("remaining", out var remaining))
        {
            return null;
        }

        return remaining.TryGetInt32(out var value) ? value : null;
    }

    private static string Failure(int status, string body)
    {
        var message = body;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var text)
                && text.GetString() is { Length: > 0 } value)
            {
                message = value;
            }
        }
        catch (JsonException)
        {
        }

        if (message.Length > 400)
            message = message[..400];
        return "GA4 " + status.ToString(CultureInfo.InvariantCulture) + ": " + message;
    }
}
