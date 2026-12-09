using Mkt.Sync.Core.Integrity;

namespace Mkt.Sync.Tests;

public class DaySettleTests
{
    [Fact]
    public void Lag_counts_from_the_end_of_the_day_in_the_account_timezone()
    {
        // 10/03/2026 em São Paulo acaba às 11/03 03:00 UTC.
        var meta = DaySettle.SettleAt("meta", "2026-03-10", "America/Sao_Paulo");
        Assert.Equal(new DateTime(2026, 3, 19, 3, 0, 0, DateTimeKind.Utc), meta);

        // O mesmo dia em UTC acaba três horas antes, e o prazo acompanha.
        var utc = DaySettle.SettleAt("meta", "2026-03-10", "Etc/UTC");
        Assert.Equal(new DateTime(2026, 3, 19, 0, 0, 0, DateTimeKind.Utc), utc);
        Assert.Equal(TimeSpan.FromHours(3), meta - utc);
    }

    [Fact]
    public void Each_platform_has_its_own_deadline()
    {
        Assert.Equal(TimeSpan.FromHours(192), DaySettle.Lag("meta"));
        Assert.Equal(TimeSpan.FromHours(96), DaySettle.Lag("google_ads"));
        Assert.Equal(TimeSpan.FromHours(72), DaySettle.Lag("ga4"));
        Assert.Equal(TimeSpan.FromHours(48), DaySettle.Lag("appsflyer"));
        Assert.Equal(TimeSpan.FromHours(36), DaySettle.Lag("vtex"));
    }

    /// <summary>
    /// As 16 plataformas que o motor coleta precisam ter prazo. Plataforma nova
    /// sem prazo tem de estourar aqui, não em produção.
    /// </summary>
    [Fact]
    public void Every_collected_platform_declares_a_deadline()
    {
        string[] collected =
        [
            "vtex", "shopify", "nuvemshop", "uappi", "tray", "uoou",
            "ga4", "google_ads", "meta", "tiktok", "pinterest",
            "microsoft_ads", "openai_ads", "rtb_house", "apple_ads", "appsflyer",
        ];
        Assert.Equal(16, collected.Length);
        foreach (var platform in collected)
            Assert.True(DaySettle.Lag(platform) > TimeSpan.Zero, platform);
        Assert.Equal(collected.Length, DaySettle.KnownPlatforms.Count);
    }

    [Fact]
    public void Unknown_platform_throws_instead_of_taking_a_default()
    {
        var error = Assert.Throws<ArgumentException>(() => DaySettle.Lag("merchant"));
        Assert.Contains("merchant", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Has_settled_compares_against_the_deadline()
    {
        var settle = DaySettle.SettleAt("vtex", "2026-03-10", "America/Sao_Paulo");
        Assert.False(DaySettle.HasSettled("vtex", "2026-03-10", "America/Sao_Paulo", settle.AddSeconds(-1)));
        Assert.True(DaySettle.HasSettled("vtex", "2026-03-10", "America/Sao_Paulo", settle));
    }
}
