using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.AppleAds;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.AppleAds;

/// <summary>
/// Apple Ads Platform API v1. O JWT fica em memória. Página cheia sem
/// <c>totalCount</c> não vira relatório. <c>429</c> acima de dois minutos,
/// ou três seguidos, param o run.
/// </summary>
public sealed class AppleAdsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly AppleAdsCredentials _credentials;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _inFlight;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _pageSize;
    private readonly object _pause = new();
    private readonly object _budget = new();
    private DateTime _pausedUntil = DateTime.MinValue;
    private int? _remaining;
    private int? _resetSeconds;
    private string? _token;
    private DateTime _tokenUntil = DateTime.MinValue;

    public AppleAdsClient(
        HttpClient http,
        AppleAdsCredentials credentials,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int? pageSize = null)
    {
        _http = http;
        _credentials = credentials;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            AppleAdsRules.Burst,
            AppleAdsRules.MaxPerMinute / 60d,
            AppleAdsRules.MaxPerMinute,
            AppleAdsRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
        _pageSize = pageSize is > 0 and <= AppleAdsRules.PageSize ? pageSize.Value : AppleAdsRules.PageSize;
        _inFlight = new SemaphoreSlim(AppleAdsRules.PageConcurrency, AppleAdsRules.PageConcurrency);
    }

    public async Task<IReadOnlyList<AppleAdsCampaign>> ListCampaignsAsync(
        string adAccountId,
        bool deleted,
        CancellationToken cancellationToken)
    {
        var all = new List<AppleAdsCampaign>();
        for (var page = 0; page < AppleAdsRules.MaxPages; page++)
        {
            var body = await PostAsync(
                adAccountId,
                "/campaigns/query",
                CampaignBody(page * _pageSize, deleted),
                deleted ? "campanhas apagadas" : "campanhas",
                AppleAdsRules.EntityTimeout,
                cancellationToken);
            var rows = AppleAdsRules.ReadCampaignPage(body);
            if (rows.Count == 0)
                return all;
            all.AddRange(rows);
            if (rows.Count < _pageSize)
                return all;
        }

        throw new AppleAdsIncompleteException("A lista de campanhas não esvaziou.");
    }

    public async Task<AppleAdsReport> ReportAsync(
        string adAccountId,
        AppleAdsFamily family,
        string from,
        string to,
        AppleAdsGranularity? granularity,
        string? campaignId,
        CancellationToken cancellationToken)
    {
        var firstBody = await PostAsync(
            adAccountId,
            AppleAdsRules.ReportPath(family),
            ReportBody(from, to, granularity, campaignId, 0),
            Label(family, from, granularity, campaignId),
            AppleAdsRules.ReportTimeout,
            cancellationToken);
        var first = AppleAdsRules.ReadReportPage(firstBody);
        if (first.TotalCount is not int total)
            throw new AppleAdsIncompleteException("Relatório sem totalCount.");
        if (total == 0)
        {
            if (first.RawCount != 0)
                throw new AppleAdsIncompleteException("Relatório vazio com linhas.");
            return new AppleAdsReport([]);
        }

        if (first.RawCount == 0)
            throw new AppleAdsIncompleteException("Página vazia com total " + total.ToString(CultureInfo.InvariantCulture) + ".");
        var pages = (total + _pageSize - 1) / _pageSize;
        if (pages > AppleAdsRules.MaxPages)
            throw new AppleAdsIncompleteException("Relatório passou de " + AppleAdsRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
        if (first.RawCount == total)
            return new AppleAdsReport(first.Rows);
        if (pages <= 1)
            throw new AppleAdsIncompleteException("Páginas incompletas: " + first.RawCount.ToString(CultureInfo.InvariantCulture) + " de " + total.ToString(CultureInfo.InvariantCulture) + ".");

        var offsets = Enumerable.Range(1, pages - 1).Select(page => page * _pageSize).ToArray();
        var rest = await TaskMap.All(offsets, AppleAdsRules.PageConcurrency, async (offset, _) =>
        {
            var body = await PostAsync(
                adAccountId,
                AppleAdsRules.ReportPath(family),
                ReportBody(from, to, granularity, campaignId, offset),
                Label(family, from, granularity, campaignId),
                AppleAdsRules.ReportTimeout,
                cancellationToken);
            var page = AppleAdsRules.ReadReportPage(body);
            if (page.TotalCount != total)
                throw new AppleAdsIncompleteException("O total do relatório mudou no meio da paginação.");
            return page;
        }, cancellationToken);

        var raw = first.RawCount;
        var rows = new List<AppleAdsReportRow>(first.Rows);
        foreach (var page in rest)
        {
            raw += page.RawCount;
            rows.AddRange(page.Rows);
        }

        if (raw != total)
            throw new AppleAdsIncompleteException("Páginas incompletas: " + raw.ToString(CultureInfo.InvariantCulture) + " de " + total.ToString(CultureInfo.InvariantCulture) + ".");
        return new AppleAdsReport(rows);
    }

    public void Dispose()
    {
        _inFlight.Dispose();
        _tokenGate.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private string ReportBody(string from, string to, AppleAdsGranularity? granularity, string? campaignId, int offset)
    {
        var timeRange = new JsonObject
        {
            ["start"] = from,
            ["end"] = to,
            ["timeZone"] = AppleAdsRules.TimeZone,
        };
        if (granularity == AppleAdsGranularity.Daily)
            timeRange["granularity"] = "DAILY";
        else if (granularity == AppleAdsGranularity.Hourly)
            timeRange["granularity"] = "HOURLY";

        var payload = new JsonObject
        {
            ["timeRange"] = timeRange,
            ["pagination"] = Pagination(offset),
        };
        if (!string.IsNullOrWhiteSpace(campaignId))
        {
            payload["filters"] = new JsonArray
            {
                new JsonObject
                {
                    ["field"] = "id",
                    ["operator"] = "EQUALS",
                    ["value"] = campaignId,
                },
            };
        }

        return payload.ToJsonString();
    }

    private string CampaignBody(int offset, bool deleted)
    {
        var payload = new JsonObject
        {
            ["pagination"] = Pagination(offset),
        };
        if (deleted)
        {
            payload["filters"] = new JsonArray
            {
                new JsonObject
                {
                    ["field"] = "deleted",
                    ["operator"] = "EQUALS",
                    ["value"] = true,
                },
            };
        }

        return payload.ToJsonString();
    }

    private JsonObject Pagination(int offset)
        => new()
        {
            ["offset"] = offset,
            ["pageSize"] = _pageSize,
        };

    private async Task<string> PostAsync(
        string adAccountId,
        string path,
        string json,
        string label,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var refreshed = false;
        var strikes = 0;
        var transientAttempt = 0;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await HonorPauseAsync(cancellationToken);
            await HonorBudgetAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            var token = await TokenAsync(cancellationToken);
            await _inFlight.WaitAsync(cancellationToken);
            int status;
            string text;
            int? retryAfter = null;
            int? remaining = null;
            int? reset = null;
            try
            {
                try
                {
                    using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutSource.CancelAfter(timeout);
                    using var request = new HttpRequestMessage(HttpMethod.Post, AppleAdsRules.ApiBase + path)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.TryAddWithoutValidation("X-AP-Context", "adAccountId=" + adAccountId);
                    using var response = await _http.SendAsync(request, timeoutSource.Token);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                    retryAfter = HeaderSeconds(response, "Retry-After");
                    remaining = HeaderSeconds(response, "RateLimit-Remaining");
                    reset = HeaderSeconds(response, "RateLimit-Reset");
                }
                catch (HttpRequestException ex)
                {
                    ReleaseAndWait(ref transientAttempt, label, ex.Message);
                    continue;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    ReleaseAndWait(ref transientAttempt, label, "timeout");
                    continue;
                }
            }
            finally
            {
                _inFlight.Release();
            }

            RememberBudget(remaining, reset);
            if (status == 401 && !refreshed)
            {
                refreshed = true;
                await InvalidateTokenAsync(cancellationToken);
                continue;
            }

            var failure = AppleAdsRules.Classify(status);
            if (failure.Kind == AppleAdsFailureKind.None)
            {
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == AppleAdsFailureKind.Auth)
                throw new AppleAdsAuthException(Failure(label, status, text));
            if (failure.Kind == AppleAdsFailureKind.Validation)
                throw new AppleAdsValidationException(Failure(label, status, text));
            if (failure.Kind == AppleAdsFailureKind.RateLimit)
            {
                var wait = AppleAdsRules.RateWait(retryAfter, reset);
                strikes++;
                if (strikes >= AppleAdsRules.RateStrikes)
                    throw new AppleAdsQuotaException(Failure(label, status, text) + " Três limites seguidos.");
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[Apple Ads] limite em " + label + "; espera " + wait + ".");
                continue;
            }

            if (failure.Kind == AppleAdsFailureKind.Transient)
            {
                strikes = 0;
                ReleaseAndWait(ref transientAttempt, label, text);
                continue;
            }

            throw new AppleAdsPermanentException(Failure(label, status, text));
        }
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (_token is not null && DateTime.UtcNow < _tokenUntil)
                return _token;

            var secret = AppleAdsProbe.CreateClientSecret(
                _credentials.ClientId,
                _credentials.TeamId,
                _credentials.KeyId,
                _credentials.PrivateKeyPem,
                DateTimeOffset.UtcNow);
            var body = await PostTokenAsync(secret, cancellationToken);
            var (token, expiresIn) = ReadToken(body);
            var lifetime = expiresIn > 60 ? expiresIn - 60 : 0;
            _token = token;
            _tokenUntil = DateTime.UtcNow.AddSeconds(lifetime);
            return token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<string> PostTokenAsync(string clientSecret, CancellationToken cancellationToken)
    {
        var strikes = 0;
        var transientAttempt = 0;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await HonorPauseAsync(cancellationToken);
            await HonorBudgetAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            await _inFlight.WaitAsync(cancellationToken);
            int status;
            string text;
            int? retryAfter = null;
            int? remaining = null;
            int? reset = null;
            try
            {
                try
                {
                    using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutSource.CancelAfter(AppleAdsRules.TokenTimeout);
                    using var request = new HttpRequestMessage(HttpMethod.Post, AppleAdsRules.TokenUrl)
                    {
                        Content = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["grant_type"] = "client_credentials",
                            ["client_id"] = _credentials.ClientId,
                            ["client_secret"] = clientSecret,
                            ["scope"] = "searchadsorg",
                        }),
                    };
                    using var response = await _http.SendAsync(request, timeoutSource.Token);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                    retryAfter = HeaderSeconds(response, "Retry-After");
                    remaining = HeaderSeconds(response, "RateLimit-Remaining");
                    reset = HeaderSeconds(response, "RateLimit-Reset");
                }
                catch (HttpRequestException ex)
                {
                    ReleaseAndWait(ref transientAttempt, "token", ex.Message);
                    continue;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    ReleaseAndWait(ref transientAttempt, "token", "timeout");
                    continue;
                }
            }
            finally
            {
                _inFlight.Release();
            }

            RememberBudget(remaining, reset);
            var failure = AppleAdsRules.Classify(status);
            if (failure.Kind == AppleAdsFailureKind.None)
            {
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == AppleAdsFailureKind.Auth || failure.Kind == AppleAdsFailureKind.Validation)
                throw new AppleAdsAuthException(Failure("token", status, text));
            if (failure.Kind == AppleAdsFailureKind.RateLimit)
            {
                var wait = AppleAdsRules.RateWait(retryAfter, reset);
                strikes++;
                if (strikes >= AppleAdsRules.RateStrikes)
                    throw new AppleAdsQuotaException(Failure("token", status, text) + " Três limites seguidos.");
                _gate.NoteThrottled(null);
                Pause(wait);
                continue;
            }

            if (failure.Kind == AppleAdsFailureKind.Transient)
            {
                strikes = 0;
                ReleaseAndWait(ref transientAttempt, "token", text);
                continue;
            }

            throw new AppleAdsPermanentException(Failure("token", status, text));
        }
    }

    private static (string Token, int ExpiresIn) ReadToken(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject;
            var token = root?["access_token"]?.GetValue<string>();
            var expires = root?["expires_in"]?.GetValue<int>() ?? 3600;
            if (string.IsNullOrWhiteSpace(token))
                throw new AppleAdsAuthException("A Apple não devolveu um access token.");
            return (token, expires);
        }
        catch (AppleAdsAuthException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new AppleAdsAuthException("A Apple não devolveu um access token.");
        }
    }

    private async Task InvalidateTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            _token = null;
            _tokenUntil = DateTime.MinValue;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, string label, string detail)
    {
        transientAttempt++;
        if (transientAttempt >= AppleAdsRules.TransientAttempts)
            throw new AppleAdsIncompleteException(Failure(label, 0, detail) + " A tentativa transitória esgotou.");
        var wait = AppleAdsRules.TransientWait(transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = detail.Length > 180 ? detail[..180] : detail;
        Console.Error.WriteLine("[Apple Ads] rede em " + label + "; espera " + wait + ". " + message);
    }

    private async Task HonorPauseAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan wait;
            DateTime until;
            lock (_pause)
            {
                until = _pausedUntil;
                wait = until - DateTime.UtcNow;
            }

            if (wait <= TimeSpan.Zero)
                return;

            await _delay(wait, cancellationToken);
            lock (_pause)
            {
                if (_pausedUntil <= until)
                    _pausedUntil = DateTime.UtcNow;
            }
        }
    }

    private async Task HonorBudgetAsync(CancellationToken cancellationToken)
    {
        int? remaining;
        int? reset;
        lock (_budget)
        {
            remaining = _remaining;
            reset = _resetSeconds;
        }

        var wait = AppleAdsRules.BudgetWait(remaining, reset);
        if (wait <= TimeSpan.Zero)
            return;

        lock (_budget)
        {
            _remaining = null;
            _resetSeconds = null;
        }

        await _delay(wait, cancellationToken);
    }

    private void RememberBudget(int? remaining, int? reset)
    {
        if (remaining is null && reset is null)
            return;
        lock (_budget)
        {
            _remaining = remaining;
            _resetSeconds = reset;
        }
    }

    private void Pause(TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        lock (_pause)
        {
            if (until > _pausedUntil)
                _pausedUntil = until;
        }
    }

    private static int? HeaderSeconds(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues(name, out var values)
            && !response.Content.Headers.TryGetValues(name, out values))
        {
            return null;
        }

        var text = values.FirstOrDefault();
        if (text is null)
            return null;
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;
    }

    private static string Label(AppleAdsFamily family, string from, AppleAdsGranularity? granularity, string? campaignId)
    {
        var grain = granularity switch
        {
            AppleAdsGranularity.Hourly => "horário ",
            AppleAdsGranularity.Daily => "diário ",
            _ => "controle ",
        };
        var id = string.IsNullOrWhiteSpace(campaignId) ? "" : " " + campaignId;
        return grain + family.ToString().ToLowerInvariant() + " " + from + id;
    }

    private static string Failure(string label, int status, string message)
    {
        var text = message.Length > 240 ? message[..240] : message;
        var http = status == 0 ? "" : " HTTP " + status.ToString(CultureInfo.InvariantCulture);
        return "Apple Ads " + label + http + (text.Length == 0 ? "" : ": " + text);
    }
}
