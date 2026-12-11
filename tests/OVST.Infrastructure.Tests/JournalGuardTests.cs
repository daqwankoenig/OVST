using Xunit;
using Microsoft.Data.Sqlite;

namespace OVST.Infrastructure.Tests;

public sealed class JournalGuardTests
{
    [Fact]
    public void ImmediateClaim_UsesIndependentConnectionsAndRejectsSecondClaim()
    {
        using var temp = new TempDb();

        var first = Claim(temp.Db, "Spike", "{}");

        Assert.NotEmpty(first);
        Assert.Equal(1, JournalGuard.PendingCount(temp.Db));
        Assert.Throws<OperationsPendingException>(() => Claim(temp.Db, "Spike", "{}"));
    }

    [Fact]
    public void ImmediateClaim_HeldUncommittedTransactionBlocksSecondConnection()
    {
        using var temp = new TempDb();

        using var held = temp.Db.Open();
        using var tx = held.BeginTransaction(deferred: false);
        using (var insert = held.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')";
            insert.Parameters.AddWithValue("$i", Guid.NewGuid().ToString());
            insert.Parameters.AddWithValue("$k", "Spike");
            insert.Parameters.AddWithValue("$p", "{}");
            insert.ExecuteNonQuery();
        }

        Assert.Throws<OperationsPendingException>(() => Claim(temp.Db, "Spike", "{}"));

        tx.Commit();

        Assert.Equal(1, JournalGuard.PendingCount(temp.Db));
        Assert.Throws<OperationsPendingException>(() => Claim(temp.Db, "Spike", "{}"));
    }

    private static string Claim(OvstDatabase db, string kind, string payload)
    {
        using var c = db.Open();
        using var busy = c.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout = 1000;";
        busy.ExecuteNonQuery();
        try
        {
            using var tx = c.BeginTransaction(deferred: false);
            using var count = c.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE state IN ('Started','FileCleanup')";
            if (Convert.ToInt32(count.ExecuteScalar()) > 0) throw new OperationsPendingException();
            var id = Guid.NewGuid().ToString();
            using var insert = c.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')";
            insert.Parameters.AddWithValue("$i", id);
            insert.Parameters.AddWithValue("$k", kind);
            insert.Parameters.AddWithValue("$p", payload);
            insert.ExecuteNonQuery();
            tx.Commit();
            return id;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new OperationsPendingException();
        }
    }
}
