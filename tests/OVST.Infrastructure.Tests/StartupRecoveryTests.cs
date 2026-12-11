using System.Text.Json;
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

        public void AddJournal(string id, string kind, object payload, string state = "Started")
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,$s)";
            cmd.Parameters.AddWithValue("$i", id);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(payload));
            cmd.Parameters.AddWithValue("$s", state);
            cmd.ExecuteNonQuery();
        }

        public void InterruptOperation(string state)
        {
            if (state == "Started")
                Assert.Throws<SimulatedCrashException>(() =>
                    new SiteFolderService(Db, Root, CrashAt("AfterJournal")).RenameSite(Library, "Public Library"));
            else if (state == "FileCleanup")
                Assert.Throws<SimulatedCrashException>(() =>
                    new SiteDeleteService(Db, Root, CrashAt("AfterDatabase")).DeleteSite(Library));
            else
                throw new ArgumentOutOfRangeException(nameof(state));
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
        var second = f.Inspections.CreateInspection(f.Church, D2);
        var source = Path.Combine(f.SourceDir, "a.jpg");
        var bytes = new byte[10 * 1024];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var importId = Guid.NewGuid().ToString();
        var inspectionDir = Path.Combine(f.Root, "Sites", "Church", "2026-11-23");
        Directory.CreateDirectory(Path.Combine(inspectionDir, "Photos"));
        var tempDir = Path.Combine(inspectionDir, ".ovst-tmp");
        Directory.CreateDirectory(tempDir);
        File.Copy(source, Path.Combine(tempDir, importId + ".tmp"));
        f.AddJournal(importId, "ImportPhoto", new
        {
            InspectionId = f.ChurchInspection.ToString(), PhotoId = Guid.NewGuid().ToString(),
            SiteFolder = "Church", Date = "2026-11-23", StoredName = "a.jpg", OriginalName = "a.jpg",
            Sha256 = PhotoImportService.Sha256File(source), NewStatus = "InProgress",
        });

        Directory.Move(Path.Combine(f.Root, "Sites", "Library"), Path.Combine(f.Root, "Sites", "Public Library"));
        f.AddJournal(Guid.NewGuid().ToString(), "RenameSiteFolder", new
        {
            SiteId = f.Library.ToString(), NewName = "Public Library", FromFolder = "Library", ToFolder = "Public Library",
        });

        Directory.Move(Path.Combine(f.Root, "Sites", "Church", "2026-11-24"),
            Path.Combine(f.Root, "Sites", "Church", "2026-12-01"));
        f.AddJournal(Guid.NewGuid().ToString(), "ChangeInspectionDate", new
        {
            InspectionId = second.ToString(), SiteFolder = "Church", FromDate = "2026-11-24",
            ToDate = "2026-12-01", NewStatus = "InProgress",
        });

        var report = f.Recovery().Run();

        Assert.Equal(3, report.Items.Count);
        Assert.All(report.Items, i => Assert.Equal(RecoveryAction.Completed, i.Action));
        Assert.Equal(0, report.OperationsStillPending);
        Assert.Equal(1, f.Count("photos"));
        Assert.Equal("Public Library", f.Sites.GetSite(f.Library).Name);
        Assert.Equal(new DateOnly(2026, 12, 1), f.Inspections.GetDate(second));
    }

    [Theory]
    [InlineData("Started", "Chapel")]
    [InlineData("FileCleanup", "Chapel")]
    [InlineData("Started", "CHURCH")]
    [InlineData("FileCleanup", "CHURCH")]
    public void PendingOperation_BlocksSiteRenameWithoutMutation(string state, string newName)
    {
        using var f = new Fixture();
        var original = Path.Combine(f.Root, "Sites", "Church");
        var marker = Path.Combine(original, "keep.txt");
        File.WriteAllText(marker, "evidence");
        f.InterruptOperation(state);

        Assert.Throws<OperationsPendingException>(() => f.Sites.RenameSite(f.Church, newName));

        Assert.Equal(new SiteRecord("Church", "Church"), f.Sites.GetSite(f.Church));
        Assert.Equal("evidence", File.ReadAllText(marker));
        Assert.False(Directory.Exists(Path.Combine(f.Root, "Sites", "Chapel")));
        Assert.Equal(1, f.Count("operation_journal"));
        Assert.Equal(1, JournalGuard.PendingCount(f.Db));
    }

    [Theory]
    [InlineData("Started")]
    [InlineData("FileCleanup")]
    public void PendingOperation_BlocksDateChangeWithoutMutation(string state)
    {
        using var f = new Fixture();
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(f.ChurchInspection, D1);
        var original = Path.Combine(f.Root, "Sites", "Church", "2026-11-23");
        var marker = Path.Combine(original, "keep.txt");
        File.WriteAllText(marker, "evidence");
        f.InterruptOperation(state);

        Assert.Throws<OperationsPendingException>(() => f.Inspections.ChangeInspectionDate(f.ChurchInspection, D2));

        Assert.Equal(D1, f.Inspections.GetDate(f.ChurchInspection));
        Assert.Equal(InspectionStatus.Completed, store.GetStatus(f.ChurchInspection));
        Assert.Equal("evidence", File.ReadAllText(marker));
        Assert.False(Directory.Exists(Path.Combine(f.Root, "Sites", "Church", "2026-11-24")));
        Assert.Equal(1, f.Count("operation_journal"));
        Assert.Equal(1, JournalGuard.PendingCount(f.Db));
    }

    [Theory]
    [InlineData("Started")]
    [InlineData("FileCleanup")]
    public void PendingOperation_BlocksPhotoImportWithoutMutation(string state)
    {
        using var f = new Fixture();
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(f.ChurchInspection, D1);
        var source = Path.Combine(f.SourceDir, "a.jpg");
        File.WriteAllText(source, "source evidence");
        f.InterruptOperation(state);

        Assert.Throws<OperationsPendingException>(() =>
            new PhotoImportService(f.Db, f.Root).ImportPhoto(f.ChurchInspection, source));

        var inspectionDir = Path.Combine(f.Root, "Sites", "Church", "2026-11-23");
        Assert.False(Directory.Exists(Path.Combine(inspectionDir, "Photos")));
        Assert.False(Directory.Exists(Path.Combine(inspectionDir, ".ovst-tmp")));
        Assert.Equal("source evidence", File.ReadAllText(source));
        Assert.Equal(0, f.Count("photos"));
        Assert.Equal(InspectionStatus.Completed, store.GetStatus(f.ChurchInspection));
        Assert.Equal(1, f.Count("operation_journal"));
        Assert.Equal(1, JournalGuard.PendingCount(f.Db));
    }

    [Theory]
    [InlineData("NeedsAttention")]
    [InlineData("Done")]
    [InlineData("RolledBack")]
    public void NonBlockingJournalStates_AllowAllThreeOperations(string state)
    {
        using var f = new Fixture();
        var source = Path.Combine(f.SourceDir, "a.jpg");
        File.WriteAllText(source, "source evidence");
        f.AddJournal("parked", "TestOperation", new { }, state);

        f.Sites.RenameSite(f.Church, "Chapel");
        f.Inspections.ChangeInspectionDate(f.ChurchInspection, D2);
        new PhotoImportService(f.Db, f.Root).ImportPhoto(f.ChurchInspection, source);

        Assert.Equal("Chapel", f.Sites.GetSite(f.Church).Name);
        Assert.Equal(D2, f.Inspections.GetDate(f.ChurchInspection));
        Assert.Equal(1, f.Count("photos"));
        Assert.Equal(0, JournalGuard.PendingCount(f.Db));
    }

    [Fact] public void PendingOperation_PreservesDateValidationAndNoOpPrecedence()
    {
        using var f = new Fixture();
        f.Inspections.CreateInspection(f.Church, D2);
        var store = new InspectionStore(f.Db);
        store.MarkCompleted(f.ChurchInspection, D1);
        f.InterruptOperation("Started");

        f.Inspections.ChangeInspectionDate(f.ChurchInspection, D1);
        Assert.Equal(InspectionStatus.Completed, store.GetStatus(f.ChurchInspection));
        Assert.Throws<DuplicateInspectionException>(() => f.Inspections.ChangeInspectionDate(f.ChurchInspection, D2));
        store.ForceStatus(f.ChurchInspection, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => f.Inspections.ChangeInspectionDate(f.ChurchInspection, D1));
        Assert.Equal(D1, f.Inspections.GetDate(f.ChurchInspection));
        Assert.Equal(1, f.Count("operation_journal"));
    }

    [Fact] public void PendingOperation_PreservesSiteAndPhotoValidationPrecedence()
    {
        using var f = new Fixture();
        f.InterruptOperation("Started");

        Assert.Throws<ArgumentException>(() => f.Sites.RenameSite(f.Church, " "));
        Assert.Throws<SiteNameInUseException>(() => f.Sites.RenameSite(f.Church, "Library"));
        Assert.Throws<FileNotFoundException>(() =>
            new PhotoImportService(f.Db, f.Root).ImportPhoto(f.ChurchInspection, Path.Combine(f.SourceDir, "missing.jpg")));
        Assert.Equal(new SiteRecord("Church", "Church"), f.Sites.GetSite(f.Church));
        Assert.Equal(1, f.Count("operation_journal"));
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
