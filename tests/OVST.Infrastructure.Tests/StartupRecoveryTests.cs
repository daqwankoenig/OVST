using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class StartupRecoveryTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);
    private static readonly DateOnly D2 = new(2026, 11, 24);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-rec-" + Guid.NewGuid().ToString("N"));
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public SiteFolderService Sites { get; }
        public InspectionFolderService Inspections { get; }
        public Guid Church { get; }
        public Guid Library { get; }
        public Guid ChurchInspection { get; }
        public Guid LibraryInspection { get; }

        public Fixture()
        {
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            Sites = new SiteFolderService(Db, Root);
            Inspections = new InspectionFolderService(Db, Root);
            Church = Sites.CreateSite("Church", "1 Main St");
            Library = Sites.CreateSite("Library", "2 Oak Ave");
            ChurchInspection = Inspections.CreateInspection(Church, D1);
            LibraryInspection = Inspections.CreateInspection(Library, D1);
        }

        public StartupRecovery Recovery() => new(Db, Root);

        public Guid Import(Guid inspection, string name, int seed, Action<string>? hook = null)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Root, hook).ImportPhoto(inspection, path).PhotoId;
        }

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

    [Fact] public void CleanStart_ReportsNothing()
    {
        using var f = new Fixture();
        var report = f.Recovery().Run();
        Assert.True(report.IsClean);
        Assert.Empty(report.Items);
    }

    [Fact] public void ResolvesSeveralKindsOfInterruptedOperations_InOneRun()
    {
        using var f = new Fixture();
        // 1. interrupted import (copy done, not yet recorded)
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.ChurchInspection, "a.jpg", 1, Fixture.CrashAt("AfterCopy")));
        // 2. interrupted Site rename
        Assert.Throws<SimulatedCrashException>(() =>
            new SiteFolderService(f.Db, f.Root, Fixture.CrashAt("AfterMove")).RenameSite(f.Library, "Public Library"));
        // 3. interrupted date change (on a different Inspection than the import, so the three are independent)
        var second = f.Inspections.CreateInspection(f.Church, D2);
        Assert.Throws<SimulatedCrashException>(() =>
            new InspectionFolderService(f.Db, f.Root, Fixture.CrashAt("AfterMove")).ChangeInspectionDate(second, new DateOnly(2026, 12, 1)));

        var report = f.Recovery().Run();

        Assert.Equal(3, report.Items.Count);
        Assert.All(report.Items, i => Assert.Equal(RecoveryAction.Completed, i.Action));
        Assert.Equal(0, report.OperationsStillPending);
        Assert.Equal(1, f.Count("photos"));
        Assert.Equal("Public Library", f.Sites.GetSite(f.Library).Name);
        Assert.Equal(new DateOnly(2026, 12, 1), f.Inspections.GetDate(second));
    }

    [Fact] public void RollsBackInterruptedDeletes_AndReportsThem()
    {
        using var f = new Fixture();
        var photo = f.Import(f.ChurchInspection, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() =>
            new PhotoDeleteService(f.Db, f.Root, Fixture.CrashAt("AfterMoveAside")).DeletePhoto(photo));

        var report = f.Recovery().Run();

        var item = Assert.Single(report.Items);
        Assert.Equal("Delete Photo", item.Operation);
        Assert.Equal(RecoveryAction.RolledBack, item.Action);
        Assert.Equal(1, f.Count("photos"));
    }

    [Fact] public void AfterRecovery_DestructiveDeletesAreAllowedAgain_TR1()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.ChurchInspection, "a.jpg", 1, Fixture.CrashAt("AfterMove")));
        Assert.Throws<OperationsPendingException>(() => new SiteDeleteService(f.Db, f.Root).DeleteSite(f.Church));

        f.Recovery().Run();
        new SiteDeleteService(f.Db, f.Root).DeleteSite(f.Church);

        Assert.Equal(1, f.Count("sites"));
    }

    [Fact] public void Ambiguous_FlagsAndPreservesEveryFile()
    {
        using var f = new Fixture();
        f.Import(f.ChurchInspection, "a.jpg", 1);
        Assert.Throws<SimulatedCrashException>(() =>
            new SiteDeleteService(f.Db, f.Root, Fixture.CrashAt("AfterMoveAside")).DeleteSite(f.Church));
        // Something recreated the original folder, so both copies now exist and OVST must not guess.
        var original = Path.Combine(f.Root, "Sites", "Church");
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original, "unknown.txt"), "keep me");

        var report = f.Recovery().Run();

        var item = Assert.Single(report.Items);
        Assert.Equal(RecoveryAction.NeedsAttention, item.Action);
        Assert.Equal(1, report.NeedsAttentionTotal);
        Assert.True(File.Exists(Path.Combine(original, "unknown.txt")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(f.Root, ".ovst-trash"))); // moved-aside copy kept
        Assert.Equal(2, f.Count("sites"));
    }

    [Fact] public void RunningTwice_SecondRunHasNothingToDo()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.ChurchInspection, "a.jpg", 1, Fixture.CrashAt("AfterCopy")));
        f.Recovery().Run();

        var second = f.Recovery().Run();

        Assert.Empty(second.Items);
        Assert.True(second.IsClean);
    }

    [Fact] public void OneFailingStep_DoesNotStopTheOthers()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import(f.ChurchInspection, "a.jpg", 1, Fixture.CrashAt("AfterCopy")));
        var steps = new List<RecoveryStep>
        {
            new("Broken step", () => throw new InvalidOperationException("boom")),
        };
        steps.AddRange(StartupRecovery.DefaultSteps(f.Db, f.Root));

        var report = new StartupRecovery(f.Db, f.Root, steps).Run();

        Assert.Contains(report.Items, i => i.Action == RecoveryAction.Failed && i.Operation == "Broken step");
        Assert.Contains(report.Items, i => i.Operation == "Import Photo" && i.Action == RecoveryAction.Completed);
        Assert.False(report.IsClean);
    }

    [Fact] public void UnrecognizedTrashFolders_AreReported_NeverDeleted()
    {
        using var f = new Fixture();
        var stray = Path.Combine(f.Root, ".ovst-trash", "not-in-any-journal");
        Directory.CreateDirectory(stray);
        File.WriteAllText(Path.Combine(stray, "x.txt"), "x");

        var report = f.Recovery().Run();

        Assert.Equal(1, report.UnrecognizedTrashFolders);
        Assert.True(File.Exists(Path.Combine(stray, "x.txt")));
    }
}
