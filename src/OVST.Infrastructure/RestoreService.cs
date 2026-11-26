using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace OVST.Infrastructure;

/// <summary>Why a Restore was refused before anything was changed.</summary>
public sealed class RestoreRefusedException(string message) : Exception(message);

/// <summary>P34: the current data holds Closed Inspections and the inspector has not explicitly accepted replacing them.</summary>
public sealed class ClosedInspectionsNotAcknowledgedException(int count)
    : Exception($"Restoring will replace data containing {count} permanently Closed Inspection record(s).")
{
    public int ClosedInspectionCount { get; } = count;
}

/// <summary>What the inspector must be told before Restore (P33/P34/P16).</summary>
public sealed record RestoreAssessment(BackupValidation Backup, int ClosedInspectionsReplaced)
{
    public bool CanRestore => Backup.CanRestore;
    public bool NeedsClosedInspectionWarning => ClosedInspectionsReplaced > 0;
}

public sealed record RestoreResult(string DataRoot, string? PreviousRoot);

public enum RestoreRecoveryOutcome
{
    NothingToRecover,
    /// <summary>An unfinished Restore was undone; the previous data is the active data again (P35).</summary>
    RolledBack,
    /// <summary>An unfinished Restore had in fact finished; the restored data is active.</summary>
    Completed,
    /// <summary>Restore is done; the inspector still has to choose Keep or Permanently Delete the previous data (P33).</summary>
    AwaitingPreviousDataDecision,
    /// <summary>Ambiguous. Nothing was changed or deleted (TR-1). Report only.</summary>
    NeedsAttention,
}

public sealed record RestoreRecoveryResult(RestoreRecoveryOutcome Outcome, string Detail, string? PreviousRoot = null);

/// <summary>
/// Restores a .ovstbackup into the configured Data Location (P18) using a staged swap, so the previous data is
/// never modified or deleted while the restore is in progress (P33, P35).
///
///  1. Validate the backup (P16; newer refused) and refuse if operations are pending (TR-1).
///  2. Extract into a staging folder next to the data folder, verifying every file's SHA-256.
///  3. Migrate an older database, check integrity, check every photo file exists, recreate empty folders.
///  4. Swap: data folder -> "previous" sibling, staging -> data folder (two renames on the same drive).
///  5. Verify the new data folder. If it fails, swap back (P35).
///  6. Ask Keep / Permanently Delete previous data (P33). Nothing is deleted before that answer.
///
/// The restore journal lives in the settings folder (outside the data), so it survives the swap. Restore is a
/// recovery-style operation: it never changes Inspection statuses.
/// </summary>
public sealed class RestoreService(string settingsDir, Action<string>? crashHook = null)
{
    private const string DbName = "ovst.db";
    private const string ManifestName = "manifest.json";
    private string JournalPath => Path.Combine(settingsDir, "restore.json");

    private sealed class RestoreJournal
    {
        public string State { get; set; } = "Staging"; // Staging | Swapping | AwaitingPreviousDecision | DeletingPrevious
        public string DataRoot { get; set; } = "";
        public string StagingRoot { get; set; } = "";
        public string PreviousRoot { get; set; } = "";
        public bool HadPreviousData { get; set; }
    }

    // ---------------------------------------------------------------- assessment (shown before Restore)

    public RestoreAssessment Assess(string dataRoot, string backupPath) =>
        new(BackupService.Validate(backupPath), CountClosedInspections(dataRoot));

    public static int CountClosedInspections(string dataRoot)
    {
        var dbPath = Path.Combine(dataRoot, DbName);
        if (!File.Exists(dbPath)) return 0;
        try
        {
            using var c = new OvstDatabase(dbPath).Open();
            return Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM inspections WHERE status = 'Closed'"));
        }
        catch (SqliteException) { return 0; }
    }

    // ---------------------------------------------------------------- restore

    public RestoreResult Restore(string dataRoot, string backupPath, bool acknowledgeClosedInspectionReplacement)
    {
        if (File.Exists(JournalPath))
            throw new RestoreRefusedException("An earlier restore or data move still needs attention before another can start.");

        var root = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar);
        var backup = Path.GetFullPath(backupPath);
        var parent = Path.GetDirectoryName(root) ?? throw new RestoreRefusedException("The data folder has no parent folder to stage a restore in.");

        if (backup.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new RestoreRefusedException("The backup file is inside the OVST data folder; move it elsewhere first.");

        var validation = BackupService.Validate(backup);
        if (!validation.CanRestore)
            throw new RestoreRefusedException(validation.Problems.FirstOrDefault() ?? "This backup cannot be restored.");

        var hadPrevious = Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any();
        if (hadPrevious && File.Exists(Path.Combine(root, DbName)))
            JournalGuard.ThrowIfOperationsPending(new OvstDatabase(Path.Combine(root, DbName))); // TR-1

        var closed = CountClosedInspections(root);
        if (closed > 0 && !acknowledgeClosedInspectionReplacement)
            throw new ClosedInspectionsNotAcknowledgedException(closed); // P34

        var id = Guid.NewGuid().ToString("N")[..8];
        var name = Path.GetFileName(root);
        var journal = new RestoreJournal
        {
            State = "Staging",
            DataRoot = root,
            StagingRoot = Path.Combine(parent, $"{name}.restoring-{id}"),
            PreviousRoot = UniquePath(Path.Combine(parent, $"{name} (previous {DateTime.Now:yyyy-MM-dd HHmmss})")),
            HadPreviousData = hadPrevious,
        };
        Directory.CreateDirectory(settingsDir);
        WriteJournal(journal);

        try
        {
            Stage(backup, journal.StagingRoot);
            crashHook?.Invoke("AfterStaging");

            journal.State = "Swapping";
            WriteJournal(journal);
            if (hadPrevious)
            {
                Directory.Move(root, journal.PreviousRoot);
                crashHook?.Invoke("AfterMoveAside");
            }
            else if (Directory.Exists(root)) Directory.Delete(root); // empty folder only
            Directory.Move(journal.StagingRoot, root);
            crashHook?.Invoke("AfterSwap");

            VerifyActive(root); // P35: failure here rolls back below
        }
        catch (SimulatedCrashException) { throw; } // a real crash leaves the journal for Recover()
        catch
        {
            RollBack(journal);
            throw;
        }

        if (!hadPrevious) { DeleteJournal(); return new RestoreResult(root, null); }
        journal.State = "AwaitingPreviousDecision";
        WriteJournal(journal);
        return new RestoreResult(root, journal.PreviousRoot);
    }

    // ---------------------------------------------------------------- previous data decision (P33)

    public string? PendingPreviousDataDecision()
    {
        var j = ReadJournal();
        return j is { State: "AwaitingPreviousDecision" } ? j.PreviousRoot : null;
    }

    public void KeepPreviousData()
    {
        var j = ReadJournal();
        if (j is not { State: "AwaitingPreviousDecision" }) throw new InvalidOperationException("No previous data is waiting for a decision.");
        DeleteJournal(); // the old copy is now the user's responsibility
    }

    public void DeletePreviousData()
    {
        var j = ReadJournal();
        if (j is not { State: "AwaitingPreviousDecision" or "DeletingPrevious" })
            throw new InvalidOperationException("No previous data is waiting for a decision.");
        FinishDeletingPrevious(j);
    }

    private void FinishDeletingPrevious(RestoreJournal j)
    {
        // Safety: only delete once the restored data is verifiably active.
        if (!File.Exists(Path.Combine(j.DataRoot, DbName)))
            throw new InvalidOperationException("The restored data is not active; the previous data was not deleted.");
        j.State = "DeletingPrevious";
        WriteJournal(j);
        crashHook?.Invoke("BeforeDeletePrevious");
        if (Directory.Exists(j.PreviousRoot)) Directory.Delete(j.PreviousRoot, recursive: true);
        DeleteJournal();
    }

    // ---------------------------------------------------------------- crash recovery (P35, TR-1)

    public RestoreRecoveryResult Recover()
    {
        var j = ReadJournal();
        if (j is null) return new(RestoreRecoveryOutcome.NothingToRecover, "No restore was in progress.");

        var root = Directory.Exists(j.DataRoot);
        var prev = Directory.Exists(j.PreviousRoot);
        var stage = Directory.Exists(j.StagingRoot);

        switch (j.State)
        {
            case "Staging":
                // The data folder was never touched. Remove only OVST's own staging folder.
                if (stage) Directory.Delete(j.StagingRoot, true);
                DeleteJournal();
                return new(RestoreRecoveryOutcome.RolledBack, "An unfinished restore was cancelled; your data is unchanged.");

            case "Swapping":
                if (stage && !prev && (root || !j.HadPreviousData))
                {   // nothing moved yet
                    Directory.Delete(j.StagingRoot, true);
                    DeleteJournal();
                    return new(RestoreRecoveryOutcome.RolledBack, "An unfinished restore was cancelled; your data is unchanged.");
                }
                if (stage && prev && !root && j.HadPreviousData)
                {   // only the first rename happened
                    Directory.Move(j.PreviousRoot, j.DataRoot);
                    Directory.Delete(j.StagingRoot, true);
                    DeleteJournal();
                    return new(RestoreRecoveryOutcome.RolledBack, "An unfinished restore was undone; your previous data is active again.");
                }
                if (!stage && root && (prev || !j.HadPreviousData))
                {   // both renames happened: verify, otherwise undo
                    try { VerifyActive(j.DataRoot); }
                    catch (Exception ex) when (ex is not SimulatedCrashException)
                    {
                        if (!j.HadPreviousData)
                            return new(RestoreRecoveryOutcome.NeedsAttention, "The restored data could not be verified and there is no previous data to return to. Nothing was changed.");
                        RollBack(j);
                        return new(RestoreRecoveryOutcome.RolledBack, "The restored data failed verification; your previous data is active again.");
                    }
                    if (!j.HadPreviousData)
                    {
                        DeleteJournal();
                        return new(RestoreRecoveryOutcome.Completed, "The restore had finished and is active.");
                    }
                    j.State = "AwaitingPreviousDecision";
                    WriteJournal(j);
                    return new(RestoreRecoveryOutcome.AwaitingPreviousDataDecision, "The restore finished. Choose whether to keep the previous data.", j.PreviousRoot);
                }
                return Ambiguous(j);

            case "AwaitingPreviousDecision":
                return new(RestoreRecoveryOutcome.AwaitingPreviousDataDecision, "Choose whether to keep the previous data.", j.PreviousRoot);

            case "DeletingPrevious":
                if (!File.Exists(Path.Combine(j.DataRoot, DbName))) return Ambiguous(j);
                FinishDeletingPrevious(j);
                return new(RestoreRecoveryOutcome.Completed, "Removal of the previous data was finished.");

            default:
                return Ambiguous(j);
        }
    }

    private static RestoreRecoveryResult Ambiguous(RestoreJournal j) =>
        new(RestoreRecoveryOutcome.NeedsAttention,
            "A restore was interrupted in a state OVST cannot safely resolve. No files were changed or deleted.", j.PreviousRoot);

    // ---------------------------------------------------------------- staging and verification

    private void Stage(string backupPath, string staging)
    {
        Directory.CreateDirectory(staging);
        using var zip = ZipFile.OpenRead(backupPath);
        BackupManifest manifest;
        using (var s = zip.GetEntry(ManifestName)!.Open())
            manifest = JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new RestoreRefusedException("Unreadable backup manifest.");

        var stagingFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        foreach (var f in manifest.Files)
        {
            var dest = Path.GetFullPath(Path.Combine(staging, f.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                throw new RestoreRefusedException("Unsafe file path in backup.");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            using var input = zip.GetEntry(f.Path)!.Open();
            using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
            }
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), f.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RestoreRefusedException($"A file did not match its checksum while restoring: {f.Path}");
        }
        crashHook?.Invoke("MidStaging");

        var db = new OvstDatabase(Path.Combine(staging, DbName));
        if (db.SchemaVersion() < SchemaInfo.LatestVersion) db.Migrate(); // P16: older backups migrate on the staged copy only
        VerifyDatabaseAndPhotos(staging, recreateFolders: true);
    }

    private static void VerifyActive(string root)
    {
        var db = new OvstDatabase(Path.Combine(root, DbName));
        if (db.SchemaVersion() != SchemaInfo.LatestVersion) throw new IOException("Restored database has an unexpected version.");
        VerifyDatabaseAndPhotos(root, recreateFolders: false);
    }

    private static void VerifyDatabaseAndPhotos(string root, bool recreateFolders)
    {
        using var c = new OvstDatabase(Path.Combine(root, DbName)).Open();
        if (Scalar(c, "PRAGMA integrity_check;") != "ok") throw new IOException("Restored database failed its integrity check.");
        if (Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM operation_journal WHERE state IN ('Started','FileCleanup')")) > 0)
            throw new IOException("The backup contains unfinished operations.");

        if (recreateFolders)
        {   // Empty folders are not stored in backups (see BackupService); rebuild them from the database.
            foreach (var (folder, date) in Query(c, "SELECT s.folder_name, i.inspection_date FROM inspections i JOIN sites s ON s.id = i.site_id"))
                Directory.CreateDirectory(Path.Combine(root, "Sites", folder, date, "Photos"));
            foreach (var (folder, _) in Query(c, "SELECT folder_name, '' FROM sites WHERE folder_name IS NOT NULL"))
                Directory.CreateDirectory(Path.Combine(root, "Sites", folder));
        }

        foreach (var (folder, rest) in Query(c,
            "SELECT s.folder_name, i.inspection_date || '|' || COALESCE(NULLIF(p.stored_name, ''), p.file_name) " +
            "FROM photos p JOIN inspections i ON i.id = p.inspection_id JOIN sites s ON s.id = i.site_id"))
        {
            var parts = rest.Split('|', 2);
            if (!File.Exists(Path.Combine(root, "Sites", folder, parts[0], "Photos", parts[1])))
                throw new IOException($"A photo listed in the database is missing: {parts[1]}");
        }
    }

    private static List<(string, string)> Query(SqliteConnection c, string sql)
    {
        var rows = new List<(string, string)>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        return rows;
    }

    // ---------------------------------------------------------------- rollback and journal helpers

    private void RollBack(RestoreJournal j)
    {
        // Put things back as they were. Only OVST's own staging/restored folder is ever removed.
        if (Directory.Exists(j.PreviousRoot))
        {
            if (Directory.Exists(j.DataRoot))
            {
                var parked = j.StagingRoot;
                if (Directory.Exists(parked)) Directory.Delete(parked, true);
                Directory.Move(j.DataRoot, parked);
            }
            Directory.Move(j.PreviousRoot, j.DataRoot);
        }
        if (Directory.Exists(j.StagingRoot)) Directory.Delete(j.StagingRoot, true);
        DeleteJournal();
    }

    private static string UniquePath(string path)
    {
        var p = path;
        for (var i = 2; Directory.Exists(p); i++) p = $"{path}-{i}";
        return p;
    }

    private RestoreJournal? ReadJournal() =>
        File.Exists(JournalPath) ? JsonSerializer.Deserialize<RestoreJournal>(File.ReadAllText(JournalPath)) : null;

    private void WriteJournal(RestoreJournal j)
    {
        var tmp = JournalPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(j));
        File.Move(tmp, JournalPath, overwrite: true);
    }

    private void DeleteJournal() { if (File.Exists(JournalPath)) File.Delete(JournalPath); }

    private static string Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }
}
