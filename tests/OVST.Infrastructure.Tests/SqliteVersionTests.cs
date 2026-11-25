using Xunit;

namespace OVST.Infrastructure.Tests;

public class SqliteVersionTests
{
    [Fact]
    public void BundledSqlite_IsPatched_ForCve20256965()
    {
        using var t = new TempDb();
        using var c = t.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT sqlite_version()";
        var version = Version.Parse((string)cmd.ExecuteScalar()!);
        Assert.True(version >= new Version(3, 50, 2), $"SQLite {version} is too old");
    }
}