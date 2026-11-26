using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Domain;

namespace OVST.Infrastructure;

public enum InspectionDeleteRecoveryOutcome { Restored, Completed, NeedsAttention }

public sealed record InspectionDeleteRecoveryResult(string OperationId, InspectionDeleteRecoveryOutcome Outcome, string Detail);

/// <summary>
/// Deletes one whole Inspection (P11): In Progress and Completed may be deleted; Closed is refused.
/// The UI must show a strong confirmation first; this service does not ask.
/// Recoverable pattern (same as photo delete):
///   journal -> rename the Inspection's date folder into OVST's own ".ovst-trash" folder (instant, reversible)
///   -> ONE database transaction (remove the Inspection; photos, observations and warnings cascade;
///      mark the journal "FileCleanup") -> permanently remove the moved-aside folder -> journal Done.
/// A crash before the database step is rolled back (folder restored); a crash after it is finished.
/// Deletion is permanent (consistent with P29). The Site and its other Inspections are never touched.
/// TR-1: refuses to run while ANY journaled operation is unfinished (conservative); startup recovery
/// finishes or rolls those back first, after which the delete can proceed.
/// </summary>
public sealed class InspectionDeleteService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null)
{
    private const string Kind = "DeleteInspection";
    private const string TrashFolder = ".ovst-trash";

    private sealed record Payload(string InspectionId, string SiteFolder, string Date, bool HadFolder);

    private string InspectionDir(Payload p) => Path.Combine(dataRoot, "Sites", p.SiteFolder, p.Date);
    private string AsideDir(string opId) => Path.Combine(dataRoot, TrashFolder, opId);

    public void DeleteInspection(Guid inspectionId)
    {
        JournalGuard.ThrowIfOperationsPending(db); // TR-1: never delete while another operation is unfinished
        var payload = BuildPayload(inspectionId); // refuses Closed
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
                Directory.Move(InspectionDir(payload), AsideDir(opId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Typically a file is open in another program. Nothing has changed yet, so cancel cleanly.
                MarkState(opId, "RolledBack");
                throw new IOException("The Inspection folder could not be removed because a file in it is in use. Close any program using it and try again.", ex);
            }
        }
        crashHook?.Invoke("AfterMoveAside");

        CommitDatabase(opId, payload);
        crashHook?.Invoke("AfterDatabase");

        RemoveAside(opId);
        MarkState(opId, "Done");
    }

    public IReadOnlyList<InspectionDeleteRecoveryResult> Recover()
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

        var results = new List<InspectionDeleteRecoveryResult>();
        foreach (var (id, state, json) in pending)
        {
            var p = JsonSerializer.Deserialize<Payload>(json)!;
            var aside = AsideDir(id);
            var original = InspectionDir(p);

            if (state == "FileCleanup")
            {
                RemoveAside(id);
                MarkState(id, "Done");
                results.Add(new(id, InspectionDeleteRecoveryOutcome.Completed, "Inspection deletion finished."));
                continue;
            }

            // Started: the database was NOT changed, so the Inspection must still exist.
            var asideExists = Directory.Exists(aside);
            var originalExists = Directory.Exists(original);
            if (!p.HadFolder || (originalExists && !asideExists))
            {
                MarkState(id, "RolledBack");
                results.Add(new(id, InspectionDeleteRecoveryOutcome.Restored, "Deletion had not started; the Inspection is unchanged."));
            }
            else if (asideExists && !originalExists)
            {
                Directory.Move(aside, original);
                MarkState(id, "RolledBack");
                results.Add(new(id, InspectionDeleteRecoveryOutcome.Restored, "Deletion was interrupted; the Inspection was put back."));
            }
            else
            {
                MarkState(id, "NeedsAttention"); // both or neither exist: never guess with evidence
                results.Add(new(id, InspectionDeleteRecoveryOutcome.NeedsAttention, "Could not tell which copy of the Inspection folder is correct."));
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

    private Payload BuildPayload(Guid inspectionId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT i.status, s.folder_name, i.inspection_date
            FROM inspections i JOIN sites s ON s.id = i.site_id WHERE i.id=$i
            """;
        cmd.Parameters.AddWithValue("$i", inspectionId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Inspection not found.");
        if (Enum.Parse<InspectionStatus>(r.GetString(0)) == InspectionStatus.Closed)
            throw new ClosedInspectionException(); // P11
        var payload = new Payload(inspectionId.ToString(), r.GetString(1), r.GetString(2), false);
        return payload with { HadFolder = Directory.Exists(InspectionDir(payload)) };
    }

    private void CommitDatabase(string opId, Payload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "DELETE FROM inspections WHERE id=$i", ("$i", p.InspectionId)); // photos etc. cascade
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
