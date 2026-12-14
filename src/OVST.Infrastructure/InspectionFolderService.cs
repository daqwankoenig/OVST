using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Application;
using OVST.Domain;

namespace OVST.Infrastructure;

/// <summary>
/// Inspection folders live at {root}/Sites/{site folder}/{yyyy-MM-dd}. (P27: folder format is YYYY-MM-DD.)
/// Changing an Inspection Date (P2) renames that folder and updates the row. It uses the same recoverable
/// pattern as <see cref="SiteFolderService"/>: journal first, move the folder, then update the row and complete
/// the journal in one transaction. Recover() finishes interrupted changes.
/// </summary>
public sealed class InspectionFolderService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null)
    : IInspectionRepository
{
    private const string Kind = "ChangeInspectionDate";
    private const string DateFormat = "yyyy-MM-dd";

    private sealed record DatePayload(string InspectionId, string SiteFolder, string FromDate, string ToDate, string? NewStatus = null);
    private sealed record InspectionInfo(InspectionStatus Status, DateOnly Date, string SiteId, string SiteFolder);

    private string DirPath(string siteFolder, string date) => Path.Combine(dataRoot, "Sites", siteFolder, date);

    public Guid CreateInspection(Guid siteId, DateOnly date)
    {
        var siteFolder = ReadSiteFolder(siteId);
        if (DateInUse(siteId.ToString(), date, null)) throw new DuplicateInspectionException(); // P1
        var inspectionPath = DirPath(siteFolder, date.ToString(DateFormat));
        if (Directory.Exists(inspectionPath))
            throw new InvalidOperationException("A folder for that Inspection date already exists.");
        Directory.CreateDirectory(inspectionPath);
        var id = Guid.NewGuid();
        try
        {
            using var c = db.Open();
            Exec(c, null, "INSERT INTO inspections(id,site_id,inspection_date) VALUES($i,$s,$d)",
                ("$i", id.ToString()), ("$s", siteId.ToString()), ("$d", date.ToString(DateFormat)));
            return id;
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            DeleteEmptyInspectionFolder(inspectionPath);
            throw new DuplicateInspectionException();
        }
        catch
        {
            DeleteEmptyInspectionFolder(inspectionPath);
            throw;
        }
    }

    public IReadOnlyList<InspectionDetails> ListInspectionsForSite(Guid siteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, site_id, inspection_date, status
            FROM inspections
            WHERE site_id=$s
            ORDER BY inspection_date DESC
            """;
        cmd.Parameters.AddWithValue("$s", siteId.ToString());
        using var r = cmd.ExecuteReader();
        var inspections = new List<InspectionDetails>();
        while (r.Read()) inspections.Add(ReadInspectionDetails(r));
        return inspections;
    }

    public InspectionDetails GetInspection(Guid inspectionId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, site_id, inspection_date, status
            FROM inspections
            WHERE id=$i
            """;
        cmd.Parameters.AddWithValue("$i", inspectionId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Inspection not found.");
        return ReadInspectionDetails(r);
    }

    public InspectionDetails? FindInspection(Guid siteId, DateOnly date)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, site_id, inspection_date, status
            FROM inspections
            WHERE site_id=$s AND inspection_date=$d
            """;
        cmd.Parameters.AddWithValue("$s", siteId.ToString());
        cmd.Parameters.AddWithValue("$d", date.ToString(DateFormat));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadInspectionDetails(r) : null;
    }

    private static InspectionDetails ReadInspectionDetails(SqliteDataReader r) =>
        new(
            Guid.Parse(r.GetString(0)),
            Guid.Parse(r.GetString(1)),
            DateOnly.ParseExact(r.GetString(2), "yyyy-MM-dd"),
            Enum.Parse<InspectionStatus>(r.GetString(3)));

    private static void DeleteEmptyInspectionFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch
        {
            // Preserve the original persistence failure; never delete a non-empty folder.
        }
    }

    public DateOnly GetDate(Guid inspectionId) => ReadInspection(inspectionId).Date;

    public void ChangeInspectionDate(Guid inspectionId, DateOnly newDate)
    {
        var info = ReadInspection(inspectionId);

        // Closed Inspections cannot be edited (P3, P26). A date change is a meaningful edit (P26): Completed
        // returns to In Progress.
        var newStatus = InspectionLifecycle.ApplyMeaningfulEdit(info.Status);

        if (info.Date == newDate) return; // nothing changes, so nothing is edited
        if (DateInUse(info.SiteId, newDate, inspectionId)) throw new DuplicateInspectionException(); // P1/P2

        JournalGuard.ThrowIfOperationsPending(db);

        var payload = new DatePayload(inspectionId.ToString(), info.SiteFolder,
            info.Date.ToString(DateFormat), newDate.ToString(DateFormat), newStatus.ToString());
        if (!Directory.Exists(DirPath(payload.SiteFolder, payload.FromDate)))
            throw new InvalidOperationException("The Inspection's folder is missing.");
        if (Directory.Exists(DirPath(payload.SiteFolder, payload.ToDate)))
            throw new InvalidOperationException("A folder for the new date already exists.");

        var opId = Guid.NewGuid().ToString();
        using (var c = db.Open())
            Exec(c, null, "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')",
                ("$i", opId), ("$k", Kind), ("$p", JsonSerializer.Serialize(payload)));
        crashHook?.Invoke("AfterJournal");

        Directory.Move(DirPath(payload.SiteFolder, payload.FromDate), DirPath(payload.SiteFolder, payload.ToDate));
        crashHook?.Invoke("AfterMove");

        Finalize(opId, payload);
    }

    public IReadOnlyList<RecoveryResult> Recover()
    {
        var pending = new List<(string Id, string Payload)>();
        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, payload FROM operation_journal WHERE kind=$k AND state='Started'";
            cmd.Parameters.AddWithValue("$k", Kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) pending.Add((r.GetString(0), r.GetString(1)));
        }

        var results = new List<RecoveryResult>();
        foreach (var (id, json) in pending)
        {
            var p = JsonSerializer.Deserialize<DatePayload>(json)!;
            var from = DirPath(p.SiteFolder, p.FromDate);
            var to = DirPath(p.SiteFolder, p.ToDate);
            var fromExists = Directory.Exists(from);
            var toExists = Directory.Exists(to);

            if (fromExists && !toExists)
            {
                Directory.Move(from, to);
                Finalize(id, p);
                results.Add(new(id, RecoveryOutcome.RolledForward, "Folder move completed."));
            }
            else if (!fromExists && toExists)
            {
                Finalize(id, p);
                results.Add(new(id, RecoveryOutcome.Finalized, "Folder was already moved; database updated."));
            }
            else
            {
                using var c = db.Open();
                Exec(c, null, "UPDATE operation_journal SET state='NeedsAttention' WHERE id=$i", ("$i", id));
                results.Add(new(id, RecoveryOutcome.NeedsAttention,
                    fromExists ? "Both folders exist." : "Neither folder exists."));
            }
        }
        return results;
    }

    public int PendingOperationCount()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE kind=$k AND state='Started'";
        cmd.Parameters.AddWithValue("$k", Kind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void Finalize(string opId, DatePayload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "UPDATE inspections SET inspection_date=$d WHERE id=$i", ("$d", p.ToDate), ("$i", p.InspectionId));
        if (p.NewStatus is not null)
            Exec(c, tx, "UPDATE inspections SET status=$s WHERE id=$i", ("$s", p.NewStatus), ("$i", p.InspectionId));
        Exec(c, tx, "UPDATE operation_journal SET state='Done' WHERE id=$i", ("$i", opId));
        tx.Commit();
    }

    private string ReadSiteFolder(Guid siteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT folder_name FROM sites WHERE id=$i";
        cmd.Parameters.AddWithValue("$i", siteId.ToString());
        return cmd.ExecuteScalar() as string
            ?? throw new InvalidOperationException("Site not found or has no folder.");
    }

    private InspectionInfo ReadInspection(Guid inspectionId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT i.status, i.inspection_date, i.site_id, s.folder_name
            FROM inspections i JOIN sites s ON s.id = i.site_id WHERE i.id=$i
            """;
        cmd.Parameters.AddWithValue("$i", inspectionId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Inspection not found.");
        return new InspectionInfo(Enum.Parse<InspectionStatus>(r.GetString(0)),
            DateOnly.ParseExact(r.GetString(1), DateFormat), r.GetString(2), r.GetString(3));
    }

    private bool DateInUse(string siteId, DateOnly date, Guid? exceptInspectionId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM inspections WHERE site_id=$s AND inspection_date=$d AND id<>$x";
        cmd.Parameters.AddWithValue("$s", siteId);
        cmd.Parameters.AddWithValue("$d", date.ToString(DateFormat));
        cmd.Parameters.AddWithValue("$x", exceptInspectionId?.ToString() ?? "");
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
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
