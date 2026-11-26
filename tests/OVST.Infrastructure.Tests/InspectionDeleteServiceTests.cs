using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class InspectionDeleteServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);
    private static readonly DateOnly D2 = new(2026, 11, 24);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-idel-" + Guid.NewGuid().ToString("N"));
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public Guid SiteId { get; }
        public Guid Inspection1 { get; }
        public Guid Inspection2 { get; }
        public InspectionStore Store { get; }

        public Fixture()
        {
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            SiteId = new SiteFolderService(Db, Root).CreateSite("Church", "1 Main St");
            var folders = new InspectionFolderService(Db, Root);
            Inspection1 = folders.CreateInspection(SiteId, D1);
            Inspection2 = folders.CreateInspection(SiteId, D2);
            Store = new InspectionStore(Db);
        }

        public InspectionDeleteService Delete(Action<string>? hook = null) => new(Db, Root, hook);

        public Guid Import(Guid inspection, string name, int seed)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Root).ImportPhoto(inspection, path).PhotoId;
        }

        public string Dir(DateOnly d) => Path.Combine(Root, "Sites", "Church", d.ToString("yyyy-MM-dd"));
        public string TrashDir => Path.Combine(Root, ".ovst-trash");
        public int LeftoverTrash => Directory.Exists(TrashDir) ? Directory.GetFileSystemEntries(TrashDir).Length : 0;

        public long Count(string table)
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };
    }

    [Fact] public void Delete_InProgress_RemovesFolderRowsAndPhotos()
    {
        using var f = new Fixture();
        var photo = f.Import(f.Inspection1, "a.jpg", 1);
        f.Store.RecordAnalysis(photo, ["Possible damage"], suitabilityWarnings: 1);

        f.Delete().DeleteInspection(f.Inspection1);

        Assert.False(Directory.Exists(f.Dir(D1)));
        Assert.Equal(0, f.Count("photos"));
        Assert.Equal(0, f.Count("automated_observations"));
        Assert.Equal(0, f.Count("image_suitability_warnings"));
        Assert.Equal(1, f.Count("inspections"));
        Assert.Equal(0, f.LeftoverTrash);
    }

    [Fact] public void Delete_Completed_IsAllowed_P11()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        f.Store.MarkCompleted(f.Inspection1, D1);

        f.Delete().DeleteInspection(f.Inspection1);

        Assert.False(Directory.Exists(f.Dir(D1)));
        Assert.Equal(1, f.Count("inspections"));
    }

    [Fact] public void Delete_Closed_Refused_AndNothingChanges_P11()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        f.Store.ForceStatus(f.Inspection1, InspectionStatus.Closed);

        Assert.Throws<ClosedInspectionException>(() => f.Delete().DeleteInspection(f.Inspection1));

        Assert.True(Directory.Exists(f.Dir(D1)));
        Assert.Equal(2, f.Count("inspections"));
        Assert.Equal(1, f.Count("photos"));
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Delete_LeavesSiteAndOtherInspectionsUntouched()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        f.Import(f.Inspection2, "b.jpg", 2);

        f.Delete().DeleteInspection(f.Inspection1);

        Assert.True(Directory.Exists(f.Dir(D2)));
        Assert.Single(Directory.GetFiles(Path.Combine(f.Dir(D2), "Photos")));
        Assert.Equal(1, f.Count("sites"));
        Assert.Equal(1, f.Count("photos"));
    }

    [Fact] public void Delete_AfterDateChange_RemovesTheRenamedFolder_P26()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        var d3 = new DateOnly(2026, 12, 1);
        new InspectionFolderService(f.Db, f.Root).ChangeInspectionDate(f.Inspection1, d3);

        f.Delete().DeleteInspection(f.Inspection1);

        Assert.False(Directory.Exists(f.Dir(d3)));
        Assert.False(Directory.Exists(f.Dir(D1)));
    }

    [Fact] public void Delete_WhenFolderAlreadyMissing_StillRemovesRecord()
    {
        using var f = new Fixture();
        Directory.Delete(f.Dir(D1), true);

        f.Delete().DeleteInspection(f.Inspection1);

        Assert.Equal(1, f.Count("inspections"));
    }

    [Fact] public void Delete_UnknownInspection_Throws()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidOperationException>(() => f.Delete().DeleteInspection(Guid.NewGuid()));
    }

    [Fact] public void Delete_SameDateCanBeRecreatedAfterwards()
    {
        using var f = new Fixture();
        f.Delete().DeleteInspection(f.Inspection1);

        var again = new InspectionFolderService(f.Db, f.Root).CreateInspection(f.SiteId, D1);

        Assert.NotEqual(f.Inspection1, again);
        Assert.True(Directory.Exists(f.Dir(D1)));
    }

    [Fact] public void Crash_AfterJournal_RecoveryLeavesInspectionUntouched()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterJournal")).DeleteInspection(f.Inspection1));

        var results = f.Delete().Recover();

        Assert.Equal(InspectionDeleteRecoveryOutcome.Restored, results.Single().Outcome);
        Assert.True(Directory.Exists(f.Dir(D1)));
        Assert.Equal(1, f.Count("photos"));
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Crash_AfterMoveAside_RecoveryPutsFolderBack()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        var photoFile = Directory.GetFiles(Path.Combine(f.Dir(D1), "Photos"))[0];
        var original = File.ReadAllBytes(photoFile);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeleteInspection(f.Inspection1));
        Assert.False(Directory.Exists(f.Dir(D1)));

        var results = f.Delete().Recover();

        Assert.Equal(InspectionDeleteRecoveryOutcome.Restored, results.Single().Outcome);
        Assert.Equal(original, File.ReadAllBytes(photoFile));
        Assert.Equal(2, f.Count("inspections"));
        Assert.Equal(0, f.LeftoverTrash);
    }

    [Fact] public void Crash_AfterDatabase_RecoveryFinishesCleanup()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterDatabase")).DeleteInspection(f.Inspection1));
        Assert.Equal(1, f.Count("inspections"));
        Assert.Equal(1, f.LeftoverTrash);

        var results = f.Delete().Recover();

        Assert.Equal(InspectionDeleteRecoveryOutcome.Completed, results.Single().Outcome);
        Assert.Equal(0, f.LeftoverTrash);
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Recover_IsSafeToRunTwice()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeleteInspection(f.Inspection1));
        f.Delete().Recover();
        Assert.Empty(f.Delete().Recover());
    }

    [Fact] public void Delete_WhenAFileIsInUse_CancelsCleanly_AndNothingIsLost()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        var photoFile = Directory.GetFiles(Path.Combine(f.Dir(D1), "Photos"))[0];

        // Windows refuses to rename a folder that contains an open file; other platforms may allow it.
        using var held = new FileStream(photoFile, FileMode.Open, FileAccess.Read, FileShare.None);
        if (!OperatingSystem.IsWindows()) return;

        Assert.Throws<IOException>(() => f.Delete().DeleteInspection(f.Inspection1));

        Assert.True(Directory.Exists(f.Dir(D1)));
        Assert.Equal(2, f.Count("inspections"));
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }
}
