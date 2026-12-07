using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.RtbHouse;

namespace Mkt.Sync.Adapters.RtbHouse;

/// <summary>
/// Panel API v5 com Basic. Uma chamada de stats por vez. 429 espera a janela
/// do <c>X-Resource-Usage</c>. Três seguidos param o run. A lista de
/// conversions não é chamada.
/// </summary>
public sealed class RtbHouseClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _authorization;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _stats = new(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private DateTime _pausedUntil = DateTime.MinValue;

    public RtbHouseClient(
        HttpClient http,
        string email,
        string password,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes(email + ":" + password));
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            RtbHouseRules.Burst,
            RtbHouseRules.MaxPerMinute / 60d,
            RtbHouseRules.MaxPerMinute,
            RtbHouseRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    public async Task<RtbHouseAdvertiserInfo> GetAdvertiserAsync(string hash, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(RtbHouseRules.AdvertiserUrl(hash), "advertiser", stats: false, cancellationToken);
        return RtbHouseRules.ReadAdvertiser(body);
    }

    public async Task<IReadOnlyList<RtbHouseCampaign>> ListCampaignsAsync(string hash, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(RtbHouseRules.CampaignsUrl(hash), "campanhas", stats: false, cancellationToken);
        return RtbHouseRules.ReadCampaigns(body);
    }

    public async Task<IReadOnlyList<RtbHouseCreative>> ListCreativesAsync(string hash, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(RtbHouseRules.CreativesUrl(hash), "criativos", stats: false, cancellationToken);
        return RtbHouseRules.ReadCreatives(body);
    }

    public async Task<IReadOnlyList<RtbHouseStatsRow>> SummaryAsync(string hash, string from, string to, CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(RtbHouseRules.SummaryUrl(hash, from, to), "summary " + from, stats: true, cancellationToken);
        return RtbHouseRules.ReadStats(body);
    }

    public async Task<IReadOnlyList<RtbHouseStatsRow>> StatsAsync(
        string hash,
        RtbHouseGranularity granularity,
        string from,
        string to,
        string? subcampaign,
        CancellationToken cancellationToken)
    {
        var label = subcampaign is null ? "stats " + from : "stats " + subcampaign;
        var body = await GetBodyAsync(
            RtbHouseRules.DetailUrl(hash, granularity, from, to, subcampaign),
            label,
            stats: true,
            cancellationToken);
        return RtbHouseRules.ReadStats(body);
    }

    public void Dispose()
    {
        _stats.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<string> GetBodyAsync(string url, string label, bool stats, CancellationToken cancellationToken)
    {
        var strikes = 0;
        var transientAttempt = 0;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await HonorPauseAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            if (stats)
                await _stats.WaitAsync(cancellationToken);

            int status;
            string text;
            string? usage;
            try
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(stats ? RtbHouseRules.StatsTimeout : RtbHouseRules.EntityTimeout);
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authorization);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    using var response = await _http.SendAsync(request, timeout.Token);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync(timeout.Token);
                    usage = Header(response, "X-Resource-Usage");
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
                if (stats)
                    _stats.Release();
            }

            var failure = RtbHouseRules.Classify(status, text);
            if (failure.Kind == RtbHouseFailureKind.None)
            {
                strikes = 0;
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == RtbHouseFailureKind.GroupBy)
                throw new RtbHouseGroupByException(Failure(label, status, failure.Message));
            if (failure.Kind == RtbHouseFailureKind.Auth)
                throw new RtbHouseAuthException(Failure(label, status, failure.Message));
            if (failure.Kind == RtbHouseFailureKind.Parameter)
                throw new RtbHouseParameterException(Failure(label, status, failure.Message));
            if (failure.Kind == RtbHouseFailureKind.RateLimit)
            {
                strikes++;
                if (strikes >= RtbHouseRules.RateStrikes)
                    throw new RtbHouseQuotaException(Failure(label, status, failure.Message) + " Três limites seguidos.");
                var wait = RtbHouseRules.RateWait(usage);
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[RTB House] limite em " + label + "; espera " + wait + ".");
                continue;
            }

            if (failure.Kind == RtbHouseFailureKind.Transient)
            {
                strikes = 0;
                ReleaseAndWait(ref transientAttempt, label, failure.Message);
                continue;
            }

            throw new RtbHousePermanentException(Failure(label, status, failure.Message));
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, string label, string detail)
    {
        transientAttempt++;
        if (transientAttempt >= RtbHouseRules.TransientAttempts)
            throw new RtbHouseIncompleteException(Failure(label, 0, detail) + " A tentativa transitória esgotou.");
        var wait = RtbHouseRules.TransientWait(transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = detail.Length > 180 ? detail[..180] : detail;
        Console.Error.WriteLine("[RTB House] rede em " + label + "; espera " + wait + ". " + message);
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

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out var content) ? content.FirstOrDefault() : null;

    private static string Failure(string label, int status, string message)
    {
        var text = message.Length > 240 ? message[..240] : message;
        var http = status == 0 ? "" : " HTTP " + status.ToString(CultureInfo.InvariantCulture);
        return "RTB House " + label + http + (text.Length == 0 ? "" : ": " + text);
    }
}
