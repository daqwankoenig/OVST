using Microsoft.Data.Sqlite;

namespace OVST.Infrastructure;

public sealed class OvstDatabase
{
    private readonly string _connectionString;
        static OvstDatabase() => SQLitePCL.Batteries_V2.Init();

    public OvstDatabase(string path)
    {
        // Pooling off so the file is released when a connection closes (important on Windows).
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public int SchemaVersion()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Applies pending migrations, each in its own transaction. Safe to call repeatedly.</summary>
    public void Migrate()
    {
        using var c = Open();
        var version = SchemaVersion();
        if (version > Migrations.All.Length)
            throw new InvalidOperationException("Database was created by a newer OVST version.");
        for (var i = version; i < Migrations.All.Length; i++)
        {
            using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = Migrations.All[i];
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"PRAGMA user_version = {i + 1};";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }
}
