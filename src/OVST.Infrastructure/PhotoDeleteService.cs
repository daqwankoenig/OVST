using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Domain;

namespace OVST.Infrastructure;

public enum DeleteRecoveryOutcome { RestoredPhoto, Completed, NeedsAttention }

public sealed record DeleteRecoveryResult(string OperationId, DeleteRecoveryOutcome Outcome, string Detail);

public sealed record DeletePhotoResult(InspectionStatus InspectionStatus, AutomatedReviewStatus AutomatedReviewStatus);

/// <summary>
/// Deletes one photo (P14) using a recoverable pattern:
///   journal -> move the stored file aside into OVST's own .ovst-tmp folder (reversible)
///   -> ONE database transaction (remove the photo and its observations/warnings, reopen a Completed
///      Inspection, mark the journal "FileCleanup") -> permanently remove the moved-aside file -> journal Done.
/// If OVST dies before the database step, recovery puts the file back and nothing is lost.
/// If it dies after, recovery finishes removing the leftover file.
/// Closed Inspections refuse (P3/P14). The Automated Review status is derived (P9/P25), so it is
/// always recalculated from the remaining photos and never stored.
/// Product Decision Needed (does not block this code): whether deleted photos should go to the Windows
/// Recycle Bin instead of being permanently removed. Current behavior: permanent, after the UI's confirmation.
/// </summary>
public sealed class PhotoDeleteService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null)
{
    private const string Kind = "DeletePhoto";
    private const string TempFolder = ".ovst-tmp";

    private sealed record DeletePayload(
        string PhotoId, string InspectionId, string SiteFolder, string Date,
        string StoredName, bool HadFile, string NewStatus);

    private string InspectionDir(DeletePayload p) => Path.Combine(dataRoot, "Sites", p.SiteFolder, p.Date);
    private string FinalPath(DeletePayload p) => Path.Combine(InspectionDir(p), "Photos", p.StoredName);
    private string AsidePath(DeletePayload p, string opId) => Path.Combine(InspectionDir(p), TempFolder, opId + ".deleted");

    public DeletePhotoResult DeletePhoto(Guid photoId)
    {
        var payload = BuildPayload(photoId);
        var opId = Guid.NewGuid().ToString();

        using (var c = db.Open())
            Exec(c, null, "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')",
                ("$i", opId), ("$k", Kind), ("$p", JsonSerializer.Serialize(payload)));
        crashHook?.Invoke("AfterJournal");

        if (payload.HadFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AsidePath(payload, opId))!);
            File.Move(FinalPath(payload), AsidePath(payload, opId));
        }
        crashHook?.Invoke("AfterMoveAside");

        CommitDatabase(opId, payload);
        crashHook?.Invoke("AfterDatabase");

        RemoveAside(opId, payload);
        MarkState(opId, "Done");

        var inspectionId = Guid.Parse(payload.InspectionId);
        return new DeletePhotoResult(Enum.Parse<InspectionStatus>(payload.NewStatus),
            new InspectionStore(db).GetAutomatedReviewStatus(inspectionId));
    }

    public IReadOnlyList<DeleteRecoveryResult> Recover()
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

        var results = new List<DeleteRecoveryResult>();
        foreach (var (id, state, json) in pending)
        {
            var p = JsonSerializer.Deserialize<DeletePayload>(json)!;
            var aside = AsidePath(p, id);
            var final = FinalPath(p);

            if (state == "FileCleanup")
            {
                // Database already committed; only the leftover file remains to be removed.
                RemoveAside(id, p);
                MarkState(id, "Done");
                results.Add(new(id, DeleteRecoveryOutcome.Completed, "Photo deletion finished."));
                continue;
            }

            // state == Started: the database was NOT changed, so the photo must still be in the Inspection.
            if (!p.HadFile || (File.Exists(final) && !File.Exists(aside)))
            {
                MarkState(id, "RolledBack");
                results.Add(new(id, DeleteRecoveryOutcome.RestoredPhoto, "Deletion had not started; the photo is unchanged."));
            }
            else if (File.Exists(aside) && !File.Exists(final))
            {
                File.Move(aside, final);
                MarkState(id, "RolledBack");
                results.Add(new(id, DeleteRecoveryOutcome.RestoredPhoto, "Deletion was interrupted; the photo was put back."));
            }
            else
            {
                MarkState(id, "NeedsAttention"); // e.g. both copies exist, or neither: never guess with evidence
                results.Add(new(id, DeleteRecoveryOutcome.NeedsAttention, "Could not tell which copy of the photo is correct."));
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

    private DeletePayload BuildPayload(Guid photoId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.inspection_id, p.stored_name, i.status, s.folder_name, i.inspection_date
            FROM photos p JOIN inspections i ON i.id = p.inspection_id JOIN sites s ON s.id = i.site_id
            WHERE p.id=$p
            """;
        cmd.Parameters.AddWithValue("$p", photoId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Photo not found.");
        var storedName = r.IsDBNull(1) ? null : r.GetString(1);
        var newStatus = InspectionLifecycle.ApplyMeaningfulEdit(Enum.Parse<InspectionStatus>(r.GetString(2))); // Closed refuses
        var payload = new DeletePayload(photoId.ToString(), r.GetString(0), r.GetString(3), r.GetString(4),
            storedName ?? "", false, newStatus.ToString());
        var hadFile = storedName is not null && File.Exists(FinalPath(payload));
        return payload with { HadFile = hadFile };
    }

    private void CommitDatabase(string opId, DeletePayload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "DELETE FROM photos WHERE id=$p", ("$p", p.PhotoId)); // observations/warnings cascade
        Exec(c, tx, "UPDATE inspections SET status=$s WHERE id=$i", ("$s", p.NewStatus), ("$i", p.InspectionId));
        Exec(c, tx, "UPDATE operation_journal SET state='FileCleanup' WHERE id=$i", ("$i", opId));
        tx.Commit();
    }

    private void RemoveAside(string opId, DeletePayload p)
    {
        var aside = AsidePath(p, opId);
        if (File.Exists(aside)) File.Delete(aside); // OVST's own moved-aside copy of the photo the inspector chose to delete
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
