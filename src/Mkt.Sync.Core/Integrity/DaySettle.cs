using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Core.Integrity;

/// <summary>
/// Quando um dia para de se mexer.
///
/// É o instante a partir do qual uma releitura que feche contra o controle da
/// plataforma pode marcar o dia como confiável. Substitui as dez
/// <c>CompletionStatus</c> de calendário, que diziam "complete" só porque o dia
/// envelheceu — sem ninguém ter relido nada.
///
/// O prazo conta do fim do dia no fuso da conta, não em UTC: um dia de uma loja
/// em São Paulo acaba três horas depois do mesmo dia em UTC.
/// </summary>
public static class DaySettle
{
    /// <summary>
    /// Prazo de cada plataforma, em horas depois do fim do dia local.
    ///
    /// Meta: 192 h, a janela de atribuição de 7 dias por clique — antes disso o
    /// número ainda sobe sozinho. Google Ads: 96 h, pela conversão tardia.
    /// TikTok, Pinterest e GA4: 72 h. RTB House, Apple, Microsoft, OpenAI e
    /// AppsFlyer: 48 h. Loja: 36 h, que cobre o pedido lançado perto da meia-noite
    /// e a mudança de status no dia seguinte.
    /// </summary>
    private static readonly Dictionary<string, int> LagHours = new(StringComparer.Ordinal)
    {
        ["meta"] = 192,
        ["google_ads"] = 96,
        ["tiktok"] = 72,
        ["pinterest"] = 72,
        ["ga4"] = 72,
        ["rtb_house"] = 48,
        ["apple_ads"] = 48,
        ["microsoft_ads"] = 48,
        ["openai_ads"] = 48,
        ["appsflyer"] = 48,
        ["vtex"] = 36,
        ["shopify"] = 36,
        ["nuvemshop"] = 36,
        ["uappi"] = 36,
        ["tray"] = 36,
        ["uoou"] = 36,
    };

    public static IReadOnlyCollection<string> KnownPlatforms => LagHours.Keys;

    /// <summary>
    /// Lança para plataforma desconhecida, de propósito: um default silencioso
    /// daria a ela um prazo errado para sempre, e ninguém perceberia.
    /// </summary>
    public static TimeSpan Lag(string platform)
    {
        if (!LagHours.TryGetValue(platform, out var hours))
            throw new ArgumentException("Plataforma sem prazo de fechamento: " + platform, nameof(platform));
        return TimeSpan.FromHours(hours);
    }

    /// <summary>
    /// Fim do dia no fuso da conta, mais o prazo da plataforma, em UTC.
    /// </summary>
    public static DateTime SettleAt(string platform, string ymd, string? accountTimeZone)
    {
        var zone = AccountTime.NormalizeTimeZone(accountTimeZone);
        // DayBounds.To é o último milissegundo do dia; o fim do dia é o próximo.
        var endOfDay = AccountTime.DayBounds(zone, ymd).To.AddMilliseconds(1);
        return endOfDay + Lag(platform);
    }

    /// <summary>
    /// O dia já parou de se mexer neste instante? Sozinho não fecha nada: só uma
    /// coleta que feche contra o controle leva de <c>open</c> a <c>closed</c>.
    /// </summary>
    public static bool HasSettled(string platform, string ymd, string? accountTimeZone, DateTime nowUtc)
        => Utc(nowUtc) >= SettleAt(platform, ymd, accountTimeZone);

    internal static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
