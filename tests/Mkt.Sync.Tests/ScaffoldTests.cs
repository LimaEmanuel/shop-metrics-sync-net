namespace Mkt.Sync.Tests;

public class ScaffoldTests
{
    [Fact]
    public void Layers_are_referenced()
    {
        Assert.Equal("mkt-sync", Mkt.Sync.Core.SyncEngine.Name);
        Assert.NotNull(typeof(Mkt.Sync.Persistence.PersistenceLayer).Assembly);
        Assert.NotNull(typeof(Mkt.Sync.Adapters.AdaptersLayer).Assembly);
    }
}
