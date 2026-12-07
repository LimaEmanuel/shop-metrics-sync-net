using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Merchant;
using Mkt.Sync.Persistence.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Merchant;

public readonly record struct MerchantPersisted(int Totals, int Products);

public sealed class MerchantDayStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SyncDatabase _database;

    public MerchantDayStore(SyncDatabase database)
    {
        _database = database;
    }

    public async Task<MerchantPersisted> ReplaceDayAsync(
        string accountId,
        MerchantDayData day,
        CancellationToken cancellationToken)
    {
        var totals = day.Totals.ToArray();
        var products = day.Products.ToArray();
        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM merchant_performance_daily WHERE account_id = @p0 AND date = @p1",
                [accountId, day.Date],
                cancellationToken);
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM merchant_product_performance_daily WHERE account_id = @p0 AND date = @p1",
                [accountId, day.Date],
                cancellationToken);
            await InsertTotalsAsync(connection, transaction, accountId, totals, cancellationToken);
            await InsertProductsAsync(connection, transaction, accountId, products, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
        return new MerchantPersisted(totals.Length, products.Length);
    }

    public async Task ReplaceSnapshotAsync(
        string accountId,
        string merchantId,
        MerchantSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await UpsertHealthAsync(connection, transaction, accountId, merchantId, snapshot, cancellationToken);
            await ReplaceIssuesAsync(connection, transaction, accountId, snapshot, cancellationToken);
            await ReplacePricesAsync(connection, transaction, accountId, snapshot.Prices, cancellationToken);
            await ReplaceBestSellersAsync(connection, transaction, accountId, snapshot.BestSellers, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    private static async Task InsertTotalsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<MerchantMetricRow> rows,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < rows.Count; offset += MerchantRules.InsertChunk)
        {
            var count = Math.Min(MerchantRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * 9);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(row.Date);
                args.Add(Sql.Cut(row.MarketingMethod, 20));
                args.Add(row.Impressions);
                args.Add(row.Clicks);
                args.Add(row.Ctr);
                args.Add(Sql.Money(row.Conversions));
                args.Add(Sql.Money(row.ConversionValue));
                args.Add(Sql.Cut(row.Currency, 3));
                groups[index] = "(" + Sql.InClause(start, 10) + ", UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO merchant_performance_daily
                  (id, account_id, date, marketing_method, impressions, clicks, ctr,
                   conversions, conversion_value, currency, created_at, updated_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task InsertProductsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<MerchantProductRow> rows,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < rows.Count; offset += MerchantRules.InsertChunk)
        {
            var count = Math.Min(MerchantRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * 12);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(row.Date);
                args.Add(Sql.Cut(row.MarketingMethod, 20));
                args.Add(Sql.Cut(row.OfferId, 191));
                args.Add(Sql.Cut(row.Title, 512) ?? "");
                args.Add(row.Impressions);
                args.Add(row.Clicks);
                args.Add(row.Ctr);
                args.Add(Sql.Money(row.Conversions));
                args.Add(Sql.Money(row.ConversionValue));
                args.Add(Sql.Cut(row.Currency, 3));
                groups[index] = "(" + Sql.InClause(start, 12) + ", UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO merchant_product_performance_daily
                  (id, account_id, date, marketing_method, offer_id, title, impressions, clicks, ctr,
                   conversions, conversion_value, currency, created_at, updated_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task UpsertHealthAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string merchantId,
        MerchantSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var health = snapshot.FeedHealth;
        await Sql.ExecAsync(
            connection,
            transaction,
            """
            INSERT INTO merchant_feed_health_snapshots
              (id, account_id, merchant_id, captured_at, captured_date, total, approved, disapproved,
               pending, with_warnings, primary_reporting_context, by_destination)
            VALUES
              (@p0, @p1, @p2, UTC_TIMESTAMP(3), @p3, @p4, @p5, @p6, @p7, @p8, @p9, CAST(@p10 AS JSON)) AS new
            ON DUPLICATE KEY UPDATE
              merchant_id = new.merchant_id,
              captured_at = UTC_TIMESTAMP(3),
              total = new.total,
              approved = new.approved,
              disapproved = new.disapproved,
              pending = new.pending,
              with_warnings = new.with_warnings,
              primary_reporting_context = new.primary_reporting_context,
              by_destination = new.by_destination
            """,
            [
                Guid.NewGuid().ToString("N"),
                accountId,
                Sql.Cut(merchantId, 64),
                snapshot.CapturedDate,
                health.Total,
                health.Approved,
                health.Disapproved,
                health.Pending,
                health.WithWarnings,
                Sql.Cut(health.PrimaryReportingContext, 64) ?? "",
                JsonSerializer.Serialize(health.ByDestination, Json),
            ],
            cancellationToken);
    }

    private static async Task ReplaceIssuesAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        MerchantSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await Sql.ExecAsync(
            connection,
            transaction,
            "DELETE FROM merchant_issue_snapshots WHERE account_id = @p0 AND captured_date = @p1",
            [accountId, snapshot.CapturedDate],
            cancellationToken);

        var unique = new Dictionary<string, MerchantIssue>(StringComparer.Ordinal);
        foreach (var issue in snapshot.FeedHealth.Issues)
        {
            var description = Sql.Cut(issue.Description, 255) ?? "";
            if (description.Length == 0)
                continue;
            if (!unique.TryGetValue(description, out var existing) || issue.AffectedCount > existing.AffectedCount)
                unique[description] = issue with { Description = description, SampleProducts = issue.SampleProducts.Take(MerchantRules.MaxSamples).ToArray() };
        }

        var rows = unique.Values.ToArray();
        for (var offset = 0; offset < rows.Length; offset += MerchantRules.InsertChunk)
        {
            var count = Math.Min(MerchantRules.InsertChunk, rows.Length - offset);
            var args = new List<object?>(count * 6);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var issue = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(snapshot.CapturedDate);
                args.Add(issue.Description);
                args.Add(Sql.Cut(issue.Severity, 32));
                args.Add(issue.AffectedCount);
                args.Add(JsonSerializer.Serialize(issue.SampleProducts, Json));
                groups[index] = "(" + Sql.InClause(start, 6) + ", CAST(" + At(start + 6) + " AS JSON), UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO merchant_issue_snapshots
                  (id, account_id, captured_date, description, severity, affected_count, sample_products, created_at, updated_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task ReplacePricesAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<MerchantPriceRow> prices,
        CancellationToken cancellationToken)
    {
        await Sql.ExecAsync(
            connection,
            transaction,
            "DELETE FROM merchant_price_snapshots WHERE account_id = @p0",
            [accountId],
            cancellationToken);
        for (var offset = 0; offset < prices.Count; offset += MerchantRules.InsertChunk)
        {
            var count = Math.Min(MerchantRules.InsertChunk, prices.Count - offset);
            var args = new List<object?>(count * 11);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = prices[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(Sql.Cut(row.OfferId, 191));
                args.Add(Sql.Cut(row.Title, 512) ?? "");
                args.Add(Sql.Cut(row.Brand, 191) ?? "");
                args.Add(Sql.Cut(row.CategoryL1, 191) ?? "");
                args.Add(Sql.Money(row.Price));
                args.Add(Sql.Cut(row.CurrencyCode, 3) ?? "BRL");
                args.Add(Sql.Money(row.BenchmarkPrice));
                args.Add(Sql.Cut(row.BenchmarkCurrencyCode, 3) ?? "BRL");
                args.Add(Sql.Cut(row.CountryCode, 2) ?? "BR");
                groups[index] = "(" + Sql.InClause(start, 11) + ", UTC_TIMESTAMP(3), UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO merchant_price_snapshots
                  (id, account_id, offer_id, title, brand, category_l1, price, currency_code,
                   benchmark_price, benchmark_currency_code, country_code, captured_at, created_at, updated_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task ReplaceBestSellersAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<MerchantBestSellerRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return;

        var dates = rows.Select(row => row.ReportDate).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var date in dates)
        {
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM merchant_best_sellers WHERE account_id = @p0 AND report_date = @p1",
                [accountId, date],
                cancellationToken);
        }

        for (var offset = 0; offset < rows.Count; offset += MerchantRules.InsertChunk)
        {
            var count = Math.Min(MerchantRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * 16);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(row.ReportDate);
                args.Add(Sql.Cut(row.CountryCode, 2) ?? "BR");
                args.Add(Sql.Cut(row.CategoryId, 32) ?? "");
                args.Add(row.Rank);
                args.Add(row.PreviousRank);
                args.Add(Sql.Cut(row.RelativeDemand, 32) ?? "");
                args.Add(Sql.Cut(row.PreviousRelativeDemand, 32) ?? "");
                args.Add(Sql.Cut(row.RelativeDemandChange, 32) ?? "");
                args.Add(Sql.Cut(row.Title, 512) ?? "");
                args.Add(Sql.Cut(row.Brand, 191) ?? "");
                args.Add(Sql.Cut(row.CategoryL1, 191) ?? "");
                args.Add(Sql.Cut(row.CategoryL2, 191) ?? "");
                args.Add(Sql.Cut(row.InventoryStatus, 32) ?? "");
                args.Add(Sql.Cut(row.BrandInventoryStatus, 32) ?? "");
                groups[index] = "(" + Sql.InClause(start, 16) + ", UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO merchant_best_sellers
                  (id, account_id, report_date, country_code, category_id, `rank`, previous_rank,
                   relative_demand, previous_relative_demand, relative_demand_change, title, brand,
                   category_l1, category_l2, inventory_status, brand_inventory_status, created_at, updated_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static string At(int index)
        => "@p" + index.ToString(CultureInfo.InvariantCulture);
}
