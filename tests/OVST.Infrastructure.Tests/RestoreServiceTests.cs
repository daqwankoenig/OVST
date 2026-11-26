using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class RestoreServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-rs-" + Guid.NewGuid().ToString("N"));
        public string Data => Path.Combine(Root, "OVST Data");
        public string Settings => Path.Combine(Root, "settings");
        public string BackupFile => Path.Combine(Root, "backups", "t.ovstbackup");
        public OvstDatabase Db => new(Path.Combine(Data, "ovst.db"));

        public Fixture()
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Path.Combine(Root, "src"));
            Db.Migrate();
            var site = new SiteFolderService(Db, Data).CreateSite("Church", "1 Main St");
            var insp = new InspectionFolderService(Db, Data).CreateInspection(site, D1);
            Import(insp, "a.jpg", 1);
            Import(insp, "b.jpg", 2);
        }

        private void Import(Guid insp, string name, int seed)
        {
            var path = Path.Combine(Root, "src", name);
            var bytes = new byte[8 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            new PhotoImportService(Db, Data).ImportPhoto(insp, path);
        }

        public void MakeBackup() => new BackupService("t").CreateBackup(Data, BackupFile);

        /// <summary>Changes the live data after the backup so we can tell which data set is active.</summary>
        public void MarkLiveDataChanged() => Exec("UPDATE sites SET notes = 'LIVE'");

        public string SiteNotes(string dataRoot)
        {
            using var c = new OvstDatabase(Path.Combine(dataRoot, "ovst.db")).Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(notes,'') FROM sites";
            return (string)cmd.ExecuteScalar()!;
        }

        public void Exec(string sql)
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public RestoreService Service(Action<string>? hook = null) => new(Settings, hook);
        public static Action<string> CrashAt(string p) => x => { if (x == p) throw new SimulatedCrashException(x); };
        public string[] Siblings() => Directory.GetDirectories(Root).Select(Path.GetFileName).Select(n => n!).ToArray();
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    [Fact] public void Restore_ReplacesTheDataAndKeepsThePreviousDataUntilTheInspectorDecides()
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.MarkLiveDataChanged();

        var result = f.Service().Restore(f.Data, f.BackupFile, false);

        Assert.Equal("", f.SiteNotes(f.Data));                 // the backup's data is active
        Assert.NotNull(result.PreviousRoot);
        Assert.Equal("LIVE", f.SiteNotes(result.PreviousRoot!)); // P33: previous data still on disk
        Assert.Equal(result.PreviousRoot, f.Service().PendingPreviousDataDecision());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(f.Data, "Sites"), "*.jpg", SearchOption.AllDirectories).Length);
    }

    [Fact] public void KeepPreviousData_LeavesItOnDisk_AndClearsTheDecision()
    {
        using var f = new Fixture();
        f.MakeBackup();
        var result = f.Service().Restore(f.Data, f.BackupFile, false);

        f.Service().KeepPreviousData();

        Assert.True(Directory.Exists(result.PreviousRoot));
        Assert.Null(f.Service().PendingPreviousDataDecision());
    }

    [Fact] public void DeletePreviousData_RemovesOnlyThePreviousFolder()
    {
        using var f = new Fixture();
        f.MakeBackup();
        var result = f.Service().Restore(f.Data, f.BackupFile, false);

        f.Service().DeletePreviousData();

        Assert.False(Directory.Exists(result.PreviousRoot));
        Assert.True(File.Exists(Path.Combine(f.Data, "ovst.db")));
        Assert.Null(f.Service().PendingPreviousDataDecision());
    }

    [Fact] public void Restore_WithClosedInspections_RequiresAcknowledgement_P34()
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.Exec("UPDATE inspections SET status = 'Closed'");

        Assert.Equal(1, f.Service().Assess(f.Data, f.BackupFile).ClosedInspectionsReplaced);
        var ex = Assert.Throws<ClosedInspectionsNotAcknowledgedException>(() => f.Service().Restore(f.Data, f.BackupFile, false));
        Assert.Equal(1, ex.ClosedInspectionCount);
        Assert.Equal("", f.SiteNotes(f.Data)); // nothing changed

        f.Service().Restore(f.Data, f.BackupFile, true); // allowed once acknowledged (P3)
    }

    [Fact] public void Restore_RefusesInvalidBackup_AndChangesNothing()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.GetDirectoryName(f.BackupFile)!);
        File.WriteAllText(f.BackupFile, "not a backup");
        f.MarkLiveDataChanged();

        Assert.Throws<RestoreRefusedException>(() => f.Service().Restore(f.Data, f.BackupFile, false));

        Assert.Equal("LIVE", f.SiteNotes(f.Data));
     Assert.Single(f.Siblings(), n => n == "OVST Data");
        Assert.Equal(3, f.Siblings().Length); // OVST Data, src, backups only; no staging leftovers
    }

    [Fact] public void Restore_RefusesWhenOperationsArePending_TR1()
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.Exec("INSERT INTO operation_journal (id, kind, payload, state) VALUES ('x','PhotoImport','{}','Started')");

        Assert.Throws<OperationsPendingException>(() => f.Service().Restore(f.Data, f.BackupFile, false));
    }

    [Fact] public void Restore_IntoAnEmptyOrMissingFolder_WorksWithNoPreviousData()
    {
        using var f = new Fixture();
        f.MakeBackup();
        var fresh = Path.Combine(f.Root, "Fresh Data");

        var result = f.Service().Restore(fresh, f.BackupFile, false);

        Assert.Null(result.PreviousRoot);
        Assert.True(File.Exists(Path.Combine(fresh, "ovst.db")));
        Assert.Null(f.Service().PendingPreviousDataDecision());
    }

    [Fact] public void Restore_RecreatesEmptyInspectionFolders()
    {
        using var f = new Fixture();
        f.MakeBackup();
        var fresh = Path.Combine(f.Root, "Fresh Data");

        f.Service().Restore(fresh, f.BackupFile, false);

        Assert.All(Directory.GetDirectories(Path.Combine(fresh, "Sites", "Church")),
            d => Assert.True(Directory.Exists(Path.Combine(d, "Photos"))));
    }

    [Theory]
    [InlineData("MidStaging")]
    [InlineData("AfterStaging")]
    [InlineData("AfterMoveAside")]
    public void CrashBeforeTheSwapCompletes_RecoveryRestoresThePreviousData_P35(string crashPoint)
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.MarkLiveDataChanged();

        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt(crashPoint)).Restore(f.Data, f.BackupFile, false));
        var outcome = f.Service().Recover();

        Assert.Equal(RestoreRecoveryOutcome.RolledBack, outcome.Outcome);
        Assert.Equal("LIVE", f.SiteNotes(f.Data));
        Assert.Equal(new[] { "OVST Data", "backups", "src", "settings" }.Order(), f.Siblings().Order());
        Assert.Equal(RestoreRecoveryOutcome.NothingToRecover, f.Service().Recover().Outcome);
    }

    [Fact] public void CrashAfterTheSwap_RecoveryVerifiesAndAwaitsTheDecision()
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.MarkLiveDataChanged();

        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("AfterSwap")).Restore(f.Data, f.BackupFile, false));
        var outcome = f.Service().Recover();

        Assert.Equal(RestoreRecoveryOutcome.AwaitingPreviousDataDecision, outcome.Outcome);
        Assert.Equal("", f.SiteNotes(f.Data));
        Assert.Equal("LIVE", f.SiteNotes(outcome.PreviousRoot!));
    }

    [Fact] public void CrashWhileDeletingPrevious_RecoveryFinishesTheDeletion()
    {
        using var f = new Fixture();
        f.MakeBackup();
        var result = f.Service().Restore(f.Data, f.BackupFile, false);

        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("BeforeDeletePrevious")).DeletePreviousData());
        Assert.True(Directory.Exists(result.PreviousRoot)); // nothing deleted yet
        var outcome = f.Service().Recover();

        Assert.Equal(RestoreRecoveryOutcome.Completed, outcome.Outcome);
        Assert.False(Directory.Exists(result.PreviousRoot));
    }

    [Fact] public void RestoreFailingVerification_RollsBackToThePreviousData_P35()
    {
        using var f = new Fixture();
        f.MakeBackup();
        f.MarkLiveDataChanged();
        // Remove a photo that the backup's database lists, then rebuild a "valid-looking" backup is hard;
        // instead corrupt the live-active check by making the hook delete a photo right after the swap.
        var svc = f.Service(p =>
        {
            if (p == "AfterSwap")
                foreach (var file in Directory.GetFiles(Path.Combine(f.Data, "Sites"), "*.jpg", SearchOption.AllDirectories)) File.Delete(file);
        });

        Assert.Throws<IOException>(() => svc.Restore(f.Data, f.BackupFile, false));

        Assert.Equal("LIVE", f.SiteNotes(f.Data));
        Assert.Equal(new[] { "OVST Data", "backups", "src", "settings" }.Order(), f.Siblings().Order());
        Assert.Null(f.Service().PendingPreviousDataDecision());
    }

    [Fact] public void Recover_WithUnexpectedFolderState_ChangesNothing_TR1()
    {
        using var f = new Fixture();
        f.MakeBackup();
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("AfterSwap")).Restore(f.Data, f.BackupFile, false));
        // Someone removed the previous data folder by hand while the journal still says "Swapping".
        var prev = Directory.GetDirectories(f.Root).Single(d => d.Contains("(previous"));
        Directory.Delete(prev, true);
        var before = f.Siblings();

        var outcome = f.Service().Recover();

        Assert.Equal(RestoreRecoveryOutcome.NeedsAttention, outcome.Outcome);
        Assert.Equal(before.Order(), f.Siblings().Order());
        Assert.True(File.Exists(Path.Combine(f.Data, "ovst.db")));
    }
}
