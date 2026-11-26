using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OVST.Infrastructure;

public sealed record BackupFileEntry(string Path, long Size, string Sha256);

/// <summary>The manifest stored inside every .ovstbackup file (P16: format and app version, integrity info).</summary>
public sealed class BackupManifest
{
    public int FormatVersion { get; set; }
    public string AppVersion { get; set; } = "";
    public int SchemaVersion { get; set; }
    public DateTime CreatedUtc { get; set; }
    public List<BackupFileEntry> Files { get; set; } = [];
}

public sealed record BackupResult(string BackupPath, int FileCount, long TotalBytes, int SchemaVersion);

public enum BackupCompatibility
{
    /// <summary>Same format and database version as this OVST: can be restored as is.</summary>
    Current,
    /// <summary>Made by an older OVST: restorable only because a migration path exists (P16).</summary>
    OlderNeedsMigration,
    /// <summary>Made by a newer OVST: refused (P16).</summary>
    NewerRefused,
    /// <summary>Damaged, incomplete or not an OVST backup.</summary>
    Invalid,
}

public sealed record BackupValidation(
    BackupCompatibility Compatibility,
    IReadOnlyList<string> Problems,
    int FormatVersion,
    int SchemaVersion,
    string AppVersion,
    DateTime CreatedUtc,
    int FileCount)
{
    public bool CanRestore => Compatibility is BackupCompatibility.Current or BackupCompatibility.OlderNeedsMigration;
}

/// <summary>
/// Creates and validates .ovstbackup files (P16, P18). A backup is one ZIP holding a manifest.json, a consistent
/// snapshot of the database (SQLite's own backup, taken while the data is quiet), and every file under the data
/// folder, each with its size and SHA-256 in the manifest. It is written to a temp file and moved into place, so a
/// crash never leaves a half-written backup that looks real. Backups are copies; creating one never changes the data.
/// Validation reads the backup without restoring anything and never trusts file names inside it.
/// Restoring (staged, with Closed-Inspection warnings) is a separate step built on top of validation.
/// </summary>
public sealed class BackupService(string appVersion = "0.0.0-dev", Action<string>? crashHook = null)
{
    public const int SupportedFormatVersion = 1;
    public const string Extension = ".ovstbackup";
    private const string ManifestName = "manifest.json";
    private const string DbName = "ovst.db";

    public BackupResult CreateBackup(string dataRoot, string backupPath)
    {
        var root = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar);
        var target = Path.GetFullPath(backupPath);
        if (!target.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A backup file must end with {Extension}.", nameof(backupPath));
        if (target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The backup cannot be saved inside the OVST data folder.");
        if (File.Exists(target)) throw new IOException("A file with that name already exists; choose another name.");

        var db = new OvstDatabase(Path.Combine(root, DbName));
        JournalGuard.ThrowIfOperationsPending(db); // TR-1: only back up a quiet, consistent data set

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        var snapshot = Path.Combine(Path.GetTempPath(), "ovst-snapshot-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            SnapshotDatabase(db, snapshot);
            crashHook?.Invoke("AfterSnapshot");

            var manifest = new BackupManifest
            {
                FormatVersion = SupportedFormatVersion,
                AppVersion = appVersion,
                SchemaVersion = db.SchemaVersion(),
                CreatedUtc = DateTime.UtcNow,
            };

            using (var zipStream = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                manifest.Files.Add(AddFile(zip, snapshot, DbName));
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, file);
                    if (IsExcluded(rel)) continue;
                    manifest.Files.Add(AddFile(zip, file, rel.Replace(Path.DirectorySeparatorChar, '/')));
                    crashHook?.Invoke("MidBackup");
                }
                var entry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                using var w = entry.Open();
                JsonSerializer.Serialize(w, manifest, new JsonSerializerOptions { WriteIndented = true });
            }
            crashHook?.Invoke("AfterWrite");

            var check = Validate(temp);
            if (check.Compatibility != BackupCompatibility.Current)
                throw new IOException("The new backup failed its own check: " + string.Join("; ", check.Problems));

            File.Move(temp, target);
            return new BackupResult(target, manifest.Files.Count, manifest.Files.Sum(f => f.Size), manifest.SchemaVersion);
        }
        catch (Exception ex) when (ex is not SimulatedCrashException)
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            TryDelete(snapshot);
        }
    }

    /// <summary>Checks a backup without restoring anything. Never throws for a bad file; reports it instead.</summary>
    public static BackupValidation Validate(string backupPath)
    {
        var problems = new List<string>();
        BackupValidation Invalid(string why, BackupManifest? m = null)
        {
            problems.Add(why);
            return new(BackupCompatibility.Invalid, problems, m?.FormatVersion ?? 0, m?.SchemaVersion ?? 0,
                m?.AppVersion ?? "", m?.CreatedUtc ?? default, m?.Files.Count ?? 0);
        }

        try
        {
            using var zip = ZipFile.OpenRead(backupPath);
            var manifestEntry = zip.GetEntry(ManifestName);
            if (manifestEntry is null) return Invalid("This file is not an OVST backup (no manifest).");

            BackupManifest manifest;
            using (var s = manifestEntry.Open())
                manifest = JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new JsonException("empty manifest");

            // P16: a backup from a newer OVST is refused, whatever else it contains.
            if (manifest.FormatVersion > SupportedFormatVersion || manifest.SchemaVersion > Migrations.All.Length)
                return new(BackupCompatibility.NewerRefused,
                    ["This backup was made by a newer version of OVST. Update OVST to restore it."],
                    manifest.FormatVersion, manifest.SchemaVersion, manifest.AppVersion, manifest.CreatedUtc, manifest.Files.Count);
            if (manifest.FormatVersion < 1) return Invalid("Unrecognized backup format.", manifest);

            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in manifest.Files)
            {
                if (!IsSafeRelativePath(f.Path)) { problems.Add($"Unsafe file path in backup: {f.Path}"); continue; }
                if (!listed.Add(f.Path)) { problems.Add($"Duplicate file in backup: {f.Path}"); continue; }
                var entry = zip.GetEntry(f.Path);
                if (entry is null) { problems.Add($"Missing from backup: {f.Path}"); continue; }
                if (entry.Length != f.Size) { problems.Add($"Size does not match: {f.Path}"); continue; }
                using var es = entry.Open();
                if (!string.Equals(Sha256(es), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"Content does not match (damaged): {f.Path}");
            }
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/')) continue; // directory marker
                if (e.FullName == ManifestName) continue;
                if (!IsSafeRelativePath(e.FullName)) problems.Add($"Unsafe file path in backup: {e.FullName}");
                else if (!listed.Contains(e.FullName)) problems.Add($"Unexpected file in backup: {e.FullName}");
            }
            if (!listed.Contains(DbName)) problems.Add("The backup has no database.");

            if (problems.Count == 0) CheckDatabase(zip, manifest, problems);

            if (problems.Count > 0)
                return new(BackupCompatibility.Invalid, problems, manifest.FormatVersion, manifest.SchemaVersion,
                    manifest.AppVersion, manifest.CreatedUtc, manifest.Files.Count);

            var compat = manifest.SchemaVersion < Migrations.All.Length
                ? BackupCompatibility.OlderNeedsMigration : BackupCompatibility.Current;
            return new(compat, [], manifest.FormatVersion, manifest.SchemaVersion, manifest.AppVersion,
                manifest.CreatedUtc, manifest.Files.Count);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return Invalid("This file could not be read as an OVST backup: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static void CheckDatabase(ZipArchive zip, BackupManifest manifest, List<string> problems)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ovst-validate-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            zip.GetEntry(DbName)!.ExtractToFile(temp);
            using var c = new OvstDatabase(temp).Open();
            if (Scalar(c, "PRAGMA integrity_check;") != "ok") problems.Add("The backup's database failed its integrity check.");
            else if (Scalar(c, "PRAGMA user_version;") != manifest.SchemaVersion.ToString())
                problems.Add("The backup's database version does not match its manifest.");
        }
        catch (SqliteException ex) { problems.Add("The backup's database could not be opened: " + ex.Message); }
        finally { TryDelete(temp); }
    }

    private static BackupFileEntry AddFile(ZipArchive zip, string sourcePath, string entryName)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest); // photos are already compressed
        using var input = File.OpenRead(sourcePath);
        using var output = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
            total += read;
        }
        return new BackupFileEntry(entryName, total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static void SnapshotDatabase(OvstDatabase db, string snapshotPath)
    {
        using var src = db.Open();
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshotPath, Pooling = false }.ToString());
        dst.Open();
        src.BackupDatabase(dst);
    }

    /// <summary>The live database file and OVST's scratch/trash folders are never copied as files.</summary>
    private static bool IsExcluded(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Any(p => p is ".ovst-tmp" or ".ovst-trash")) return true;
        return relativePath is DbName or DbName + "-wal" or DbName + "-shm" or DbName + "-journal";
    }

    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrEmpty(path) && !Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains(':') &&
        !path.Split('/').Any(seg => seg is ".." or "." or "");

    private static string Sha256(Stream s) => Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();

    private static string Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { /* scratch file; best effort */ }
    }
}
