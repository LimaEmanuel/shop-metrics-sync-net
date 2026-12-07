using System.Globalization;
using System.Net.Http.Headers;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.Threading;
using Mkt.Sync.Core.TikTok;

namespace Mkt.Sync.Adapters.TikTok;

/// <summary>
/// Marketing API v1.3. Limite não vira dado: a mesma consulta espera e repete
/// até voltar, ou até o cancelamento. Três esperas de QPM seguidas de outro
/// 40100 param o run. Parâmetro, token e corte de 20 mil não se repetem.
/// </summary>
public sealed class TikTokClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _accessToken;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _inFlight = new(TikTokRules.PageConcurrency, TikTokRules.PageConcurrency);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private DateTime _pausedUntil = DateTime.MinValue;

    public TikTokClient(
        HttpClient http,
        string accessToken,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _accessToken = accessToken;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            TikTokRules.Burst,
            TikTokRules.RefillPerSecond,
            TikTokRules.MaxPerMinute,
            TikTokRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    public async Task<string> CurrencyAsync(string advertiserId, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(TikTokRules.AdvertiserInfoUrl(advertiserId), "moeda", cancellationToken);
        return TikTokRules.CurrencyOrDefault(TikTokRules.ReadCurrency(body));
    }

    public async Task<TikTokReport> GetReportAsync(TikTokQuery query, CancellationToken cancellationToken)
    {
        TikTokUnstableException? unstable = null;
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                return await FetchReportOnceAsync(query, cancellationToken);
            }
            catch (Exception ex) when (Unwrap(ex) is TikTokUnstableException found)
            {
                unstable = found;
            }
        }

        throw new TikTokIncompleteException(unstable?.Message ?? "O total do relatório mudou entre as páginas.");
    }

    public async Task<IReadOnlyList<TikTokCampaign>> ListCampaignsAsync(
        string advertiserId,
        IReadOnlyList<string>? campaignIds,
        CancellationToken cancellationToken)
    {
        TikTokUnstableException? unstable = null;
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                return await FetchCampaignsOnceAsync(advertiserId, campaignIds, cancellationToken);
            }
            catch (Exception ex) when (Unwrap(ex) is TikTokUnstableException found)
            {
                unstable = found;
            }
        }

        throw new TikTokIncompleteException(unstable?.Message ?? "O total de campanhas mudou entre as páginas.");
    }

    public void Dispose()
    {
        _inFlight.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<TikTokReport> FetchReportOnceAsync(TikTokQuery query, CancellationToken cancellationToken)
    {
        var first = await GetReportPageAsync(query, 1, totals: true, cancellationToken);
        if (first.Truncated)
            throw new TikTokVolumeException(query.Label + " cortado em 20 mil anúncios.");
        if (first.TotalNumber > TikTokRules.MaxPages * TikTokRules.PageSize || first.TotalPage > TikTokRules.MaxPages)
            throw new TikTokIncompleteException(query.Label + " passou de " + TikTokRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");

        if (first.TotalPage <= 1)
            return Closed(query.Label, first.Rows, first);

        var indexes = Enumerable.Range(2, first.TotalPage - 1).ToArray();
        var rest = await TaskMap.All(indexes, TikTokRules.PageConcurrency, async (page, _) =>
        {
            var got = await GetReportPageAsync(query, page, totals: false, cancellationToken);
            if (got.Truncated)
                throw new TikTokVolumeException(query.Label + " cortado em 20 mil anúncios.");
            if (got.TotalNumber != first.TotalNumber || got.TotalPage != first.TotalPage)
                throw new TikTokUnstableException(query.Label + " mudou o total no meio da paginação.");
            if (got.Page != page)
                throw new TikTokIncompleteException(query.Label + " devolveu a página " + got.Page.ToString(CultureInfo.InvariantCulture) + " no lugar da " + page.ToString(CultureInfo.InvariantCulture) + ".");
            return got;
        }, cancellationToken);

        var rows = new List<TikTokRawRow>(first.TotalNumber);
        rows.AddRange(first.Rows);
        foreach (var page in rest)
            rows.AddRange(page.Rows);
        return Closed(query.Label, rows, first);
    }

    private async Task<IReadOnlyList<TikTokCampaign>> FetchCampaignsOnceAsync(
        string advertiserId,
        IReadOnlyList<string>? campaignIds,
        CancellationToken cancellationToken)
    {
        var firstBody = await GetBodyAsync(TikTokRules.CampaignUrl(advertiserId, 1, campaignIds), "campanhas p1", cancellationToken);
        var first = TikTokRules.ReadCampaignPage(firstBody);
        if (first.TotalNumber > TikTokRules.MaxPages * TikTokRules.PageSize || first.TotalPage > TikTokRules.MaxPages)
            throw new TikTokIncompleteException("Campanhas passaram de " + TikTokRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
        if (first.TotalPage <= 1)
        {
            if (first.Rows.Count != first.TotalNumber)
                throw new TikTokIncompleteException("Campanhas incompletas: " + first.Rows.Count.ToString(CultureInfo.InvariantCulture) + " de " + first.TotalNumber.ToString(CultureInfo.InvariantCulture) + ".");
            return first.Rows;
        }

        var indexes = Enumerable.Range(2, first.TotalPage - 1).ToArray();
        var rest = await TaskMap.All(indexes, TikTokRules.PageConcurrency, async (page, _) =>
        {
            var body = await GetBodyAsync(TikTokRules.CampaignUrl(advertiserId, page, campaignIds), "campanhas p" + page.ToString(CultureInfo.InvariantCulture), cancellationToken);
            var got = TikTokRules.ReadCampaignPage(body);
            if (got.TotalNumber != first.TotalNumber || got.TotalPage != first.TotalPage)
                throw new TikTokUnstableException("A lista de campanhas mudou o total no meio da paginação.");
            return got.Rows;
        }, cancellationToken);

        var rows = new List<TikTokCampaign>(first.TotalNumber);
        rows.AddRange(first.Rows);
        foreach (var page in rest)
            rows.AddRange(page);
        if (rows.Count != first.TotalNumber)
            throw new TikTokIncompleteException("Campanhas incompletas: " + rows.Count.ToString(CultureInfo.InvariantCulture) + " de " + first.TotalNumber.ToString(CultureInfo.InvariantCulture) + ".");
        return rows;
    }

    private async Task<TikTokPage> GetReportPageAsync(TikTokQuery query, int page, bool totals, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(
            TikTokRules.ReportUrl(query, page, totals),
            query.Label + " p" + page.ToString(CultureInfo.InvariantCulture),
            cancellationToken);
        return TikTokRules.ReadReportPage(body, null);
    }

    private static TikTokReport Closed(string label, IReadOnlyList<TikTokRawRow> rows, TikTokPage first)
    {
        if (rows.Count != first.TotalNumber)
            throw new TikTokIncompleteException(
                label
                + " incompleto: "
                + rows.Count.ToString(CultureInfo.InvariantCulture)
                + " de "
                + first.TotalNumber.ToString(CultureInfo.InvariantCulture)
                + ".");
        return new TikTokReport(rows, first.TotalSpend, first.TotalNumber, false);
    }

    private async Task<string> GetBodyAsync(string url, string label, CancellationToken cancellationToken)
    {
        var appStrikes = 0;
        var transientAttempt = 0;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await HonorPauseAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            await _inFlight.WaitAsync(cancellationToken);
            int status;
            string text;
            string? throttle;
            try
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TikTokRules.RequestTimeout);
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("Access-Token", _accessToken);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    using var response = await _http.SendAsync(request, timeout.Token);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync(timeout.Token);
                    throttle = Header(response, "X-Tt-Ads-Throttle");
                }
                catch (HttpRequestException ex)
                {
                    ReleaseAndWait(ref transientAttempt, null, label, ex.Message);
                    continue;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    ReleaseAndWait(ref transientAttempt, null, label, "timeout");
                    continue;
                }
            }
            finally
            {
                _inFlight.Release();
            }

            var failure = TikTokRules.Classify(status, text, throttle);
            if (failure.Kind == TikTokFailureKind.None)
            {
                if (TikTokRules.IsTruncated(throttle))
                    throw new TikTokVolumeException(Failure(label, status, failure));
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == TikTokFailureKind.Volume)
                throw new TikTokVolumeException(Failure(label, status, failure));
            if (failure.Kind == TikTokFailureKind.Incomplete)
                throw new TikTokIncompleteException(Failure(label, status, failure));
            if (failure.Kind == TikTokFailureKind.Auth)
                throw new TikTokAuthException(Failure(label, status, failure));
            if (failure.Kind == TikTokFailureKind.Permission)
                throw new TikTokPermissionException(Failure(label, status, failure));
            if (failure.Kind == TikTokFailureKind.Parameter)
                throw new TikTokParameterException(Failure(label, status, failure));
            if (failure.Kind == TikTokFailureKind.RateLimit)
            {
                var code = failure.Code;
                if (code is 40016 or 40100)
                {
                    appStrikes++;
                    if (appStrikes > TikTokRules.QpmStrikes)
                        throw new TikTokQuotaException(Failure(label, status, failure) + " A cota diária do app não liberou.");
                }

                var wait = TikTokRules.RateWait(code, code is 40016 or 40100 ? appStrikes : ++transientAttempt);
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[TikTok] limite em " + label + "; espera " + wait.ToString() + ".");
                continue;
            }

            if (failure.Kind == TikTokFailureKind.Transient)
            {
                ReleaseAndWait(ref transientAttempt, failure.Code, label, failure.Message);
                continue;
            }

            throw new TikTokPermanentException(Failure(label, status, failure));
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, int? code, string label, string detail)
    {
        transientAttempt++;
        var wait = TikTokRules.RateWait(code, transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = ConnectionIds.Redact(detail);
        if (message.Length > 180)
            message = message[..180];
        Console.Error.WriteLine("[TikTok] rede em " + label + "; espera " + wait.ToString() + ". " + message);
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

    private void Pause(TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        lock (_pause)
        {
            if (until > _pausedUntil)
                _pausedUntil = until;
        }
    }

    private static Exception Unwrap(Exception exception)
    {
        if (exception is TikTokUnstableException)
            return exception;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                var found = Unwrap(inner);
                if (found is TikTokUnstableException)
                    return found;
            }
        }

        if (exception.InnerException is Exception innerException && innerException != exception)
        {
            var found = Unwrap(innerException);
            if (found is TikTokUnstableException)
                return found;
        }

        return exception;
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out var content) ? content.FirstOrDefault() : null;

    private static string Failure(string label, int status, TikTokFailure failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        var code = failure.Code is int value ? " código " + value.ToString(CultureInfo.InvariantCulture) : "";
        return "TikTok " + label + " HTTP " + status.ToString(CultureInfo.InvariantCulture) + code + (message.Length == 0 ? "" : ": " + message);
    }
}
