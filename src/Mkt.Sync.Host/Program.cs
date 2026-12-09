using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Host.Api;
using Mkt.Sync.Host.Hosting;
using Mkt.Sync.Host.Ga4;
using Mkt.Sync.Host.GoogleAds;
using Mkt.Sync.Host.Meta;
using Mkt.Sync.Host.Nuvemshop;
using Mkt.Sync.Host.Shopify;
using Mkt.Sync.Host.AppleAds;
using Mkt.Sync.Host.MicrosoftAds;
using Mkt.Sync.Host.AppsFlyer;
using Mkt.Sync.Host.RtbHouse;
using Mkt.Sync.Host.OpenAiAds;
using Mkt.Sync.Host.Pinterest;
using Mkt.Sync.Host.TikTok;
using Mkt.Sync.Host.Tray;
using Mkt.Sync.Host.Uappi;
using Mkt.Sync.Host.Uoou;
using Mkt.Sync.Host.Vtex;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Control;

if (args.Length > 0 && args[0].Equals("vtex", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await VtexSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("shopify", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await ShopifySyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("uappi", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await UappiSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("uoou", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await UoouSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("nuvemshop", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await NuvemshopSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("tray", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await TraySyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("ga4", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await Ga4SyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("google-ads", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await GoogleAdsSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("meta", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await MetaSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("tiktok", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await TikTokSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("pinterest", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await PinterestSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("openai-ads", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await OpenAiAdsSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("appsflyer", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await AppsFlyerSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("rtb-house", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await RtbHouseSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("apple-ads", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await AppleAdsSyncCli.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0].Equals("microsoft-ads", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await MicrosoftAdsSyncCli.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);

var env = DashboardEnvironment.LoadFrom(builder.Environment.ContentRootPath);
builder.Services.AddSingleton(new SyncDatabase(env.GetValueOrDefault("DATABASE_URL")));
builder.Services.AddSingleton(new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")));
builder.Services.AddSingleton<AccountConnectionReader>();
builder.Services.AddHttpClient<AccountConnectionProbe>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<SyncControlStore>();
builder.Services.AddSingleton<SyncControlReader>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncControlReader>());
builder.Services.AddHostedService<DispatcherWorker>();

var app = builder.Build();

app.UseHttpsRedirection();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = SyncEngine.Name }));
ConnectionEndpoints.Map(app);
MerchantEndpoints.Map(app);

app.MapGet("/health/ready", async (SyncDatabase database, TokenProtector protector, CancellationToken cancellationToken) =>
{
    try
    {
        var report = await ReadyCheck.RunAsync(database, protector, cancellationToken);
        return Results.Ok(report);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Json(
            new { status = "error", message = ex.Message },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.Run();
