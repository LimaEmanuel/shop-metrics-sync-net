using Mkt.Sync.Core.Ecommerce;
using Xunit;

namespace Mkt.Sync.Tests;

/// <summary>
/// A paralelização de páginas só é segura se o conjunto de páginas buscado for o
/// mesmo que o laço sequencial percorria. Aqui o laço antigo é simulado e
/// comparado com o cálculo direto que o caminho paralelo usa.
/// </summary>
public class PaginationRulesTests
{
    private static int SequentialPages(int total)
    {
        var page = 0;
        while (true)
        {
            page++;
            var consumed = page * TrayRules.PageSize;
            var rows = Math.Clamp(total - (page - 1) * TrayRules.PageSize, 0, TrayRules.PageSize);
            if (!TrayRules.HasAnotherPage(page, rows, total))
                return page;
            if (page >= TrayRules.MaxPages || consumed >= total)
                return page;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(49)]
    [InlineData(50)]
    [InlineData(51)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(1_303)]
    [InlineData(10_000)]
    public void TrayPageCountMatchesTheSequentialWalk(int total)
        => Assert.Equal(SequentialPages(total), TrayRules.PageCount(total));

    [Fact]
    public void TrayPageCountNeverPassesTheCap()
        => Assert.Equal(TrayRules.MaxPages, TrayRules.PageCount(TrayRules.MaxPages * TrayRules.PageSize * 3));

    [Fact]
    public void TrayPageCountWithoutTotalStaysAtOne()
        => Assert.Equal(1, TrayRules.PageCount(null));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(100, 1)]
    [InlineData(101, 2)]
    [InlineData(250, 3)]
    public void UappiOffsetsCoverTheWholeListing(int total, int expectedPages)
    {
        var wanted = total <= UappiRules.OrdersPageSize
            ? 1
            : Math.Min(
                (total + UappiRules.OrdersPageSize - 1) / UappiRules.OrdersPageSize,
                UappiRules.MaxPages);
        Assert.Equal(expectedPages, wanted);
        Assert.True(wanted * UappiRules.OrdersPageSize >= total);
    }

    [Fact]
    public void ConcurrencyStaysInsideTheDocumentedCeilings()
    {
        // Tray: 150/min no balde, 180/min documentado.
        Assert.True(TrayRules.RequestsPerMinute <= 180);
        Assert.True(TrayRules.DailyRequestBudget <= 10_000);
        // Nuvemshop: a rajada em voo não pode passar da capacidade do balde.
        Assert.True(NuvemshopRules.PageConcurrency <= NuvemshopRules.BucketCapacity);
        // Uoou: 3 req/s, então no máximo 3 páginas em voo.
        Assert.True(UoouRules.PageConcurrency <= 3);
        // Uappi: lista a 120/min e detalhe a 60/min.
        Assert.True(UappiRules.ListRequestsPerMinute <= 120);
        Assert.True(UappiRules.DetailRequestsPerMinute <= 60);
    }
}
