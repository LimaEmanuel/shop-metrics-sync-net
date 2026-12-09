using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using MySqlConnector;

namespace Mkt.Sync.Persistence;

public sealed record AccountConnectionLoad(bool AccountFound, IReadOnlyList<ConnectionTarget> Targets);

public sealed class AccountConnectionReader(SyncDatabase database, TokenProtector protector)
{
    public Task<AccountConnectionLoad> LoadAsync(string? accountId, string? platform, CancellationToken cancellationToken)
    {
        return database.ReadAsync((connection, token) => LoadAsync(connection, accountId, platform, token), cancellationToken);
    }

    private async Task<AccountConnectionLoad> LoadAsync(
        MySqlConnection connection,
        string? accountId,
        string? platform,
        CancellationToken cancellationToken)
    {
        var accounts = await ReadAccountsAsync(connection, accountId, cancellationToken);
        if (accountId is not null && accounts.Count == 0)
            return new AccountConnectionLoad(false, []);

        var google = await LoadGoogleAsync(connection, accounts, cancellationToken);
        var meta = await LoadTokenAsync(connection, "meta_connections", "access_token", Ids(accounts, row => row.MetaConnectionId), cancellationToken);
        var tiktok = await LoadTokenAsync(connection, "tiktok_connections", "access_token", Ids(accounts, row => row.TikTokConnectionId), cancellationToken);
        var pinterest = await LoadTokenAsync(connection, "pinterest_connections", "access_token", Ids(accounts, row => row.PinterestConnectionId), cancellationToken);
        var microsoft = await LoadMicrosoftAsync(connection, accounts, cancellationToken);
        var openai = await LoadTokenAsync(connection, "openai_connections", "api_key", Ids(accounts, row => row.OpenAiConnectionId), cancellationToken);
        var rtb = await LoadRtbAsync(connection, accounts, cancellationToken);
        var apple = await LoadAppleAsync(connection, accounts, cancellationToken);
        var appsFlyer = await LoadTokenAsync(connection, "appsflyer_connections", "api_token", Ids(accounts, row => row.AppsFlyerConnectionId), cancellationToken);
        var appsFlyerApps = await LoadAppsFlyerAppsAsync(connection, accountId, cancellationToken);
        var metaExtras = await LoadMetaExtrasAsync(connection, accountId, cancellationToken);

        var targets = new List<ConnectionTarget>();
        foreach (var account in accounts)
            AddAccount(targets, account, google, meta, tiktok, pinterest, microsoft, openai, rtb, apple, appsFlyer, appsFlyerApps, metaExtras);

        if (!string.IsNullOrWhiteSpace(platform))
            targets.RemoveAll(target => target.Platform != platform);

        return new AccountConnectionLoad(true, targets);
    }

    private void AddAccount(
        List<ConnectionTarget> targets,
        AccountRow account,
        IReadOnlyDictionary<string, GoogleCred> google,
        IReadOnlyDictionary<string, SecretCred> meta,
        IReadOnlyDictionary<string, SecretCred> tiktok,
        IReadOnlyDictionary<string, SecretCred> pinterest,
        IReadOnlyDictionary<string, MicrosoftCred> microsoft,
        IReadOnlyDictionary<string, SecretCred> openai,
        IReadOnlyDictionary<string, RtbCred> rtb,
        IReadOnlyDictionary<string, AppleCred> apple,
        IReadOnlyDictionary<string, SecretCred> appsFlyer,
        IReadOnlyDictionary<string, List<string>> appsFlyerApps,
        IReadOnlyDictionary<string, List<string>> metaExtras)
    {
        if (!string.IsNullOrWhiteSpace(account.GoogleAdsCustomerId))
            AddGoogle(targets, account, ConnectionPlatforms.GoogleAds, account.GoogleAdsCustomerId, google);
        if (!string.IsNullOrWhiteSpace(account.Ga4PropertyId))
            AddGoogle(targets, account, ConnectionPlatforms.Ga4, account.Ga4PropertyId, google);
        if (!string.IsNullOrWhiteSpace(account.MetaAdAccountId))
            AddToken(targets, account, ConnectionPlatforms.Meta, account.MetaAdAccountId, account.MetaConnectionId, meta, "accessToken");

        if (account.MetaConnectionId is not null && metaExtras.TryGetValue(account.Id, out var extras))
        {
            var primary = account.MetaAdAccountId is null ? null : Digits(account.MetaAdAccountId);
            foreach (var extra in extras)
            {
                if (primary is not null && Digits(extra) == primary)
                    continue;
                AddToken(targets, account, ConnectionPlatforms.Meta, extra, account.MetaConnectionId, meta, "accessToken");
            }
        }

        if (!string.IsNullOrWhiteSpace(account.TikTokAdAccountId))
            AddToken(targets, account, ConnectionPlatforms.TikTok, account.TikTokAdAccountId, account.TikTokConnectionId, tiktok, "accessToken");
        if (!string.IsNullOrWhiteSpace(account.PinterestAdAccountId))
            AddToken(targets, account, ConnectionPlatforms.Pinterest, account.PinterestAdAccountId, account.PinterestConnectionId, pinterest, "accessToken");
        if (!string.IsNullOrWhiteSpace(account.MicrosoftAdAccountId))
            AddMicrosoft(targets, account, microsoft);
        if (!string.IsNullOrWhiteSpace(account.OpenAiAdAccountId))
            AddToken(targets, account, ConnectionPlatforms.OpenAiAds, account.OpenAiAdAccountId, account.OpenAiConnectionId, openai, "apiKey");
        if (!string.IsNullOrWhiteSpace(account.RtbHouseAdvertiserHash))
            AddRtb(targets, account, rtb);
        if (!string.IsNullOrWhiteSpace(account.AppleAdsAdAccountId))
            AddApple(targets, account, apple);
        if (!string.IsNullOrWhiteSpace(account.AppsFlyerConnectionId))
            AddAppsFlyer(targets, account, appsFlyer, appsFlyerApps);

        AddStore(targets, account);
    }

    private void AddGoogle(
        List<ConnectionTarget> targets,
        AccountRow account,
        string platform,
        string target,
        IReadOnlyDictionary<string, GoogleCred> google)
    {
        if (string.IsNullOrWhiteSpace(account.GoogleConnectionId) || !google.TryGetValue(account.GoogleConnectionId, out var cred))
        {
            Add(targets, account, platform, target, account.GoogleConnectionId, "Conexão Google não vinculada.", []);
            return;
        }

        Add(targets, account, platform, target, account.GoogleConnectionId, cred.Error, new Dictionary<string, string>
        {
            ["clientId"] = cred.ClientId,
            ["clientSecret"] = cred.ClientSecret,
            ["developerToken"] = cred.DeveloperToken,
            ["refreshToken"] = cred.RefreshToken,
            ["loginCustomerId"] = account.GoogleAdsLoginCustomerId ?? "",
        });
    }

    private static void AddToken(
        List<ConnectionTarget> targets,
        AccountRow account,
        string platform,
        string target,
        string? connectionId,
        IReadOnlyDictionary<string, SecretCred> credentials,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || !credentials.TryGetValue(connectionId, out var cred))
        {
            Add(targets, account, platform, target, connectionId, "Conexão não vinculada.", []);
            return;
        }

        Add(targets, account, platform, target, connectionId, cred.Error, new Dictionary<string, string>
        {
            [fieldName] = cred.Secret,
        });
    }

    private static void AddMicrosoft(List<ConnectionTarget> targets, AccountRow account, IReadOnlyDictionary<string, MicrosoftCred> credentials)
    {
        if (string.IsNullOrWhiteSpace(account.MicrosoftConnectionId) || !credentials.TryGetValue(account.MicrosoftConnectionId, out var cred))
        {
            Add(targets, account, ConnectionPlatforms.MicrosoftAds, account.MicrosoftAdAccountId!, account.MicrosoftConnectionId, "Conexão Microsoft não vinculada.", []);
            return;
        }

        Add(targets, account, ConnectionPlatforms.MicrosoftAds, account.MicrosoftAdAccountId!, account.MicrosoftConnectionId, cred.Error, new Dictionary<string, string>
        {
            ["clientId"] = cred.ClientId,
            ["clientSecret"] = cred.ClientSecret,
            ["developerToken"] = cred.DeveloperToken,
            ["refreshToken"] = cred.RefreshToken,
            ["customerId"] = account.MicrosoftCustomerId ?? "",
        });
    }

    private static void AddRtb(List<ConnectionTarget> targets, AccountRow account, IReadOnlyDictionary<string, RtbCred> credentials)
    {
        if (string.IsNullOrWhiteSpace(account.RtbHouseConnectionId) || !credentials.TryGetValue(account.RtbHouseConnectionId, out var cred))
        {
            Add(targets, account, ConnectionPlatforms.RtbHouse, account.RtbHouseAdvertiserHash!, account.RtbHouseConnectionId, "Conexão RTB House não vinculada.", []);
            return;
        }

        Add(targets, account, ConnectionPlatforms.RtbHouse, account.RtbHouseAdvertiserHash!, account.RtbHouseConnectionId, cred.Error, new Dictionary<string, string>
        {
            ["email"] = cred.Email,
            ["password"] = cred.Password,
        });
    }

    private static void AddApple(List<ConnectionTarget> targets, AccountRow account, IReadOnlyDictionary<string, AppleCred> credentials)
    {
        if (string.IsNullOrWhiteSpace(account.AppleAdsConnectionId) || !credentials.TryGetValue(account.AppleAdsConnectionId, out var cred))
        {
            Add(targets, account, ConnectionPlatforms.AppleAds, account.AppleAdsAdAccountId!, account.AppleAdsConnectionId, "Conexão Apple Ads não vinculada.", []);
            return;
        }

        Add(targets, account, ConnectionPlatforms.AppleAds, account.AppleAdsAdAccountId!, account.AppleAdsConnectionId, cred.Error, new Dictionary<string, string>
        {
            ["clientId"] = cred.ClientId,
            ["teamId"] = cred.TeamId,
            ["keyId"] = cred.KeyId,
            ["privateKey"] = cred.PrivateKey,
        });
    }

    private static void AddAppsFlyer(
        List<ConnectionTarget> targets,
        AccountRow account,
        IReadOnlyDictionary<string, SecretCred> credentials,
        IReadOnlyDictionary<string, List<string>> appsByAccount)
    {
        var apps = appsByAccount.TryGetValue(account.Id, out var linked) ? linked : [];
        if (apps.Count == 0)
        {
            Add(targets, account, ConnectionPlatforms.AppsFlyer, "", account.AppsFlyerConnectionId, "Conexão AppsFlyer sem app ligado.", []);
            return;
        }

        if (string.IsNullOrWhiteSpace(account.AppsFlyerConnectionId) || !credentials.TryGetValue(account.AppsFlyerConnectionId, out var cred))
        {
            foreach (var app in apps)
                Add(targets, account, ConnectionPlatforms.AppsFlyer, app, account.AppsFlyerConnectionId, "Conexão não vinculada.", []);
            return;
        }

        foreach (var app in apps)
        {
            Add(targets, account, ConnectionPlatforms.AppsFlyer, app, account.AppsFlyerConnectionId, cred.Error, new Dictionary<string, string>
            {
                ["apiToken"] = cred.Secret,
            });
        }
    }

    private void AddStore(List<ConnectionTarget> targets, AccountRow account)
    {
        var selected = account.EcommercePlatform?.Trim().ToLowerInvariant();
        if (selected == ConnectionPlatforms.Vtex || (selected is null && !string.IsNullOrWhiteSpace(account.VtexAccountName)))
            AddVtex(targets, account);
        if (selected == ConnectionPlatforms.Shopify || (selected is null && !string.IsNullOrWhiteSpace(account.ShopifyDomain)))
            AddShopify(targets, account);
        if (selected == ConnectionPlatforms.Nuvemshop || (selected is null && !string.IsNullOrWhiteSpace(account.NuvemshopStoreId)))
            AddNuvemshop(targets, account);
        if (selected == ConnectionPlatforms.Uappi || (selected is null && !string.IsNullOrWhiteSpace(account.UappiApiKey)))
            AddUappi(targets, account);
        if (selected == ConnectionPlatforms.Tray || (selected is null && !string.IsNullOrWhiteSpace(account.TrayApiAddress)))
            AddTray(targets, account);
        if (selected == ConnectionPlatforms.Uoou || (selected is null && !string.IsNullOrWhiteSpace(account.UoouToken)))
            AddUoou(targets, account);
    }

    private void AddVtex(List<ConnectionTarget> targets, AccountRow account)
    {
        var name = ConnectionIds.VtexAccount(account.VtexAccountName ?? "");
        Add(targets, account, ConnectionPlatforms.Vtex, name, null, null, new Dictionary<string, string>
        {
            ["appKey"] = Plain(account.VtexAppKey),
            ["appToken"] = Plain(account.VtexAppToken),
            ["environment"] = account.VtexEnvironment == "global" ? "global" : "br",
        });
    }

    private void AddShopify(List<ConnectionTarget> targets, AccountRow account)
    {
        var (token, error) = Secret(account.ShopifyToken);
        Add(targets, account, ConnectionPlatforms.Shopify, account.ShopifyDomain ?? "", null, error, new Dictionary<string, string>
        {
            ["accessToken"] = token ?? "",
        });
    }

    private void AddNuvemshop(List<ConnectionTarget> targets, AccountRow account)
    {
        var (token, error) = Secret(account.NuvemshopToken);
        Add(targets, account, ConnectionPlatforms.Nuvemshop, account.NuvemshopStoreId ?? "", null, error, new Dictionary<string, string>
        {
            ["accessToken"] = token ?? "",
        });
    }

    private void AddUappi(List<ConnectionTarget> targets, AccountRow account)
    {
        var (apiKey, keyError) = Secret(account.UappiApiKey);
        var (secret, secretError) = Secret(account.UappiSecretKey);
        var apiBase = account.UappiApiBase?.Trim() ?? "";
        if (apiBase.Length > 0 && !apiBase.Contains("://", StringComparison.Ordinal))
            apiBase = "https://" + apiBase;
        Add(targets, account, ConnectionPlatforms.Uappi, apiBase, null, keyError ?? secretError, new Dictionary<string, string>
        {
            ["apiBase"] = apiBase.TrimEnd('/'),
            ["apiKey"] = apiKey ?? "",
            ["secretKey"] = secret ?? "",
        });
    }

    private void AddTray(List<ConnectionTarget> targets, AccountRow account)
    {
        var (token, error) = Secret(account.TrayAccessToken);
        var expired = account.TrayAccessTokenExpiresAt is not null && account.TrayAccessTokenExpiresAt <= DateTime.UtcNow;
        Add(targets, account, ConnectionPlatforms.Tray, account.TrayApiAddress ?? "", null, error, new Dictionary<string, string>
        {
            ["apiAddress"] = account.TrayApiAddress?.TrimEnd('/') ?? "",
            ["accessToken"] = token ?? "",
            ["expired"] = expired ? "true" : "false",
        });
    }

    private void AddUoou(List<ConnectionTarget> targets, AccountRow account)
    {
        var (token, error) = Secret(account.UoouToken);
        var apiBase = account.UoouApiBase?.Trim() ?? "";
        if (apiBase.Length > 0 && !apiBase.Contains("://", StringComparison.Ordinal))
            apiBase = "https://" + apiBase;
        Add(targets, account, ConnectionPlatforms.Uoou, account.UoouChannelCode ?? "", null, error, new Dictionary<string, string>
        {
            ["token"] = token ?? "",
            ["channelCode"] = account.UoouChannelCode ?? "",
            ["apiBase"] = string.IsNullOrWhiteSpace(apiBase) ? "https://api.uoou.com.br/api/v1" : apiBase.TrimEnd('/'),
        });
    }

    private string Plain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        if (!ConnectionIds.LooksEncrypted(value))
            return value;
        var (secret, _) = Secret(value);
        return secret ?? "";
    }

    private (string? Value, string? Error) Secret(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return (null, "Credencial ausente.");
        try
        {
            return (protector.Decrypt(stored), null);
        }
        catch (CryptographicException)
        {
            return (null, "Não foi possível ler a credencial.");
        }
    }

    private static void Add(
        List<ConnectionTarget> targets,
        AccountRow account,
        string platform,
        string target,
        string? connectionId,
        string? error,
        Dictionary<string, string> fields)
    {
        targets.Add(new ConnectionTarget
        {
            AccountId = account.Id,
            AccountName = account.Name,
            AccountStatus = account.Status,
            Platform = platform,
            Target = target,
            ConnectionId = connectionId,
            CredentialError = error,
            Fields = fields,
        });
    }

    private static string Digits(string value) =>
        value.StartsWith("act_", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;

    private static List<string> Ids(IEnumerable<AccountRow> accounts, Func<AccountRow, string?> select) =>
        accounts.Select(select).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToList();

    private async Task<Dictionary<string, GoogleCred>> LoadGoogleAsync(
        MySqlConnection connection,
        IReadOnlyList<AccountRow> accounts,
        CancellationToken cancellationToken)
    {
        var rows = await InQueryAsync(
            connection,
            "SELECT id, client_id, client_secret, developer_token, refresh_token FROM google_connections WHERE id IN",
            Ids(accounts, row => row.GoogleConnectionId),
            reader =>
            {
                var clientSecret = Secret(Str(reader, "client_secret"));
                var developer = Secret(Str(reader, "developer_token"));
                var refresh = Secret(Str(reader, "refresh_token"));
                return new GoogleCred(
                    Str(reader, "id") ?? "",
                    Str(reader, "client_id") ?? "",
                    clientSecret.Value ?? "",
                    developer.Value ?? "",
                    refresh.Value ?? "",
                    clientSecret.Error ?? developer.Error ?? refresh.Error);
            },
            cancellationToken);
        return rows.ToDictionary(row => row.Id);
    }

    private async Task<Dictionary<string, SecretCred>> LoadTokenAsync(
        MySqlConnection connection,
        string table,
        string column,
        IReadOnlyList<string> ids,
        CancellationToken cancellationToken)
    {
        var rows = await InQueryAsync(
            connection,
            "SELECT id, " + column + " AS secret FROM " + table + " WHERE id IN",
            ids,
            reader =>
            {
                var secret = Secret(Str(reader, "secret"));
                return new SecretCred(Str(reader, "id") ?? "", secret.Value ?? "", secret.Error);
            },
            cancellationToken);
        return rows.ToDictionary(row => row.Id);
    }

    private async Task<Dictionary<string, MicrosoftCred>> LoadMicrosoftAsync(
        MySqlConnection connection,
        IReadOnlyList<AccountRow> accounts,
        CancellationToken cancellationToken)
    {
        var rows = await InQueryAsync(
            connection,
            "SELECT id, client_id, client_secret, developer_token, refresh_token FROM microsoft_connections WHERE id IN",
            Ids(accounts, row => row.MicrosoftConnectionId),
            reader =>
            {
                var clientSecret = Secret(Str(reader, "client_secret"));
                var developer = Secret(Str(reader, "developer_token"));
                var refresh = Secret(Str(reader, "refresh_token"));
                return new MicrosoftCred(
                    Str(reader, "id") ?? "",
                    Str(reader, "client_id") ?? "",
                    clientSecret.Value ?? "",
                    developer.Value ?? "",
                    refresh.Value ?? "",
                    clientSecret.Error ?? developer.Error ?? refresh.Error);
            },
            cancellationToken);
        return rows.ToDictionary(row => row.Id);
    }

    private async Task<Dictionary<string, RtbCred>> LoadRtbAsync(
        MySqlConnection connection,
        IReadOnlyList<AccountRow> accounts,
        CancellationToken cancellationToken)
    {
        var rows = await InQueryAsync(
            connection,
            "SELECT id, email, password FROM rtb_house_connections WHERE id IN",
            Ids(accounts, row => row.RtbHouseConnectionId),
            reader =>
            {
                var password = Secret(Str(reader, "password"));
                return new RtbCred(Str(reader, "id") ?? "", Str(reader, "email") ?? "", password.Value ?? "", password.Error);
            },
            cancellationToken);
        return rows.ToDictionary(row => row.Id);
    }

    private async Task<Dictionary<string, AppleCred>> LoadAppleAsync(
        MySqlConnection connection,
        IReadOnlyList<AccountRow> accounts,
        CancellationToken cancellationToken)
    {
        var rows = await InQueryAsync(
            connection,
            "SELECT id, client_id, team_id, key_id, private_key FROM apple_ads_connections WHERE id IN",
            Ids(accounts, row => row.AppleAdsConnectionId),
            reader =>
            {
                var key = Secret(Str(reader, "private_key"));
                return new AppleCred(
                    Str(reader, "id") ?? "",
                    Str(reader, "client_id") ?? "",
                    Str(reader, "team_id") ?? "",
                    Str(reader, "key_id") ?? "",
                    key.Value ?? "",
                    key.Error);
            },
            cancellationToken);
        return rows.ToDictionary(row => row.Id);
    }

    private static async Task<Dictionary<string, List<string>>> LoadMetaExtrasAsync(
        MySqlConnection connection,
        string? accountId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id, ad_account_id FROM account_meta_ad_accounts";
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            command.CommandText += " WHERE account_id = @accountId";
            command.Parameters.AddWithValue("accountId", accountId);
        }

        var map = new Dictionary<string, List<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = Str(reader, "account_id");
            var adAccountId = Str(reader, "ad_account_id");
            if (id is null || adAccountId is null)
                continue;
            if (!map.TryGetValue(id, out var list))
            {
                list = [];
                map[id] = list;
            }
            list.Add(adAccountId);
        }

        return map;
    }

    private static async Task<Dictionary<string, List<string>>> LoadAppsFlyerAppsAsync(
        MySqlConnection connection,
        string? accountId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id, app_id FROM account_appsflyer_apps";
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            command.CommandText += " WHERE account_id = @accountId";
            command.Parameters.AddWithValue("accountId", accountId);
        }

        command.CommandText += " ORDER BY created_at ASC, app_id ASC";
        var map = new Dictionary<string, List<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = Str(reader, "account_id");
            var appId = Str(reader, "app_id")?.Trim();
            if (id is null || string.IsNullOrEmpty(appId))
                continue;
            if (!map.TryGetValue(id, out var list))
            {
                list = [];
                map[id] = list;
            }

            if (!list.Contains(appId, StringComparer.Ordinal))
                list.Add(appId);
        }

        return map;
    }

    private static async Task<List<AccountRow>> ReadAccountsAsync(
        MySqlConnection connection,
        string? accountId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, status,
                   google_connection_id, ga4_property_id, google_ads_customer_id, google_ads_login_customer_id,
                   meta_connection_id, meta_ad_account_id,
                   tiktok_connection_id, tiktok_ad_account_id,
                   pinterest_connection_id, pinterest_ad_account_id,
                   microsoft_connection_id, microsoft_customer_id, microsoft_ad_account_id,
                   openai_connection_id, openai_ad_account_id,
                   rtb_house_connection_id, rtb_house_advertiser_hash,
                   apple_ads_connection_id, apple_ads_ad_account_id,
                   appsflyer_connection_id,
                   ecommerce_platform,
                   vtex_account_name, vtex_app_key, vtex_app_token, vtex_environment,
                   shopify_myshopify_domain, shopify_admin_access_token,
                   nuvemshop_store_id, nuvemshop_access_token,
                   uappi_api_base, uappi_api_key, uappi_secret_key,
                   tray_api_address, tray_access_token, tray_access_token_expires_at,
                   uoou_token, uoou_channel_code, uoou_api_base
            FROM accounts
            """;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            command.CommandText += " WHERE id = @accountId";
            command.Parameters.AddWithValue("accountId", accountId);
        }

        var rows = new List<AccountRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AccountRow
            {
                Id = Str(reader, "id") ?? "",
                Name = Str(reader, "name") ?? "",
                Status = Str(reader, "status") ?? "",
                GoogleConnectionId = Str(reader, "google_connection_id"),
                Ga4PropertyId = Str(reader, "ga4_property_id"),
                GoogleAdsCustomerId = Str(reader, "google_ads_customer_id"),
                GoogleAdsLoginCustomerId = Str(reader, "google_ads_login_customer_id"),
                MetaConnectionId = Str(reader, "meta_connection_id"),
                MetaAdAccountId = Str(reader, "meta_ad_account_id"),
                TikTokConnectionId = Str(reader, "tiktok_connection_id"),
                TikTokAdAccountId = Str(reader, "tiktok_ad_account_id"),
                PinterestConnectionId = Str(reader, "pinterest_connection_id"),
                PinterestAdAccountId = Str(reader, "pinterest_ad_account_id"),
                MicrosoftConnectionId = Str(reader, "microsoft_connection_id"),
                MicrosoftCustomerId = Str(reader, "microsoft_customer_id"),
                MicrosoftAdAccountId = Str(reader, "microsoft_ad_account_id"),
                OpenAiConnectionId = Str(reader, "openai_connection_id"),
                OpenAiAdAccountId = Str(reader, "openai_ad_account_id"),
                RtbHouseConnectionId = Str(reader, "rtb_house_connection_id"),
                RtbHouseAdvertiserHash = Str(reader, "rtb_house_advertiser_hash"),
                AppleAdsConnectionId = Str(reader, "apple_ads_connection_id"),
                AppleAdsAdAccountId = Str(reader, "apple_ads_ad_account_id"),
                AppsFlyerConnectionId = Str(reader, "appsflyer_connection_id"),
                EcommercePlatform = Str(reader, "ecommerce_platform"),
                VtexAccountName = Str(reader, "vtex_account_name"),
                VtexAppKey = Str(reader, "vtex_app_key"),
                VtexAppToken = Str(reader, "vtex_app_token"),
                VtexEnvironment = Str(reader, "vtex_environment"),
                ShopifyDomain = Str(reader, "shopify_myshopify_domain"),
                ShopifyToken = Str(reader, "shopify_admin_access_token"),
                NuvemshopStoreId = Str(reader, "nuvemshop_store_id"),
                NuvemshopToken = Str(reader, "nuvemshop_access_token"),
                UappiApiBase = Str(reader, "uappi_api_base"),
                UappiApiKey = Str(reader, "uappi_api_key"),
                UappiSecretKey = Str(reader, "uappi_secret_key"),
                TrayApiAddress = Str(reader, "tray_api_address"),
                TrayAccessToken = Str(reader, "tray_access_token"),
                TrayAccessTokenExpiresAt = Time(reader, "tray_access_token_expires_at"),
                UoouToken = Str(reader, "uoou_token"),
                UoouChannelCode = Str(reader, "uoou_channel_code"),
                UoouApiBase = Str(reader, "uoou_api_base"),
            });
        }

        return rows;
    }

    private static async Task<List<T>> InQueryAsync<T>(
        MySqlConnection connection,
        string sqlPrefix,
        IReadOnlyList<string> ids,
        Func<MySqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        var found = new List<T>();
        for (var offset = 0; offset < ids.Count; offset += 100)
        {
            var chunk = ids.Skip(offset).Take(100).ToArray();
            await using var command = connection.CreateCommand();
            var names = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                names[i] = "@id" + i;
                command.Parameters.AddWithValue(names[i], chunk[i]);
            }

            command.CommandText = sqlPrefix + " (" + string.Join(", ", names) + ")";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                found.Add(map(reader));
        }

        return found;
    }

    private static string? Str(MySqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTime? Time(MySqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        if (reader.IsDBNull(ordinal))
            return null;
        return DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);
    }

    private sealed class AccountRow
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Status { get; init; } = "";
        public string? GoogleConnectionId { get; init; }
        public string? Ga4PropertyId { get; init; }
        public string? GoogleAdsCustomerId { get; init; }
        public string? GoogleAdsLoginCustomerId { get; init; }
        public string? MetaConnectionId { get; init; }
        public string? MetaAdAccountId { get; init; }
        public string? TikTokConnectionId { get; init; }
        public string? TikTokAdAccountId { get; init; }
        public string? PinterestConnectionId { get; init; }
        public string? PinterestAdAccountId { get; init; }
        public string? MicrosoftConnectionId { get; init; }
        public string? MicrosoftCustomerId { get; init; }
        public string? MicrosoftAdAccountId { get; init; }
        public string? OpenAiConnectionId { get; init; }
        public string? OpenAiAdAccountId { get; init; }
        public string? RtbHouseConnectionId { get; init; }
        public string? RtbHouseAdvertiserHash { get; init; }
        public string? AppleAdsConnectionId { get; init; }
        public string? AppleAdsAdAccountId { get; init; }
        public string? AppsFlyerConnectionId { get; init; }
        public string? EcommercePlatform { get; init; }
        public string? VtexAccountName { get; init; }
        public string? VtexAppKey { get; init; }
        public string? VtexAppToken { get; init; }
        public string? VtexEnvironment { get; init; }
        public string? ShopifyDomain { get; init; }
        public string? ShopifyToken { get; init; }
        public string? NuvemshopStoreId { get; init; }
        public string? NuvemshopToken { get; init; }
        public string? UappiApiBase { get; init; }
        public string? UappiApiKey { get; init; }
        public string? UappiSecretKey { get; init; }
        public string? TrayApiAddress { get; init; }
        public string? TrayAccessToken { get; init; }
        public DateTime? TrayAccessTokenExpiresAt { get; init; }
        public string? UoouToken { get; init; }
        public string? UoouChannelCode { get; init; }
        public string? UoouApiBase { get; init; }
    }

    private sealed record GoogleCred(string Id, string ClientId, string ClientSecret, string DeveloperToken, string RefreshToken, string? Error);
    private sealed record SecretCred(string Id, string Secret, string? Error);
    private sealed record MicrosoftCred(string Id, string ClientId, string ClientSecret, string DeveloperToken, string RefreshToken, string? Error);
    private sealed record RtbCred(string Id, string Email, string Password, string? Error);
    private sealed record AppleCred(string Id, string ClientId, string TeamId, string KeyId, string PrivateKey, string? Error);
}
