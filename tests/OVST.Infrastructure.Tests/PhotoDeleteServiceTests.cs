using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class PhotoDeleteServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-del-" + Guid.NewGuid().ToString("N"));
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

        public PhotoDeleteService Delete(Action<string>? hook = null) => new(Db, Root, hook);

        public Guid Import(string name, int seed)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Root).ImportPhoto(InspectionId, path).PhotoId;
        }

        public string PhotosDir => Path.Combine(Root, "Sites", "Church", D1.ToString("yyyy-MM-dd"), "Photos");
        public string TempDir => Path.Combine(Root, "Sites", "Church", D1.ToString("yyyy-MM-dd"), ".ovst-tmp");
        public int PhotoCount => Store.GetReviewStates(InspectionId).Count;
        public int FilesOnDisk => Directory.GetFiles(PhotosDir).Length;
        public int LeftoverTempFiles => Directory.Exists(TempDir) ? Directory.GetFiles(TempDir).Length : 0;
        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };
    }

    [Fact] public void Delete_RemovesRowAndFile_AndLeavesOthers()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        f.Import("b.jpg", 2);

        f.Delete().DeletePhoto(a);

        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(1, f.FilesOnDisk);
        Assert.Equal(0, f.LeftoverTempFiles);
    }

    [Fact] public void Delete_RemovesObservationsAndWarnings_Cascade()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        f.Store.RecordAnalysis(a, ["Possible damage"], suitabilityWarnings: 1);

        f.Delete().DeletePhoto(a);

        using var c = f.Db.Open();
        foreach (var table in new[] { "automated_observations", "image_suitability_warnings" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
            Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
    }

    [Fact] public void Delete_LastUndecidedPhoto_FlipsPartialToCompleted_P14()
    {
        using var f = new Fixture();
        var analyzed = f.Import("a.jpg", 1);
        f.Import("b.jpg", 2); // never analyzed => Partial
        f.Store.RecordAnalysis(analyzed, []);
        Assert.Equal(AutomatedReviewStatus.Partial, f.Store.GetAutomatedReviewStatus(f.InspectionId));

        var unanalyzed = UnanalyzedPhotoId(f);
        var result = f.Delete().DeletePhoto(unanalyzed);

        Assert.Equal(AutomatedReviewStatus.Completed, result.AutomatedReviewStatus);
    }

    [Fact] public void Delete_OnCompletedInspection_ReopensIt_P14()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        f.Import("b.jpg", 2);
        f.Store.MarkCompleted(f.InspectionId, D1);

        var result = f.Delete().DeletePhoto(a);

        Assert.Equal(InspectionStatus.InProgress, result.InspectionStatus);
        Assert.Equal(InspectionStatus.InProgress, f.Store.GetStatus(f.InspectionId));
    }

    [Fact] public void Delete_OnClosedInspection_Refused_AndNothingChanges()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        f.Store.ForceStatus(f.InspectionId, InspectionStatus.Closed);

        Assert.Throws<ClosedInspectionException>(() => f.Delete().DeletePhoto(a));

        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(1, f.FilesOnDisk);
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Delete_UnknownPhoto_Throws()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidOperationException>(() => f.Delete().DeletePhoto(Guid.NewGuid()));
    }

    [Fact] public void Delete_WhenFileAlreadyMissing_StillRemovesRecord()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        foreach (var file in Directory.GetFiles(f.PhotosDir)) File.Delete(file);

        f.Delete().DeletePhoto(a);

        Assert.Equal(0, f.PhotoCount);
    }

    [Fact] public void Crash_AfterJournal_RecoveryLeavesPhotoUntouched()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterJournal")).DeletePhoto(a));

        var results = f.Delete().Recover();

        Assert.Single(results);
        Assert.Equal(DeleteRecoveryOutcome.RestoredPhoto, results[0].Outcome);
        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(1, f.FilesOnDisk);
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Crash_AfterMoveAside_RecoveryPutsFileBack()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        var original = File.ReadAllBytes(Directory.GetFiles(f.PhotosDir)[0]);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeletePhoto(a));
        Assert.Equal(0, f.FilesOnDisk); // moved aside

        var results = f.Delete().Recover();

        Assert.Equal(DeleteRecoveryOutcome.RestoredPhoto, results[0].Outcome);
        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(original, File.ReadAllBytes(Directory.GetFiles(f.PhotosDir)[0]));
        Assert.Equal(0, f.LeftoverTempFiles);
    }

    [Fact] public void Crash_AfterDatabase_RecoveryFinishesCleanup()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterDatabase")).DeletePhoto(a));
        Assert.Equal(0, f.PhotoCount);
        Assert.Equal(1, f.LeftoverTempFiles);

        var results = f.Delete().Recover();

        Assert.Equal(DeleteRecoveryOutcome.Completed, results[0].Outcome);
        Assert.Equal(0, f.LeftoverTempFiles);
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Recover_IsSafeToRunTwice()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeletePhoto(a));
        f.Delete().Recover();
        Assert.Empty(f.Delete().Recover());
    }

    [Fact] public void DuplicateNamedPhotos_DeletingOneKeepsTheOther_P28()
    {
        using var f = new Fixture();
        var first = f.Import("IMG_001.jpg", 1);
        f.Import("IMG_001.jpg", 2); // stored as "IMG_001 (2).jpg"

        f.Delete().DeletePhoto(first);

        Assert.Equal("IMG_001 (2).jpg", Path.GetFileName(Directory.GetFiles(f.PhotosDir)[0]));
        Assert.Equal(1, f.PhotoCount);
    }

    [Fact] public void MultiSelectDelete_RemovesAllSelected_AndKeepsTheRest_P29()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        var b = f.Import("b.jpg", 2);
        f.Import("c.jpg", 3);

        var result = f.Delete().DeletePhotos([a, b, a]); // duplicate id in the selection is ignored

        Assert.Equal(2, result.DeletedCount);
        Assert.Empty(result.Failed);
        Assert.Equal(1, f.PhotoCount);
        Assert.Equal(1, f.FilesOnDisk);
        Assert.Equal(0, f.LeftoverTempFiles);
    }

    [Fact] public void MultiSelectDelete_OneBadId_DoesNotStopTheOthers()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);

        var result = f.Delete().DeletePhotos([Guid.NewGuid(), a]);

        Assert.Equal(1, result.DeletedCount);
        Assert.Single(result.Failed);
        Assert.Equal(0, f.PhotoCount);
    }

    [Fact] public void MultiSelectDelete_OnClosedInspection_DeletesNothing()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        var b = f.Import("b.jpg", 2);
        f.Store.ForceStatus(f.InspectionId, InspectionStatus.Closed);

        var result = f.Delete().DeletePhotos([a, b]);

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(2, result.Failed.Count);
        Assert.Equal(2, f.PhotoCount);
    }

    [Fact] public void Delete_NeverTouchesTheExternalSourcePhoto_P29()
    {
        using var f = new Fixture();
        var a = f.Import("a.jpg", 1);
        var source = Path.Combine(f.SourceDir, "a.jpg");
        var before = File.ReadAllBytes(source);

        f.Delete().DeletePhoto(a);

        Assert.True(File.Exists(source));
        Assert.Equal(before, File.ReadAllBytes(source));
    }

    private static Guid UnanalyzedPhotoId(Fixture f)
    {
        using var c = f.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE inspection_id=$i AND analyzed=0";
        cmd.Parameters.AddWithValue("$i", f.InspectionId.ToString());
        return Guid.Parse((string)cmd.ExecuteScalar()!);
    }
}
