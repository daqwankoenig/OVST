using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OVST.Infrastructure;

// ---- P32: where the data lives, and whether it is available ----

public enum LocationStatus
{
    /// <summary>No location has ever been configured; the default is used (and may be created on first run).</summary>
    FirstRunDefault,
    /// <summary>A configured location that is present and looks like an OVST data store.</summary>
    Configured,
    /// <summary>
    /// A location is configured but cannot be reached or is not an OVST data store (drive unplugged, sync folder
    /// offline, folder renamed...). OVST must tell the user and must NOT silently create a new empty data store.
    /// </summary>
    Unavailable,
}

public sealed record ResolvedLocation(LocationStatus Status, string Path);

// ---- P30 / P32 assessment of a proposed destination ----

public enum DestinationStatus
{
    /// <summary>Empty or non-existent folder that OVST may copy into directly (P30).</summary>
    UsableDirectly,
    /// <summary>Contains files. OVST must refuse; offer Choose Another Folder | Create OVST Data Folder (P30).</summary>
    NonEmpty,
    SameAsCurrent,
    InsideCurrentData,
    ContainsCurrentData,
    NotWritable,
    InsufficientSpace,
    /// <summary>Inside OVST's own program folder, which the installer replaces or removes (TR-5, P38).</summary>
    InsideAppInstallFolder,
}

public enum StorageWarning
{
    /// <summary>Removable drive: may be unplugged while OVST runs (P32).</summary>
    Removable,
    /// <summary>Network location: may become unreachable (P32).</summary>
    Network,
    /// <summary>Folder looks cloud-synchronized (OneDrive, Dropbox, ...): sync can lock or alter files (P32).</summary>
    CloudSynchronized,
}

public sealed record DestinationAssessment(DestinationStatus Status, string Path, IReadOnlyList<StorageWarning> Warnings);

public sealed class DestinationRefusedException(DestinationStatus status)
    : InvalidOperationException($"This folder cannot be used as the OVST Data Location ({status}).")
{
    public DestinationStatus Status { get; } = status;
}

public sealed class DataMoveVerificationException(string detail)
    : IOException("The copied data did not match the original, so nothing was changed. " + detail);

public sealed record MoveResult(string OldRoot, string NewRoot);

public enum DataMoveRecoveryOutcome
{
    None,
    /// <summary>A move was interrupted before it was activated; the partial copy was removed and the old location is still active.</summary>
    RolledBack,
    /// <summary>The new location is active and the inspector still has to choose Keep / Permanently Delete the old copy (P31).</summary>
    AwaitingOldCopyDecision,
    /// <summary>An interrupted deletion of the old copy was finished.</summary>
    OldCopyDeletionFinished,
}

public sealed record DataMoveRecoveryResult(DataMoveRecoveryOutcome Outcome, string Detail, string? OldRoot = null);

/// <summary>
/// Remembers where the data folder is. Lives OUTSIDE the data folder (in the per-user settings folder) because
/// OVST must find the data before it can open it. Contains only a path, never inspection data. Writes are atomic.
/// </summary>
public sealed class DataLocationSettings(string settingsDir)
{
    private string FilePath => Path.Combine(settingsDir, "settings.json");

    private sealed class SettingsFile { public string? DataLocation { get; set; } }

    public string? Load()
    {
        if (!File.Exists(FilePath)) return null;
        try { return JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(FilePath))?.DataLocation; }
        catch (JsonException) { return null; }
    }

    public void Save(string dataLocation)
    {
        Directory.CreateDirectory(settingsDir);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new SettingsFile { DataLocation = dataLocation }));
        File.Move(temp, FilePath, overwrite: true);
    }
}

/// <summary>
/// Change Data Location (P12, P17, P30, P31, P32). OVST copies the whole data folder, verifies it, activates the
/// new location, and only then asks the inspector whether to keep or permanently delete the old copy.
///   1. refuse while any journaled operation is unfinished (TR-1); refuse an unsuitable destination (P30)
///   2. journal "Copying"  3. copy (database via SQLite's own backup, so it is consistent)
///   4. verify every file (size + SHA-256), database integrity and row counts
///   5. save the new location (atomic) and journal "AwaitingOldCopyDecision"
///   6. inspector chooses Keep or Permanently Delete (P31) -- the new location is active either way.
/// Any failure before step 5 leaves the old location active and removes only the partial copy OVST itself made
/// (safe because P30 guarantees the destination was empty). The move journal lives in the settings folder, not in
/// the data being moved. Moving is not an edit: no Inspection status changes.
/// </summary>
public sealed class DataLocationService(
    string settingsDir,
    Action<string>? crashHook = null,
    Func<string, long?>? freeSpaceProvider = null,
    string? appInstallDir = null)
{
    public const string OvstDataFolderName = "OVST Data";
    private const string DbFileName = "ovst.db";

    private readonly DataLocationSettings _settings = new(settingsDir);
    private string JournalPath => Path.Combine(settingsDir, "data-move.json");

    private sealed class MoveJournal
    {
        public string State { get; set; } = "Copying"; // Copying | AwaitingOldCopyDecision | DeletingOld
        public string OldRoot { get; set; } = "";
        public string NewRoot { get; set; } = "";
        public bool DestinationExistedBefore { get; set; }
    }

    // ---------------------------------------------------------------- startup resolution (P32)

    public ResolvedLocation Resolve(string defaultLocation)
    {
        var configured = _settings.Load();
        if (configured is null) return new(LocationStatus.FirstRunDefault, Normalize(defaultLocation));
        var path = Normalize(configured);
        return Directory.Exists(path) && File.Exists(Path.Combine(path, DbFileName))
            ? new(LocationStatus.Configured, path)
            : new(LocationStatus.Unavailable, path); // never create a replacement store here
    }

    /// <summary>Records the very first data location (used once, on first run).</summary>
    public void RememberLocation(string path) => _settings.Save(Normalize(path));

    // ---------------------------------------------------------------- assessing a destination (P30, P32)

    public DestinationAssessment AssessDestination(string currentRoot, string candidate)
    {
        var current = Normalize(currentRoot);
        var dest = Normalize(candidate);
        var warnings = WarningsFor(dest);

        if (appInstallDir is not null && OvstPaths.IsSameOrInside(dest, appInstallDir))
            return new(DestinationStatus.InsideAppInstallFolder, dest, warnings);
        if (Same(dest, current)) return new(DestinationStatus.SameAsCurrent, dest, warnings);
        if (IsInside(dest, current)) return new(DestinationStatus.InsideCurrentData, dest, warnings);
        if (IsInside(current, dest)) return new(DestinationStatus.ContainsCurrentData, dest, warnings);
        if (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any())
            return new(DestinationStatus.NonEmpty, dest, warnings);
        if (!IsWritable(dest)) return new(DestinationStatus.NotWritable, dest, warnings);

        var needed = (long)(DirectorySize(current) * 1.1) + 64L * 1024 * 1024;
        var free = (freeSpaceProvider ?? DefaultFreeSpace)(dest);
        if (free is { } f && f < needed) return new(DestinationStatus.InsufficientSpace, dest, warnings);

        return new(DestinationStatus.UsableDirectly, dest, warnings);
    }

    /// <summary>
    /// P30: "Create OVST Data Folder". Returns the path of the new empty subfolder. An existing empty one is fine;
    /// an existing non-empty one is never overwritten or merged.
    /// </summary>
    public string CreateOvstDataFolder(string chosenLocation)
    {
        var sub = Path.Combine(Normalize(chosenLocation), OvstDataFolderName);
        if (Directory.Exists(sub) && Directory.EnumerateFileSystemEntries(sub).Any())
            throw new DestinationRefusedException(DestinationStatus.NonEmpty);
        Directory.CreateDirectory(sub);
        return sub;
    }

    public static IReadOnlyList<StorageWarning> WarningsFor(string path)
    {
        var warnings = new List<StorageWarning>();
        var full = Normalize(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) warnings.Add(StorageWarning.Network);
        try
        {
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var type = new DriveInfo(root).DriveType;
                if (type == DriveType.Removable) warnings.Add(StorageWarning.Removable);
                if (type == DriveType.Network) warnings.Add(StorageWarning.Network);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { /* unknown: no warning */ }

        if (full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(IsSyncFolderName))
            warnings.Add(StorageWarning.CloudSynchronized);
        return warnings;
    }

    private static bool IsSyncFolderName(string segment) =>
        segment.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase) ||
        segment.StartsWith("Dropbox", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("Google Drive", StringComparison.OrdinalIgnoreCase) ||
        segment.StartsWith("GoogleDrive", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("iCloudDrive", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("iCloud Drive", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("Box", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("Box Sync", StringComparison.OrdinalIgnoreCase) ||
        segment.StartsWith("pCloud", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- the move

    public MoveResult MoveDataLocation(string currentRoot, string destination)
    {
        var current = Normalize(currentRoot);
        var dest = Normalize(destination);

        if (File.Exists(JournalPath))
            throw new InvalidOperationException("A previous Data Location move has not been finished yet.");
        JournalGuard.ThrowIfOperationsPending(new OvstDatabase(Path.Combine(current, DbFileName))); // TR-1

        var assessment = AssessDestination(current, dest);
        if (assessment.Status != DestinationStatus.UsableDirectly) throw new DestinationRefusedException(assessment.Status);

        var journal = new MoveJournal { OldRoot = current, NewRoot = dest, DestinationExistedBefore = Directory.Exists(dest) };
        WriteJournal(journal);
        crashHook?.Invoke("AfterJournal");

        try
        {
            Directory.CreateDirectory(dest);
            CopyAll(current, dest);
            crashHook?.Invoke("AfterCopy");
            Verify(current, dest);
            crashHook?.Invoke("AfterVerify");
        }
        catch (Exception ex) when (ex is not SimulatedCrashException)
        {
            RollBack(journal); // only OVST's own partial copy; the destination was empty when we started (P30)
            throw;
        }

        _settings.Save(dest); // activation
        crashHook?.Invoke("AfterSettings");
        journal.State = "AwaitingOldCopyDecision";
        WriteJournal(journal);
        crashHook?.Invoke("AfterActivate");
        return new MoveResult(current, dest);
    }

    /// <summary>The old location awaiting the P31 decision, or null.</summary>
    public string? PendingOldCopyDecision()
    {
        var j = ReadJournal();
        return j is { State: "AwaitingOldCopyDecision" } ? j.OldRoot : null;
    }

    /// <summary>P31 "Keep Old Copy": the old copy stays on disk and is no longer managed by OVST.</summary>
    public void KeepOldCopy()
    {
        _ = RequireAwaitingDecision();
        File.Delete(JournalPath);
    }

    /// <summary>P31 "Permanently Delete Old Copy". Only ever after the new location is verified AND active.</summary>
    public void DeleteOldCopy()
    {
        var j = RequireAwaitingDecision();
        EnsureSafeToDelete(j);
        j.State = "DeletingOld";
        WriteJournal(j);
        crashHook?.Invoke("DuringDeleteOld");
        FinishDeletingOld(j);
    }

    /// <summary>Startup recovery for an interrupted move. Preserves data when in doubt.</summary>
    public DataMoveRecoveryResult Recover()
    {
        var j = ReadJournal();
        if (j is null) return new(DataMoveRecoveryOutcome.None, "No Data Location move in progress.");

        switch (j.State)
        {
            case "Copying":
                if (_settings.Load() is { } saved && Same(Normalize(saved), j.NewRoot))
                {
                    // Died after activation but before the journal was updated: the new location is active.
                    j.State = "AwaitingOldCopyDecision";
                    WriteJournal(j);
                    return new(DataMoveRecoveryOutcome.AwaitingOldCopyDecision,
                        "The new Data Location is active. Choose whether to keep or delete the old copy.", j.OldRoot);
                }
                RollBack(j);
                return new(DataMoveRecoveryOutcome.RolledBack,
                    "A Data Location move was interrupted before it finished. The partial copy was removed and your data is unchanged.");

            case "DeletingOld":
                EnsureSafeToDelete(j);
                FinishDeletingOld(j);
                return new(DataMoveRecoveryOutcome.OldCopyDeletionFinished, "Deleting the old copy was finished.");

            default: // AwaitingOldCopyDecision
                return new(DataMoveRecoveryOutcome.AwaitingOldCopyDecision,
                    "The new Data Location is active. Choose whether to keep or delete the old copy.", j.OldRoot);
        }
    }

    // ---------------------------------------------------------------- internals

    private MoveJournal RequireAwaitingDecision()
    {
        var j = ReadJournal();
        if (j is not { State: "AwaitingOldCopyDecision" })
            throw new InvalidOperationException("There is no old copy waiting for a decision.");
        return j;
    }

    private void EnsureSafeToDelete(MoveJournal j)
    {
        // Never delete anything unless the new location is the active one, and the target really is an OVST store.
        if (_settings.Load() is not { } saved || !Same(Normalize(saved), j.NewRoot))
            throw new InvalidOperationException("The new Data Location is not active, so the old copy will not be deleted.");
        if (Same(j.OldRoot, j.NewRoot) || IsInside(j.NewRoot, j.OldRoot) || IsInside(j.OldRoot, j.NewRoot))
            throw new InvalidOperationException("The old and new locations overlap, so nothing will be deleted.");
        if (Directory.Exists(j.OldRoot) && !File.Exists(Path.Combine(j.OldRoot, DbFileName)))
            throw new InvalidOperationException("The old location no longer looks like an OVST data folder, so it will not be deleted.");
    }

    private void FinishDeletingOld(MoveJournal j)
    {
        if (Directory.Exists(j.OldRoot)) Directory.Delete(j.OldRoot, recursive: true);
        File.Delete(JournalPath);
    }

    private void RollBack(MoveJournal j)
    {
        if (Directory.Exists(j.NewRoot) && !Same(j.NewRoot, j.OldRoot) && !IsInside(j.OldRoot, j.NewRoot) && !IsInside(j.NewRoot, j.OldRoot))
        {
            if (j.DestinationExistedBefore)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(j.NewRoot))
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry);
                }
            }
            else Directory.Delete(j.NewRoot, true);
        }
        if (File.Exists(JournalPath)) File.Delete(JournalPath);
    }

    private static void CopyAll(string source, string dest)
    {
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            if (IsDatabaseFile(rel)) continue; // handled by SQLite's own backup below
            File.Copy(file, Path.Combine(dest, rel));
        }

        BackupDatabase(Path.Combine(source, DbFileName), Path.Combine(dest, DbFileName));
    }

    private static bool IsDatabaseFile(string relativePath) =>
        relativePath is DbFileName or DbFileName + "-wal" or DbFileName + "-shm" or DbFileName + "-journal";

    private static void BackupDatabase(string from, string to)
    {
        using var src = new OvstDatabase(from).Open();
        var destCs = new SqliteConnectionStringBuilder { DataSource = to, Pooling = false }.ToString();
        using var dst = new SqliteConnection(destCs);
        dst.Open();
        src.BackupDatabase(dst); // consistent snapshot even if the database is in use
    }

    private static void Verify(string source, string dest)
    {
        var sourceFiles = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(source, f)).Where(r => !IsDatabaseFile(r)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destFiles = Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dest, f)).Where(r => !IsDatabaseFile(r)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = sourceFiles.Except(destFiles).FirstOrDefault();
        if (missing is not null) throw new DataMoveVerificationException($"Missing in the copy: {missing}");
        var extra = destFiles.Except(sourceFiles).FirstOrDefault();
        if (extra is not null) throw new DataMoveVerificationException($"Unexpected file in the copy: {extra}");

        foreach (var rel in sourceFiles)
        {
            var a = Path.Combine(source, rel);
            var b = Path.Combine(dest, rel);
            if (new FileInfo(a).Length != new FileInfo(b).Length)
                throw new DataMoveVerificationException($"Size differs: {rel}");
            if (PhotoImportService.Sha256File(a) != PhotoImportService.Sha256File(b))
                throw new DataMoveVerificationException($"Content differs: {rel}");
        }

        var newDb = Path.Combine(dest, DbFileName);
        if (!File.Exists(newDb)) throw new DataMoveVerificationException("The database was not copied.");
        var oldOvst = new OvstDatabase(Path.Combine(source, DbFileName));
        var newOvst = new OvstDatabase(newDb);
        using var o = oldOvst.Open();
        using var n = newOvst.Open();
        if (Scalar(n, "PRAGMA integrity_check;") != "ok") throw new DataMoveVerificationException("The copied database failed its integrity check.");
        if (Scalar(o, "PRAGMA user_version;") != Scalar(n, "PRAGMA user_version;"))
            throw new DataMoveVerificationException("Database versions differ.");
        foreach (var table in new[] { "sites", "inspections", "photos", "automated_observations", "image_suitability_warnings" })
            if (Scalar(o, $"SELECT COUNT(*) FROM {table}") != Scalar(n, $"SELECT COUNT(*) FROM {table}"))
                throw new DataMoveVerificationException($"Row counts differ in {table}.");
    }

    private static string Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private void WriteJournal(MoveJournal j)
    {
        Directory.CreateDirectory(settingsDir);
        var temp = JournalPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(j));
        File.Move(temp, JournalPath, overwrite: true);
    }

    private MoveJournal? ReadJournal() =>
        File.Exists(JournalPath) ? JsonSerializer.Deserialize<MoveJournal>(File.ReadAllText(JournalPath)) : null;

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="child"/> is strictly inside <paramref name="parent"/>.</summary>
    private static bool IsInside(string child, string parent) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static long DirectorySize(string path) =>
        Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

    private static long? DefaultFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsWritable(string dest)
    {
        var probeDir = dest;
        while (!Directory.Exists(probeDir))
        {
            var parent = Path.GetDirectoryName(probeDir);
            if (string.IsNullOrEmpty(parent)) return false;
            probeDir = parent;
        }
        try
        {
            var probe = Path.Combine(probeDir, ".ovst-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
