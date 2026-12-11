using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class PhotoImportServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-photo-" + Guid.NewGuid().ToString("N"));
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public Guid InspectionId { get; }
        public InspectionStore Store { get; }

        public Fixture()
        {
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            var site = new SiteFolderService(Db, Root).CreateSite("Church", "1 Main St");
            InspectionId = new InspectionFolderService(Db, Root).CreateInspection(site, D1);
            Store = new InspectionStore(Db);
        }

        public PhotoImportService Import(Action<string>? hook = null) => new(Db, Root, hook);

        /// <summary>Creates a fake "photo" (random bytes, ~200 KB so a copy takes several chunks).</summary>
        public string MakePhoto(string name, int seed = 1)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[200 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public string PhotosDir => Path.Combine(Root, "Sites", "Church", D1.ToString("yyyy-MM-dd"), "Photos");
        public string TempDir => Path.Combine(Root, "Sites", "Church", D1.ToString("yyyy-MM-dd"), ".ovst-tmp");
        public int PhotoCount => Store.GetReviewStates(InspectionId).Count;
        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };
    }

    [Fact] public void Import_CopiesBytesExactly_AndLeavesSourceUntouched_P13()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");
        var before = File.ReadAllBytes(src);

        var result = f.Import().ImportPhoto(f.InspectionId, src);

        Assert.Equal(before, File.ReadAllBytes(Path.Combine(f.PhotosDir, result.StoredName)));
        Assert.Equal(before, File.ReadAllBytes(src));
        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(0, f.Import().PendingOperationCount());
        Assert.Empty(Directory.GetFiles(f.TempDir));
    }

    [Fact] public void Import_SameContentDifferentName_WarnsButBothStored_P10()
    {
        using var f = new Fixture();
        var a = f.MakePhoto("a.jpg", seed: 7);
        var b = Path.Combine(f.SourceDir, "renamed.jpg");
        File.Copy(a, b);

        Assert.False(f.Import().ImportPhoto(f.InspectionId, a).PossibleDuplicate);
        Assert.True(f.Import().ImportPhoto(f.InspectionId, b).PossibleDuplicate);
        Assert.Equal(2, f.PhotoCount);
    }

    [Fact] public void Import_SameFileNameDifferentContent_GetsUniqueStoredName()
    {
        using var f = new Fixture();
        var first = f.MakePhoto("IMG_001.jpg", seed: 1);
        var r1 = f.Import().ImportPhoto(f.InspectionId, first);
        var second = f.MakePhoto("IMG_001.jpg", seed: 2); // different content, same name
        var r2 = f.Import().ImportPhoto(f.InspectionId, second);

        Assert.Equal("IMG_001.jpg", r1.StoredName);
        Assert.Equal("IMG_001 (2).jpg", r2.StoredName);
        Assert.False(r2.PossibleDuplicate);
    }

    [Fact] public void Import_IntoClosedInspection_Refused_NothingCopied_P15()
    {
        using var f = new Fixture();
        f.Store.ForceStatus(f.InspectionId, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => f.Import().ImportPhoto(f.InspectionId, f.MakePhoto("a.jpg")));
        Assert.False(Directory.Exists(f.PhotosDir));
        Assert.Equal(0, f.PhotoCount);
    }

    [Fact] public void Import_IntoCompleted_ReopensInspection_P15()
    {
        using var f = new Fixture();
        f.Store.MarkCompleted(f.InspectionId, D1);
        var result = f.Import().ImportPhoto(f.InspectionId, f.MakePhoto("a.jpg"));
        Assert.Equal(InspectionStatus.InProgress, result.InspectionStatus);
        Assert.Equal(InspectionStatus.InProgress, f.Store.GetStatus(f.InspectionId));
    }

    [Fact] public void Import_MissingSource_Refused()
    {
        using var f = new Fixture();
        Assert.Throws<FileNotFoundException>(() => f.Import().ImportPhoto(f.InspectionId, Path.Combine(f.SourceDir, "nope.jpg")));
        Assert.Equal(0, f.Import().PendingOperationCount());
    }

    [Fact] public void CrashAfterJournal_BeforeDirectoriesCreated_RecoveryRollsBackWithoutEmptyFolders()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");

        Assert.Throws<SimulatedCrashException>(() =>
            f.Import(Fixture.CrashAt("AfterJournal")).ImportPhoto(f.InspectionId, src));

        Assert.False(Directory.Exists(f.PhotosDir));
        Assert.False(Directory.Exists(f.TempDir));
        Assert.Equal(0, f.PhotoCount);

        var r = Assert.Single(f.Import().Recover());
        Assert.Equal(ImportRecoveryOutcome.DiscardedPartialCopy, r.Outcome);
        Assert.False(Directory.Exists(f.PhotosDir));
        Assert.False(Directory.Exists(f.TempDir));
        Assert.Equal(0, f.Import().PendingOperationCount());
    }

    [Fact] public void CrashMidCopy_RecoveryDiscardsPartialCopy_ThenReimportWorks()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Import(Fixture.CrashAt("MidCopy")).ImportPhoto(f.InspectionId, src));
        Assert.Single(Directory.GetFiles(f.TempDir)); // half-written scratch file

        var r = Assert.Single(f.Import().Recover());
        Assert.Equal(ImportRecoveryOutcome.DiscardedPartialCopy, r.Outcome);
        Assert.Empty(Directory.GetFiles(f.TempDir));
        Assert.Empty(Directory.GetFiles(f.PhotosDir));
        Assert.Equal(0, f.PhotoCount);
        Assert.Equal(0, f.Import().PendingOperationCount());

        f.Import().ImportPhoto(f.InspectionId, src); // user simply imports again
        Assert.Equal(1, f.PhotoCount);
    }

    [Fact] public void CrashAfterCopy_RecoveryMovesVerifiedCopyAndFinalizes()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Import(Fixture.CrashAt("AfterCopy")).ImportPhoto(f.InspectionId, src));
        Assert.Equal(0, f.PhotoCount);

        var r = Assert.Single(f.Import().Recover());
        Assert.Equal(ImportRecoveryOutcome.Completed, r.Outcome);
        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(Path.Combine(f.PhotosDir, "a.jpg")));
        Assert.Empty(f.Import().Recover()); // idempotent
    }

    [Fact] public void CrashAfterMove_RecoveryFinalizes()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Import(Fixture.CrashAt("AfterMove")).ImportPhoto(f.InspectionId, src));
        Assert.True(File.Exists(Path.Combine(f.PhotosDir, "a.jpg")));
        Assert.Equal(0, f.PhotoCount);

        Assert.Equal(ImportRecoveryOutcome.Completed, Assert.Single(f.Import().Recover()).Outcome);
        Assert.Equal(1, f.PhotoCount);
    }

    [Fact] public void Recovery_WhenStoredFileDoesNotMatchHash_FlagsAndLeavesFileAlone()
    {
        using var f = new Fixture();
        var src = f.MakePhoto("a.jpg");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Import(Fixture.CrashAt("AfterMove")).ImportPhoto(f.InspectionId, src));
        var stored = Path.Combine(f.PhotosDir, "a.jpg");
        File.WriteAllText(stored, "something else");

        Assert.Equal(ImportRecoveryOutcome.NeedsAttention, Assert.Single(f.Import().Recover()).Outcome);
        Assert.Equal("something else", File.ReadAllText(stored));
        Assert.Equal(0, f.PhotoCount);
    }
}
