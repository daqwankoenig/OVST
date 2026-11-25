using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class SiteFolderServiceTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-journal-" + Guid.NewGuid().ToString("N"));
        public OvstDatabase Db { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
        }

        public SiteFolderService Service(Action<string>? hook = null) => new(Db, Root, hook);
        public string SiteDir(string folder) => Path.Combine(Root, "Sites", folder);
        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };
    }

    [Fact] public void Rename_Success_MovesFolderAndUpdatesRow()
    {
        using var f = new Fixture();
        var svc = f.Service();
        var id = svc.CreateSite("Church", "1 Main St");
        svc.RenameSite(id, "Chapel");

        Assert.False(Directory.Exists(f.SiteDir("Church")));
        Assert.True(Directory.Exists(f.SiteDir("Chapel")));
        Assert.Equal(new SiteRecord("Chapel", "Chapel"), svc.GetSite(id));
        Assert.Equal(0, svc.PendingOperationCount());
    }

    [Fact] public void Rename_KeepsSameId_P2()
    {
        using var f = new Fixture();
        var svc = f.Service();
        var id = svc.CreateSite("Church", "1 Main St");
        svc.RenameSite(id, "Chapel");
        Assert.Equal("Chapel", svc.GetSite(id).Name); // same id still resolves after rename
    }

    [Fact] public void CrashAfterJournal_BeforeMove_RecoveryRollsForward()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("Church", "1 Main St");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterJournal")).RenameSite(id, "Chapel"));

        // Interrupted state: nothing moved, row unchanged, journal pending.
        Assert.True(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal("Church", f.Service().GetSite(id).Name);
        Assert.Equal(1, f.Service().PendingOperationCount());

        var results = f.Service().Recover();
        Assert.Equal(RecoveryOutcome.RolledForward, Assert.Single(results).Outcome);
        Assert.True(Directory.Exists(f.SiteDir("Chapel")));
        Assert.Equal(new SiteRecord("Chapel", "Chapel"), f.Service().GetSite(id));
        Assert.Equal(0, f.Service().PendingOperationCount());
    }

    [Fact] public void CrashAfterMove_BeforeDbUpdate_RecoveryFinalizes()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("Church", "1 Main St");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterMove")).RenameSite(id, "Chapel"));

        // Interrupted state: folder moved but the row still says Church.
        Assert.True(Directory.Exists(f.SiteDir("Chapel")));
        Assert.Equal("Church", f.Service().GetSite(id).Name);

        var results = f.Service().Recover();
        Assert.Equal(RecoveryOutcome.Finalized, Assert.Single(results).Outcome);
        Assert.Equal(new SiteRecord("Chapel", "Chapel"), f.Service().GetSite(id));
        Assert.Equal(0, f.Service().PendingOperationCount());
    }

    [Fact] public void Recover_IsIdempotent()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("Church", "1 Main St");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterMove")).RenameSite(id, "Chapel"));
        Assert.Single(f.Service().Recover());
        Assert.Empty(f.Service().Recover());
    }

    [Fact] public void Rename_RefusedWhenTargetFolderExists_NothingChanges()
    {
        using var f = new Fixture();
        var svc = f.Service();
        var id = svc.CreateSite("Church", "1 Main St");
        svc.CreateSite("Chapel", "2 Oak St");

        Assert.Throws<SiteNameInUseException>(() => svc.RenameSite(id, "Chapel"));
        Assert.True(Directory.Exists(f.SiteDir("Church")));
        Assert.Equal("Church", svc.GetSite(id).Name);
        Assert.Equal(0, svc.PendingOperationCount());
    }

    [Fact] public void Recovery_WhenBothFoldersExist_FlagsAndTouchesNothing()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("Church", "1 Main St");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterJournal")).RenameSite(id, "Chapel"));
        Directory.CreateDirectory(f.SiteDir("Chapel")); // something else created the target meanwhile
        File.WriteAllText(Path.Combine(f.SiteDir("Chapel"), "keep.txt"), "user data");

        var results = f.Service().Recover();
        Assert.Equal(RecoveryOutcome.NeedsAttention, Assert.Single(results).Outcome);
        Assert.True(Directory.Exists(f.SiteDir("Church")));
        Assert.True(File.Exists(Path.Combine(f.SiteDir("Chapel"), "keep.txt")));
        Assert.Equal("Church", f.Service().GetSite(id).Name);
        Assert.Empty(f.Service().Recover()); // flagged once, not retried forever
    }

    [Fact] public void CreateSite_DuplicateNameRefused_CaseInsensitive_P22()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.CreateSite("Community Center", "1 Main St");
        Assert.Throws<SiteNameInUseException>(() => svc.CreateSite("community center", "2 Oak St"));
        Assert.Throws<SiteNameInUseException>(() => svc.CreateSite("  COMMUNITY CENTER ", "3 Elm St"));
    }

    [Fact] public void Rename_ToCaseVariantOfAnotherSite_Refused_P22()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.CreateSite("Community Center", "1 Main St");
        var other = svc.CreateSite("Church", "2 Oak St");
        Assert.Throws<SiteNameInUseException>(() => svc.RenameSite(other, "COMMUNITY center"));
        Assert.Equal("Church", svc.GetSite(other).Name);
    }

    [Fact] public void Rename_CaseOnlyChangeOfOwnName_Allowed_P22()
    {
        using var f = new Fixture();
        var svc = f.Service();
        var id = svc.CreateSite("community center", "1 Main St");
        svc.RenameSite(id, "Community Center");
        Assert.Equal("Community Center", svc.GetSite(id).Name);
    }

    [Fact] public void DatabaseIndex_AlsoRejectsDuplicateNames_P22()
    {
        using var f = new Fixture();
        var store = new InspectionStore(f.Db);
        store.CreateSite("Church", "x");
        Assert.ThrowsAny<Exception>(() => store.CreateSite("CHURCH", "y"));
    }

    [Fact] public void FolderNames_AreMadeWindowsSafe()
    {
        Assert.Equal("A_B", SiteFolderService.ToFolderName("A/B"));
        Assert.Equal("Church", SiteFolderService.ToFolderName("  Church. "));
        Assert.Equal("Site", SiteFolderService.ToFolderName("..."));
    }
}
