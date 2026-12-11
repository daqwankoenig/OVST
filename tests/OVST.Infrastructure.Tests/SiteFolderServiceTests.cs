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
        var marker = Path.Combine(f.SiteDir("community center"), "keep.txt");
        File.WriteAllText(marker, "site data");

        svc.RenameSite(id, "Community Center");

        Assert.Equal("Community Center", svc.GetSite(id).Name);
        Assert.Equal("Community Center", svc.GetSite(id).FolderName);
        Assert.Equal("site data", File.ReadAllText(Path.Combine(f.SiteDir("Community Center"), "keep.txt")));
        Assert.Equal("Community Center", Path.GetFileName(Assert.Single(
            Directory.EnumerateDirectories(Path.Combine(f.Root, "Sites")))));
        Assert.Equal(0, svc.PendingOperationCount());
    }

    [Fact] public void CaseOnlyRename_CrashAfterIntermediateMove_Recovers()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("church", "1 Main St");
        var marker = Path.Combine(f.SiteDir("church"), "keep.txt");
        File.WriteAllText(marker, "site data");

        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterIntermediateMove")).RenameSite(id, "Church"));

        Assert.False(Directory.Exists(f.SiteDir("church")));
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(f.Root, "Sites")));
        Assert.Equal("church", f.Service().GetSite(id).Name);
        Assert.Equal(RecoveryOutcome.RolledForward, Assert.Single(f.Service().Recover()).Outcome);
        Assert.Equal("site data", File.ReadAllText(Path.Combine(f.SiteDir("Church"), "keep.txt")));
        Assert.Equal(new SiteRecord("Church", "Church"), f.Service().GetSite(id));
    }

    [Fact] public void CaseOnlyRename_CrashAfterFinalMove_RecoveryFinalizes()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("church", "1 Main St");

        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterMove")).RenameSite(id, "Church"));

        Assert.Equal(RecoveryOutcome.Finalized, Assert.Single(f.Service().Recover()).Outcome);
        Assert.Equal(new SiteRecord("Church", "Church"), f.Service().GetSite(id));
        Assert.Equal("Church", Path.GetFileName(Assert.Single(
            Directory.EnumerateDirectories(Path.Combine(f.Root, "Sites")))));
    }

    [Fact] public void CaseOnlyRename_RecoveryWithUnexpectedOriginalFolder_PreservesBothFolders()
    {
        using var f = new Fixture();
        var id = f.Service().CreateSite("church", "1 Main St");
        Assert.Throws<SimulatedCrashException>(() =>
            f.Service(Fixture.CrashAt("AfterIntermediateMove")).RenameSite(id, "Church"));
        var unexpected = f.SiteDir("church");
        Directory.CreateDirectory(unexpected);
        File.WriteAllText(Path.Combine(unexpected, "keep.txt"), "unexpected");
        var temporary = Assert.Single(Directory.EnumerateDirectories(Path.Combine(f.Root, "Sites")),
            path => !string.Equals(Path.GetFileName(path), "church", StringComparison.Ordinal));

        Assert.Equal(RecoveryOutcome.NeedsAttention, Assert.Single(f.Service().Recover()).Outcome);
        Assert.True(File.Exists(Path.Combine(unexpected, "keep.txt")));
        Assert.True(Directory.Exists(temporary));
        Assert.Equal("church", f.Service().GetSite(id).Name);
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

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("con", "con_")]
    [InlineData("PRN", "PRN_")]
    [InlineData("AUX", "AUX_")]
    [InlineData("NUL", "NUL_")]
    [InlineData("COM1", "COM1_")]
    [InlineData("com9", "com9_")]
    [InlineData("LPT1", "LPT1_")]
    [InlineData("LPT9", "LPT9_")]
    [InlineData("NUL.txt", "NUL.txt_")]
    [InlineData("COM1.jpg", "COM1.jpg_")]
    [InlineData("CONIN$", "CONIN$_")]
    [InlineData("CONOUT$.log", "CONOUT$.log_")]
    public void ReservedWindowsDeviceNames_AreMappedToSafeFolderNames(string siteName, string expected) =>
        Assert.Equal(expected, SiteFolderService.ToFolderName(siteName));

    [Theory]
    [InlineData("COM10")]
    [InlineData("LPT0")]
    [InlineData("CONference")]
    [InlineData("NUL backup")]
    [InlineData("Community Center")]
    public void NormalFolderNames_AreNotChanged(string siteName) =>
        Assert.Equal(siteName, SiteFolderService.ToFolderName(siteName));

    [Fact] public void CreateSite_ReservedNameKeepsHumanFacingName()
    {
        using var f = new Fixture();
        var svc = f.Service();

        var id = svc.CreateSite("CON", "1 Main St");

        Assert.Equal(new SiteRecord("CON", "CON_"), svc.GetSite(id));
        Assert.True(Directory.Exists(f.SiteDir("CON_")));
    }
}
