using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Domain;

namespace OVST.Infrastructure;

public sealed record ImportResult(Guid PhotoId, bool PossibleDuplicate, InspectionStatus InspectionStatus, string StoredName);

public enum ImportRecoveryOutcome { Completed, DiscardedPartialCopy, NeedsAttention }

public sealed record ImportRecoveryResult(string OperationId, ImportRecoveryOutcome Outcome, string Detail);

/// <summary>
/// Imports a photo as untouched evidence: a byte-for-byte copy (so EXIF/GPS is preserved, P13), verified by hash.
/// Recoverable pattern: journal -> copy to a temp file -> verify hash -> move into place -> insert the row
/// (and complete the journal) in one transaction. Recover() finishes or cleanly discards interrupted imports.
/// Only OVST's own temp files are ever deleted by recovery; a stored original is never modified or removed.
/// </summary>
public sealed class PhotoImportService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null)
{
    private const string Kind = "ImportPhoto";
    private const string DateFormat = "yyyy-MM-dd";
    private const string TempFolder = ".ovst-tmp";

    private sealed record ImportPayload(
        string InspectionId, string PhotoId, string SiteFolder, string Date,
        string StoredName, string OriginalName, string Sha256, string NewStatus);

    private sealed record InspectionInfo(InspectionStatus Status, string SiteFolder, string Date);

    private string InspectionDir(string siteFolder, string date) => Path.Combine(dataRoot, "Sites", siteFolder, date);
    private string PhotosDir(string siteFolder, string date) => Path.Combine(InspectionDir(siteFolder, date), "Photos");
    private string TempDir(string siteFolder, string date) => Path.Combine(InspectionDir(siteFolder, date), TempFolder);
    private string TempPath(ImportPayload p, string opId) => Path.Combine(TempDir(p.SiteFolder, p.Date), opId + ".tmp");
    private string FinalPath(ImportPayload p) => Path.Combine(PhotosDir(p.SiteFolder, p.Date), p.StoredName);

    public ImportResult ImportPhoto(Guid inspectionId, string sourcePath)
    {
        var info = ReadInspection(inspectionId);
        var newStatus = InspectionLifecycle.ApplyMeaningfulEdit(info.Status); // P15: reopens Completed; Closed refused
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Photo not found.", sourcePath);

        JournalGuard.ThrowIfOperationsPending(db);

        var hash = Sha256File(sourcePath);
        var duplicate = HashExists(inspectionId, hash); // P10 (scope assumed: same Inspection)

        var photosDir = PhotosDir(info.SiteFolder, info.Date);

        var originalName = Path.GetFileName(sourcePath);
        var payload = new ImportPayload(inspectionId.ToString(), Guid.NewGuid().ToString(), info.SiteFolder, info.Date,
            UniqueName(photosDir, originalName), originalName, hash, newStatus.ToString());
        var opId = Guid.NewGuid().ToString();

        using (var c = db.Open())
            Exec(c, null, "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')",
                ("$i", opId), ("$k", Kind), ("$p", JsonSerializer.Serialize(payload)));
        crashHook?.Invoke("AfterJournal");

        Directory.CreateDirectory(photosDir);
        Directory.CreateDirectory(TempDir(info.SiteFolder, info.Date));

        var temp = TempPath(payload, opId);
        CopyWithHook(sourcePath, temp);
        if (Sha256File(temp) != hash)
        {
            File.Delete(temp); // our own scratch file
            throw new IOException("Copy verification failed; the photo was not imported.");
        }
        crashHook?.Invoke("AfterCopy");

        File.Move(temp, FinalPath(payload));
        crashHook?.Invoke("AfterMove");

        Finalize(opId, payload);
        return new ImportResult(Guid.Parse(payload.PhotoId), duplicate, newStatus, payload.StoredName);
    }

    public IReadOnlyList<ImportRecoveryResult> Recover()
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

        var results = new List<ImportRecoveryResult>();
        foreach (var (id, json) in pending)
        {
            var p = JsonSerializer.Deserialize<ImportPayload>(json)!;
            var temp = TempPath(p, id);
            var final = FinalPath(p);

            if (File.Exists(final))
            {
                if (Sha256File(final) == p.Sha256)
                {
                    Finalize(id, p);
                    results.Add(new(id, ImportRecoveryOutcome.Completed, "File was in place; database updated."));
                }
                else
                {
                    Flag(id); // never touch a file that does not match what we recorded
                    results.Add(new(id, ImportRecoveryOutcome.NeedsAttention, "Stored file does not match its recorded hash."));
                }
            }
            else if (File.Exists(temp) && Sha256File(temp) == p.Sha256)
            {
                File.Move(temp, final);
                Finalize(id, p);
                results.Add(new(id, ImportRecoveryOutcome.Completed, "Verified copy moved into place; database updated."));
            }
            else
            {
                if (File.Exists(temp)) File.Delete(temp); // incomplete scratch copy
                MarkState(id, "RolledBack");
                results.Add(new(id, ImportRecoveryOutcome.DiscardedPartialCopy, "Import was incomplete and has been discarded. Import the photo again."));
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

    private void Finalize(string opId, ImportPayload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "INSERT INTO photos(id,inspection_id,file_name,sha256,stored_name) VALUES($p,$i,$f,$h,$s)",
            ("$p", p.PhotoId), ("$i", p.InspectionId), ("$f", p.OriginalName), ("$h", p.Sha256), ("$s", p.StoredName));
        Exec(c, tx, "UPDATE inspections SET status=$s WHERE id=$i", ("$s", p.NewStatus), ("$i", p.InspectionId));
        Exec(c, tx, "UPDATE operation_journal SET state='Done' WHERE id=$i", ("$i", opId));
        tx.Commit();
    }

    private void Flag(string opId) => MarkState(opId, "NeedsAttention");

    private void MarkState(string opId, string state)
    {
        using var c = db.Open();
        Exec(c, null, "UPDATE operation_journal SET state=$s WHERE id=$i", ("$s", state), ("$i", opId));
    }

    /// <summary>Copies in chunks; the hook after the first chunk lets tests simulate dying mid-copy.</summary>
    private void CopyWithHook(string source, string dest)
    {
        using var input = File.OpenRead(source);
        using var output = File.Create(dest);
        var buffer = new byte[64 * 1024];
        var first = true;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
            if (first)
            {
                first = false;
                output.Flush();
                crashHook?.Invoke("MidCopy");
            }
        }
    }

    private static string UniqueName(string dir, string name)
    {
        if (!File.Exists(Path.Combine(dir, name))) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){ext}";
            if (!File.Exists(Path.Combine(dir, candidate))) return candidate;
        }
    }

    public static string Sha256File(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private bool HashExists(Guid inspectionId, string hash)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE inspection_id=$i AND sha256=$h";
        cmd.Parameters.AddWithValue("$i", inspectionId.ToString());
        cmd.Parameters.AddWithValue("$h", hash);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private InspectionInfo ReadInspection(Guid inspectionId)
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
        return new InspectionInfo(Enum.Parse<InspectionStatus>(r.GetString(0)), r.GetString(1), r.GetString(2));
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
