using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class InspectionFolderServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);
    private static readonly DateOnly D2 = new(2026, 11, 24);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-insp-" + Guid.NewGuid().ToString("N"));
        public OvstDatabase Db { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
        }

        public SiteFolderService Sites() => new(Db, Root);
        public InspectionFolderService Insp(Action<string>? hook = null) => new(Db, Root, hook);
        public string Dir(string site, DateOnly d) => Path.Combine(Root, "Sites", site, d.ToString("yyyy-MM-dd"));
        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };
    }

    [Fact] public void ChangeDate_Success_RenamesFolderAndUpdatesRow()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "1 Main St");
        var svc = f.Insp();
        var i = svc.CreateInspection(site, D1);
        svc.ChangeInspectionDate(i, D2);

        Assert.False(Directory.Exists(f.Dir("Church", D1)));
        Assert.True(Directory.Exists(f.Dir("Church", D2)));
        Assert.Equal(D2, svc.GetDate(i));
        Assert.Equal(0, svc.PendingOperationCount());
    }

    [Fact] public void ChangeDate_ToDateUsedBySameSite_Refused_P1_P2()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "1 Main St");
        var svc = f.Insp();
        var a = svc.CreateInspection(site, D1);
        svc.CreateInspection(site, D2);

        Assert.Throws<DuplicateInspectionException>(() => svc.ChangeInspectionDate(a, D2));
        Assert.Equal(D1, svc.GetDate(a));
        Assert.True(Directory.Exists(f.Dir("Church", D1)));
        Assert.Equal(0, svc.PendingOperationCount());
    }

    [Fact] public void SameDateOnDifferentSite_IsFine()
    {
        using var f = new Fixture();
        var a = f.Sites().CreateSite("Church", "x");
        var b = f.Sites().CreateSite("Chapel", "y");
        var svc = f.Insp();
        svc.CreateInspection(a, D1);
        var other = svc.CreateInspection(b, D2);
        svc.ChangeInspectionDate(other, D1);
        Assert.Equal(D1, svc.GetDate(other));
    }

    [Fact] public void CreateInspection_DuplicateDate_Refused_P1()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var svc = f.Insp();
        svc.CreateInspection(site, D1);
        Assert.Throws<DuplicateInspectionException>(() => svc.CreateInspection(site, D1));
    }

    [Fact] public void ChangeDate_OnClosedInspection_Refused_P3()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var svc = f.Insp();
        var i = svc.CreateInspection(site, D1);
        new InspectionStore(f.Db).ForceStatus(i, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => svc.ChangeInspectionDate(i, D2));
        Assert.True(Directory.Exists(f.Dir("Church", D1)));
    }

    [Fact] public void CrashAfterJournal_RecoveryRollsForward()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var i = f.Insp().CreateInspection(site, D1);
        Assert.Throws<SimulatedCrashException>(() =>
            f.Insp(Fixture.CrashAt("AfterJournal")).ChangeInspectionDate(i, D2));

        Assert.True(Directory.Exists(f.Dir("Church", D1)));
        Assert.Equal(D1, f.Insp().GetDate(i));

        var result = Assert.Single(f.Insp().Recover());
        Assert.Equal(RecoveryOutcome.RolledForward, result.Outcome);
        Assert.True(Directory.Exists(f.Dir("Church", D2)));
        Assert.Equal(D2, f.Insp().GetDate(i));
        Assert.Equal(0, f.Insp().PendingOperationCount());
    }

    [Fact] public void CrashAfterMove_RecoveryFinalizes()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var i = f.Insp().CreateInspection(site, D1);
        Assert.Throws<SimulatedCrashException>(() =>
            f.Insp(Fixture.CrashAt("AfterMove")).ChangeInspectionDate(i, D2));

        Assert.True(Directory.Exists(f.Dir("Church", D2)));
        Assert.Equal(D1, f.Insp().GetDate(i)); // row not yet updated

        Assert.Equal(RecoveryOutcome.Finalized, Assert.Single(f.Insp().Recover()).Outcome);
        Assert.Equal(D2, f.Insp().GetDate(i));
        Assert.Empty(f.Insp().Recover()); // idempotent
    }

    [Fact] public void Recovery_WhenBothFoldersExist_FlagsAndKeepsData()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var i = f.Insp().CreateInspection(site, D1);
        Assert.Throws<SimulatedCrashException>(() =>
            f.Insp(Fixture.CrashAt("AfterJournal")).ChangeInspectionDate(i, D2));
        Directory.CreateDirectory(f.Dir("Church", D2));
        File.WriteAllText(Path.Combine(f.Dir("Church", D2), "keep.txt"), "user data");

        Assert.Equal(RecoveryOutcome.NeedsAttention, Assert.Single(f.Insp().Recover()).Outcome);
        Assert.True(File.Exists(Path.Combine(f.Dir("Church", D2), "keep.txt")));
        Assert.True(Directory.Exists(f.Dir("Church", D1)));
        Assert.Equal(D1, f.Insp().GetDate(i));
    }

    [Fact] public void DateChange_StillWorks_AfterSiteRename()
    {
        using var f = new Fixture();
        var sites = f.Sites();
        var site = sites.CreateSite("Church", "x");
        var svc = f.Insp();
        var i = svc.CreateInspection(site, D1);
        sites.RenameSite(site, "Chapel"); // inspection folder travels with the site folder

        Assert.True(Directory.Exists(f.Dir("Chapel", D1)));
        svc.ChangeInspectionDate(i, D2);
        Assert.True(Directory.Exists(f.Dir("Chapel", D2)));
        Assert.Equal(D2, svc.GetDate(i));
    }

    [Fact] public void ChangeDate_OnCompleted_ReopensToInProgress_P26()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var svc = f.Insp();
        var i = svc.CreateInspection(site, D1);
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(i, D1);

        svc.ChangeInspectionDate(i, D2);

        Assert.Equal(InspectionStatus.InProgress, store.GetStatus(i));
        Assert.Equal(D2, svc.GetDate(i));
        Assert.True(Directory.Exists(f.Dir("Church", D2)));
    }

    [Fact] public void ChangeDate_ToSameDate_OnCompleted_IsNotAnEdit_P26()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var svc = f.Insp();
        var i = svc.CreateInspection(site, D1);
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(i, D1);

        svc.ChangeInspectionDate(i, D1);
        Assert.Equal(InspectionStatus.Completed, store.GetStatus(i));
    }

    [Fact] public void CrashAfterMove_OnCompleted_RecoveryAlsoReopens_P26()
    {
        using var f = new Fixture();
        var site = f.Sites().CreateSite("Church", "x");
        var i = f.Insp().CreateInspection(site, D1);
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(i, D1);
        Assert.Throws<SimulatedCrashException>(() =>
            f.Insp(Fixture.CrashAt("AfterMove")).ChangeInspectionDate(i, D2));
        Assert.Equal(InspectionStatus.Completed, store.GetStatus(i)); // not yet recovered

        Assert.Single(f.Insp().Recover());
        Assert.Equal(InspectionStatus.InProgress, store.GetStatus(i));
        Assert.Equal(D2, f.Insp().GetDate(i));
    }
}
