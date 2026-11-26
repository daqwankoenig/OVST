using System.IO.Compression;
using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class BackupServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-bak-" + Guid.NewGuid().ToString("N"));
        public string Data => Path.Combine(Root, "data");
        public string SourceDir => Path.Combine(Root, "source");
        public string BackupFile => Path.Combine(Root, "backups", "test.ovstbackup");
        public OvstDatabase Db { get; }
        public Guid InspectionId { get; }

        public Fixture(int photos = 2)
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Data, "ovst.db"));
            Db.Migrate();
            var site = new SiteFolderService(Db, Data).CreateSite("Church", "1 Main St");
            InspectionId = new InspectionFolderService(Db, Data).CreateInspection(site, D1);
            for (var i = 1; i <= photos; i++) Import($"p{i}.jpg", i);
        }

        public Guid Import(string name, int seed, Action<string>? hook = null)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Data, hook).ImportPhoto(InspectionId, path).PhotoId;
        }

        public BackupService Service(Action<string>? hook = null) => new("1.2.3-test", hook);

        public void SetUserVersion(int v)
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {v};";
            cmd.ExecuteNonQuery();
        }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };

        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }
    }

    private static List<string> EntryNames(string zipPath)
    {
        using var z = ZipFile.OpenRead(zipPath);
        return z.Entries.Select(e => e.FullName).ToList();
    }

    [Fact] public void CreateBackup_ProducesAValidBackup_WithDatabaseManifestAndPhotos()
    {
        using var f = new Fixture();

        var result = f.Service().CreateBackup(f.Data, f.BackupFile);

        Assert.True(File.Exists(f.BackupFile));
        var names = EntryNames(f.BackupFile);
        Assert.Contains("manifest.json", names);
        Assert.Contains("ovst.db", names);
        Assert.Equal(2, names.Count(n => n.EndsWith(".jpg")));
        Assert.Equal(3, result.FileCount); // db + 2 photos

        var v = BackupService.Validate(f.BackupFile);
        Assert.Equal(BackupCompatibility.Current, v.Compatibility);
        Assert.Empty(v.Problems);
        Assert.Equal("1.2.3-test", v.AppVersion);
        Assert.Equal(SchemaInfo.LatestVersion, v.SchemaVersion);
        Assert.True(v.CanRestore);
    }

    [Fact] public void CreateBackup_PhotosInTheBackupMatchTheOriginalsByteForByte()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);

        using var zip = ZipFile.OpenRead(f.BackupFile);
        foreach (var file in Directory.GetFiles(Path.Combine(f.Data, "Sites"), "*.jpg", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(f.Data, file).Replace('\\', '/');
            using var s = zip.GetEntry(rel)!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            Assert.Equal(File.ReadAllBytes(file), ms.ToArray());
        }
    }

    [Fact] public void CreateBackup_DoesNotChangeTheData_AndSkipsScratchFolders()
    {
        using var f = new Fixture();
        var scratch = Path.Combine(f.Data, ".ovst-trash", "x");
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "leftover.txt"), "x");
        var before = Directory.GetFiles(f.Data, "*", SearchOption.AllDirectories).Length;

        f.Service().CreateBackup(f.Data, f.BackupFile);

        Assert.Equal(before, Directory.GetFiles(f.Data, "*", SearchOption.AllDirectories).Length);
        Assert.DoesNotContain(EntryNames(f.BackupFile), n => n.Contains(".ovst-trash"));
    }

    [Fact] public void CreateBackup_RefusesWhileAnOperationIsUnfinished_TR1()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import("c.jpg", 9, Fixture.CrashAt("AfterCopy")));

        Assert.Throws<OperationsPendingException>(() => f.Service().CreateBackup(f.Data, f.BackupFile));
        Assert.False(File.Exists(f.BackupFile));
    }

    [Fact] public void CreateBackup_RefusesInsideTheDataFolder_WrongExtension_OrExistingFile()
    {
        using var f = new Fixture();
        var svc = f.Service();
        Assert.Throws<InvalidOperationException>(() => svc.CreateBackup(f.Data, Path.Combine(f.Data, "inside.ovstbackup")));
        Assert.Throws<ArgumentException>(() => svc.CreateBackup(f.Data, Path.Combine(f.Root, "backup.zip")));

        svc.CreateBackup(f.Data, f.BackupFile);
        Assert.Throws<IOException>(() => svc.CreateBackup(f.Data, f.BackupFile)); // never overwrites
    }

    [Theory]
    [InlineData("AfterSnapshot")]
    [InlineData("MidBackup")]
    [InlineData("AfterWrite")]
    public void Crash_WhileBackingUp_LeavesNoBackupThatLooksReal(string point)
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt(point)).CreateBackup(f.Data, f.BackupFile));

        Assert.False(File.Exists(f.BackupFile)); // only a ".tmp" may remain, never the final name
        Assert.Equal(2, new InspectionStore(f.Db).GetReviewStates(f.InspectionId).Count); // data untouched
    }

    [Fact] public void Validate_DetectsADamagedPhoto()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);
        using (var zip = ZipFile.Open(f.BackupFile, ZipArchiveMode.Update))
        {
            var photo = zip.Entries.First(e => e.FullName.EndsWith(".jpg"));
            var name = photo.FullName;
            photo.Delete();
            var replacement = zip.CreateEntry(name);
            using var w = replacement.Open();
            w.Write(new byte[10 * 1024]); // same size, different content
        }

        var v = BackupService.Validate(f.BackupFile);

        Assert.Equal(BackupCompatibility.Invalid, v.Compatibility);
        Assert.Contains(v.Problems, p => p.Contains("damaged"));
        Assert.False(v.CanRestore);
    }

    [Fact] public void Validate_DetectsAMissingFile()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);
        using (var zip = ZipFile.Open(f.BackupFile, ZipArchiveMode.Update))
            zip.Entries.First(e => e.FullName.EndsWith(".jpg")).Delete();

        var v = BackupService.Validate(f.BackupFile);

        Assert.Equal(BackupCompatibility.Invalid, v.Compatibility);
        Assert.Contains(v.Problems, p => p.StartsWith("Missing"));
    }

    [Fact] public void Validate_RejectsUnexpectedAndUnsafeEntries()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);
        using (var zip = ZipFile.Open(f.BackupFile, ZipArchiveMode.Update))
        {
            using var w = zip.CreateEntry("../evil.txt").Open();
            w.WriteByte(1);
        }

        var v = BackupService.Validate(f.BackupFile);

        Assert.Equal(BackupCompatibility.Invalid, v.Compatibility);
        Assert.Contains(v.Problems, p => p.Contains("Unsafe"));
    }

    [Fact] public void Validate_NotABackup_IsReportedNotThrown()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.GetDirectoryName(f.BackupFile)!);
        File.WriteAllText(f.BackupFile, "this is not a zip");
        Assert.Equal(BackupCompatibility.Invalid, BackupService.Validate(f.BackupFile).Compatibility);

        var empty = Path.Combine(f.Root, "empty.ovstbackup");
        using (ZipFile.Open(empty, ZipArchiveMode.Create)) { }
        Assert.Equal(BackupCompatibility.Invalid, BackupService.Validate(empty).Compatibility);
    }

    [Fact] public void Validate_NewerSchemaOrFormat_IsRefused_P16()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);
        RewriteManifest(f.BackupFile, m => m.SchemaVersion = SchemaInfo.LatestVersion + 1);
        var v = BackupService.Validate(f.BackupFile);
        Assert.Equal(BackupCompatibility.NewerRefused, v.Compatibility);
        Assert.False(v.CanRestore);

        var second = Path.Combine(f.Root, "format.ovstbackup");
        f.Service().CreateBackup(f.Data, second);
        RewriteManifest(second, m => m.FormatVersion = BackupService.SupportedFormatVersion + 1);
        Assert.Equal(BackupCompatibility.NewerRefused, BackupService.Validate(second).Compatibility);
    }

    [Fact] public void Validate_OlderBackup_NeedsMigrationButCanBeRestored_P16()
    {
        using var f = new Fixture();
        f.Service().CreateBackup(f.Data, f.BackupFile);
        // Simulate an older database version in both the manifest and the database inside the backup.
        RewriteManifest(f.BackupFile, m => m.SchemaVersion = SchemaInfo.LatestVersion - 1,
            alsoSetDbUserVersion: SchemaInfo.LatestVersion - 1);

        var v = BackupService.Validate(f.BackupFile);

        Assert.Equal(BackupCompatibility.OlderNeedsMigration, v.Compatibility);
        Assert.True(v.CanRestore);
    }

    /// <summary>Test helper: edits the manifest (and optionally the database's version) inside a backup, keeping hashes valid.</summary>
    private static void RewriteManifest(string backupPath, Action<BackupManifest> edit, int? alsoSetDbUserVersion = null)
    {
        using var zip = ZipFile.Open(backupPath, ZipArchiveMode.Update);
        var manifestEntry = zip.GetEntry("manifest.json")!;
        BackupManifest manifest;
        using (var s = manifestEntry.Open())
            manifest = System.Text.Json.JsonSerializer.Deserialize<BackupManifest>(s)!;

        if (alsoSetDbUserVersion is { } v)
        {
            var temp = Path.Combine(Path.GetTempPath(), "ovst-rw-" + Guid.NewGuid().ToString("N") + ".db");
            zip.GetEntry("ovst.db")!.ExtractToFile(temp);
            using (var c = new OvstDatabase(temp).Open())
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = $"PRAGMA user_version = {v};";
                cmd.ExecuteNonQuery();
            }
            zip.GetEntry("ovst.db")!.Delete();
            var entry = zip.CreateEntry("ovst.db");
            using (var w = entry.Open())
            using (var r = File.OpenRead(temp))
            {
                r.CopyTo(w);
            }
            var bytes = File.ReadAllBytes(temp);
            var item = manifest.Files.First(x => x.Path == "ovst.db");
            manifest.Files.Remove(item);
            manifest.Files.Add(new BackupFileEntry("ovst.db", bytes.Length,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()));
            File.Delete(temp);
        }

        edit(manifest);
        manifestEntry.Delete();
        var newEntry = zip.CreateEntry("manifest.json");
        using var mw = newEntry.Open();
        System.Text.Json.JsonSerializer.Serialize(mw, manifest);
    }
}
