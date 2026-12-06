using Mkt.Sync.Persistence;

namespace Mkt.Sync.Tests;

public class DashboardEnvironmentTests
{
    [Fact]
    public void Database_url_comes_only_from_sync_env()
    {
        var root = Path.Combine(Path.GetTempPath(), "mkt-sync-env-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "mkt-sync"));
            File.WriteAllText(Path.Combine(root, "package.json"), "{}");
            File.WriteAllText(
                Path.Combine(root, ".env"),
                "DATABASE_URL=mysql://user:secret@db.example:3306/prod\nENCRYPTION_KEY=abc\n");
            File.WriteAllText(
                Path.Combine(root, ".env.local"),
                "DATABASE_URL=mysql://user:secret@db.example:3306/prod-local\n");
            File.WriteAllText(
                Path.Combine(root, "mkt-sync", ".env"),
                "DATABASE_URL=mysql://mkt:mkt@127.0.0.1:3307/mkt_sync\n");

            var values = DashboardEnvironment.LoadFrom(
                root,
                key => key == "DATABASE_URL" ? "mysql://user:secret@db.example:3306/from-process" : null);

            Assert.Equal("mysql://mkt:mkt@127.0.0.1:3307/mkt_sync", values["DATABASE_URL"]);
            Assert.Equal("abc", values["ENCRYPTION_KEY"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Omits_database_url_when_sync_env_does_not_define_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "mkt-sync-env-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "package.json"), "{}");
            File.WriteAllText(
                Path.Combine(root, ".env"),
                "DATABASE_URL=mysql://user:secret@db.example:3306/prod\nENCRYPTION_KEY=abc\n");

            var values = DashboardEnvironment.LoadFrom(
                root,
                key => key == "DATABASE_URL" ? "mysql://user:secret@db.example:3306/from-process" : null);

            Assert.False(values.ContainsKey("DATABASE_URL"));
            Assert.Equal("abc", values["ENCRYPTION_KEY"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
