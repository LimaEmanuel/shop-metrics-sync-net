using System.Net.Http.Headers;
using System.Text.Json;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal readonly record struct ProbeHttpResult(int Status, string Body);

internal static class ProbeHttp
{
    public static async Task<ProbeHttpResult> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 8_000)
            body = body[..8_000];
        return new ProbeHttpResult((int)response.StatusCode, body);
    }

    public static string DescribeFailure(int status, string body)
    {
        var message = ExtractMessage(body);
        if (string.IsNullOrWhiteSpace(message) || message.TrimStart().StartsWith('<'))
            message = "A API respondeu HTTP " + status + ".";
        return ConnectionIds.Short(message);
    }

    public static string? FirstArrayMessage(string body, string property)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty(property, out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                return null;
            var first = items[0];
            if (first.ValueKind == JsonValueKind.String)
                return first.GetString();
            return first.TryGetProperty("message", out var message) ? message.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? JsonString(string body, params string[] path)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            JsonElement current = json.RootElement;
            foreach (var segment in path)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                    return null;
            }

            return current.ValueKind == JsonValueKind.String ? current.GetString() : current.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        return JsonString(body, "error", "message")
            ?? JsonString(body, "error", "error_user_msg")
            ?? JsonString(body, "error_description")
            ?? JsonString(body, "message")
            ?? JsonString(body, "error");
    }
}

internal static class ProbeResults
{
    public static ConnectionCheck Up(ConnectionTarget target, int status) =>
        new(target.AccountId, target.AccountName, target.AccountStatus, target.Platform, target.Target, ConnectionStates.Up, status, "Conexão válida.");

    public static ConnectionCheck Down(ConnectionTarget target, int? status, string message) =>
        new(target.AccountId, target.AccountName, target.AccountStatus, target.Platform, target.Target, ConnectionStates.Down, status, ConnectionIds.Short(message));

    public static ConnectionCheck FromHttp(ConnectionTarget target, ProbeHttpResult result, Func<ProbeHttpResult, bool>? ok = null)
    {
        var success = ok?.Invoke(result) ?? result.Status is >= 200 and < 300;
        return success
            ? Up(target, result.Status)
            : Down(target, result.Status, ProbeHttp.DescribeFailure(result.Status, result.Body));
    }
}

internal static class ProbeHeaders
{
    public static HttpRequestMessage Json(HttpMethod method, string url, string? bearer = null, string? json = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (json is not null)
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        return request;
    }
}
