using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class SiteDeleteServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);
    private static readonly DateOnly D2 = new(2026, 11, 24);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-sdel-" + Guid.NewGuid().ToString("N"));
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public SiteFolderService Sites { get; }
        public InspectionFolderService Inspections { get; }
        public InspectionStore Store { get; }
        public Guid Church { get; }
        public Guid Inspection1 { get; }
        public Guid Inspection2 { get; }
        public Guid Library { get; }
        public Guid LibraryInspection { get; }

        public Fixture()
        {
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            Sites = new SiteFolderService(Db, Root);
            Inspections = new InspectionFolderService(Db, Root);
            Store = new InspectionStore(Db);
            Church = Sites.CreateSite("Church", "1 Main St");
            Inspection1 = Inspections.CreateInspection(Church, D1);
            Inspection2 = Inspections.CreateInspection(Church, D2);
            Library = Sites.CreateSite("Library", "2 Oak Ave");
            LibraryInspection = Inspections.CreateInspection(Library, D1);
        }

        public SiteDeleteService Delete(Action<string>? hook = null) => new(Db, Root, hook);

        public Guid Import(Guid inspection, string name, int seed, Action<string>? hook = null)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Root, hook).ImportPhoto(inspection, path).PhotoId;
        }

        public string SiteDir(string name) => Path.Combine(Root, "Sites", name);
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

    [Fact] public void Delete_RemovesSiteFolderAndAllItsData()
    {
        using var f = new Fixture();
        var photo = f.Import(f.Inspection1, "a.jpg", 1);
        f.Store.RecordAnalysis(photo, ["Possible damage"], suitabilityWarnings: 1);
        f.Import(f.Inspection2, "b.jpg", 2);

        f.Delete().DeleteSite(f.Church);

        Assert.False(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal(1, f.Count("sites"));
        Assert.Equal(1, f.Count("inspections")); // only the Library one remains
        Assert.Equal(0, f.Count("photos"));
        Assert.Equal(0, f.Count("automated_observations"));
        Assert.Equal(0, f.Count("image_suitability_warnings"));
        Assert.Equal(0, f.LeftoverTrash);
    }

    [Fact] public void Delete_IncludesClosedInspections_P3()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        f.Store.ForceStatus(f.Inspection1, InspectionStatus.Closed);

        f.Delete().DeleteSite(f.Church);

        Assert.False(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal(0, f.Count("photos"));
    }

    [Fact] public void Delete_LeavesOtherSitesUntouched()
    {
        using var f = new Fixture();
        f.Import(f.LibraryInspection, "lib.jpg", 3);

        f.Delete().DeleteSite(f.Church);

        Assert.True(Directory.Exists(f.SiteDir("Library")));
        Assert.Equal(1, f.Count("photos"));
        Assert.Single(Directory.GetFiles(Path.Combine(f.SiteDir("Library"), "2026-11-23", "Photos")));
    }

    [Fact] public void Delete_FreesTheSiteName_P22()
    {
        using var f = new Fixture();
        f.Delete().DeleteSite(f.Church);

        var again = f.Sites.CreateSite("church", "New address");

        Assert.NotEqual(f.Church, again);
    }

    [Fact] public void Delete_UnknownSite_Throws()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidOperationException>(() => f.Delete().DeleteSite(Guid.NewGuid()));
    }

    [Fact] public void Delete_WhenFolderAlreadyMissing_StillRemovesRecords()
    {
        using var f = new Fixture();
        Directory.Delete(f.SiteDir("Church"), true);

        f.Delete().DeleteSite(f.Church);

        Assert.Equal(1, f.Count("sites"));
    }

    [Fact] public void Crash_AfterJournal_RecoveryLeavesSiteUntouched()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterJournal")).DeleteSite(f.Church));

        var results = f.Delete().Recover();

        Assert.Equal(SiteDeleteRecoveryOutcome.Restored, results.Single().Outcome);
        Assert.True(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal(2, f.Count("sites"));
    }

    [Fact] public void Crash_AfterMoveAside_RecoveryPutsFolderBack()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        var photoFile = Directory.GetFiles(Path.Combine(f.SiteDir("Church"), "2026-11-23", "Photos"))[0];
        var original = File.ReadAllBytes(photoFile);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeleteSite(f.Church));
        Assert.False(Directory.Exists(f.SiteDir("Church")));

        var results = f.Delete().Recover();

        Assert.Equal(SiteDeleteRecoveryOutcome.Restored, results.Single().Outcome);
        Assert.Equal(original, File.ReadAllBytes(photoFile));
        Assert.Equal(2, f.Count("sites"));
        Assert.Equal(0, f.LeftoverTrash);
    }

    [Fact] public void Crash_AfterDatabase_RecoveryFinishesCleanup()
    {
        using var f = new Fixture();
        f.Import(f.Inspection1, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterDatabase")).DeleteSite(f.Church));
        Assert.Equal(1, f.Count("sites"));
        Assert.Equal(1, f.LeftoverTrash);

        var results = f.Delete().Recover();

        Assert.Equal(SiteDeleteRecoveryOutcome.Completed, results.Single().Outcome);
        Assert.Equal(0, f.LeftoverTrash);
        Assert.Equal(0, f.Delete().PendingOperationCount());
    }

    [Fact] public void Recover_IsSafeToRunTwice()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeleteSite(f.Church));
        f.Delete().Recover();
        Assert.Empty(f.Delete().Recover());
    }

    // ---- TR-1: interrupted operations vs destructive deletes ----

    [Fact] public void TR1_InterruptedImport_BlocksSiteDelete_UntilRecoveryRuns()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.Inspection1, "a.jpg", 1, Fixture.CrashAt("AfterCopy")));

        Assert.Throws<OperationsPendingException>(() => f.Delete().DeleteSite(f.Church));
        Assert.True(Directory.Exists(f.SiteDir("Church"))); // nothing was lost

        new PhotoImportService(f.Db, f.Root).Recover();
        f.Delete().DeleteSite(f.Church);

        Assert.False(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal(0, f.Count("photos"));
    }

    [Fact] public void TR1_InterruptedImport_BlocksInspectionDelete_UntilRecoveryRuns()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.Inspection1, "a.jpg", 1, Fixture.CrashAt("AfterMove")));
        var inspectionDelete = new InspectionDeleteService(f.Db, f.Root);

        Assert.Throws<OperationsPendingException>(() => inspectionDelete.DeleteInspection(f.Inspection1));
        Assert.True(Directory.Exists(Path.Combine(f.SiteDir("Church"), "2026-11-23")));

        new PhotoImportService(f.Db, f.Root).Recover();
        inspectionDelete.DeleteInspection(f.Inspection1);

        Assert.False(Directory.Exists(Path.Combine(f.SiteDir("Church"), "2026-11-23")));
        Assert.Equal(0, f.Count("photos")); // the recovered photo went with the Inspection
    }

    [Fact] public void TR1_InterruptedDelete_BlocksAnotherDelete_UntilRecoveryRuns()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Delete(Fixture.CrashAt("AfterMoveAside")).DeleteSite(f.Church));

        Assert.Throws<OperationsPendingException>(() => f.Delete().DeleteSite(f.Library));
        Assert.Equal(2, f.Count("sites"));

        f.Delete().Recover();
        f.Delete().DeleteSite(f.Library);
        Assert.Equal(1, f.Count("sites"));
    }
}
