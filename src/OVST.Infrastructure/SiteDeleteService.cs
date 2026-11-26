using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Domain;

namespace OVST.Infrastructure;

public enum SiteDeleteRecoveryOutcome { Restored, Completed, NeedsAttention }

public sealed record SiteDeleteRecoveryResult(string OperationId, SiteDeleteRecoveryOutcome Outcome, string Detail);

/// <summary>
/// Deletes a whole Site and everything under it (P3): administrative, and it DOES remove Closed Inspections.
/// The UI must show a strong warning first (naming the Inspection count and that Closed ones are included);
/// this service does not ask. Same recoverable pattern as Inspection delete: journal -> move the Site folder
/// into OVST's ".ovst-trash" -> ONE database transaction (Site, Inspections, photos, observations and warnings
/// cascade) -> permanently remove the moved-aside folder -> journal Done. Refuses while any operation is
/// unfinished (TR-1). Deletion is permanent. Deleting frees the Site Name for reuse (P22).
/// </summary>
public sealed class SiteDeleteService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null)
{
    private const string Kind = "DeleteSite";
    private const string TrashFolder = ".ovst-trash";

    private sealed record Payload(string SiteId, string SiteFolder, bool HadFolder);

    private string SiteDir(Payload p) => Path.Combine(dataRoot, "Sites", p.SiteFolder);
    private string AsideDir(string opId) => Path.Combine(dataRoot, TrashFolder, opId);

    public void DeleteSite(Guid siteId)
    {
        JournalGuard.ThrowIfOperationsPending(db); // TR-1: never delete while another operation is unfinished
        var payload = BuildPayload(siteId);
        var opId = Guid.NewGuid().ToString();

        using (var c = db.Open())
            Exec(c, null, "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')",
                ("$i", opId), ("$k", Kind), ("$p", JsonSerializer.Serialize(payload)));
        crashHook?.Invoke("AfterJournal");

        if (payload.HadFolder)
        {
            Directory.CreateDirectory(Path.Combine(dataRoot, TrashFolder));
            try
            {
                Directory.Move(SiteDir(payload), AsideDir(opId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Typically a file is open in another program. Nothing has changed yet, so cancel cleanly.
                MarkState(opId, "RolledBack");
                throw new IOException("The Site folder could not be removed because a file in it is in use. Close any program using it and try again.", ex);
            }
        }
        crashHook?.Invoke("AfterMoveAside");

        CommitDatabase(opId, payload);
        crashHook?.Invoke("AfterDatabase");

        RemoveAside(opId);
        MarkState(opId, "Done");
    }

    public IReadOnlyList<SiteDeleteRecoveryResult> Recover()
    {
        var pending = new List<(string Id, string State, string Payload)>();
        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, state, payload FROM operation_journal WHERE kind=$k AND state IN ('Started','FileCleanup')";
            cmd.Parameters.AddWithValue("$k", Kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) pending.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var results = new List<SiteDeleteRecoveryResult>();
        foreach (var (id, state, json) in pending)
        {
            var p = JsonSerializer.Deserialize<Payload>(json)!;
            var aside = AsideDir(id);
            var original = SiteDir(p);

            if (state == "FileCleanup")
            {
                RemoveAside(id);
                MarkState(id, "Done");
                results.Add(new(id, SiteDeleteRecoveryOutcome.Completed, "Site deletion finished."));
                continue;
            }

            // Started: the database was NOT changed, so the Site must still exist.
            var asideExists = Directory.Exists(aside);
            var originalExists = Directory.Exists(original);
            if (!p.HadFolder || (originalExists && !asideExists))
            {
                MarkState(id, "RolledBack");
                results.Add(new(id, SiteDeleteRecoveryOutcome.Restored, "Deletion had not started; the Site is unchanged."));
            }
            else if (asideExists && !originalExists)
            {
                Directory.Move(aside, original);
                MarkState(id, "RolledBack");
                results.Add(new(id, SiteDeleteRecoveryOutcome.Restored, "Deletion was interrupted; the Site was put back."));
            }
            else
            {
                MarkState(id, "NeedsAttention"); // both or neither exist: never guess with evidence
                results.Add(new(id, SiteDeleteRecoveryOutcome.NeedsAttention, "Could not tell which copy of the Site folder is correct."));
            }
        }
        return results;
    }

    public int PendingOperationCount()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE kind=$k AND state IN ('Started','FileCleanup')";
        cmd.Parameters.AddWithValue("$k", Kind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private Payload BuildPayload(Guid siteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT folder_name FROM sites WHERE id=$s";
        cmd.Parameters.AddWithValue("$s", siteId.ToString());
        var folder = cmd.ExecuteScalar() as string ?? throw new InvalidOperationException("Site not found.");
        var payload = new Payload(siteId.ToString(), folder, false);
        return payload with { HadFolder = Directory.Exists(SiteDir(payload)) };
    }

    private void CommitDatabase(string opId, Payload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "DELETE FROM sites WHERE id=$i", ("$i", p.SiteId)); // inspections, photos etc. cascade
        Exec(c, tx, "UPDATE operation_journal SET state='FileCleanup' WHERE id=$i", ("$i", opId));
        tx.Commit();
    }

    private void RemoveAside(string opId)
    {
        var aside = AsideDir(opId);
        if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true); // OVST's own moved-aside copy
    }

    private void MarkState(string opId, string state)
    {
        using var c = db.Open();
        Exec(c, null, "UPDATE operation_journal SET state=$s WHERE id=$i", ("$s", state), ("$i", opId));
    }

    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
