using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class DataLocationServiceTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-loc-" + Guid.NewGuid().ToString("N"));
        public string Current => Path.Combine(Root, "data");
        public string SettingsDir => Path.Combine(Root, "settings");
        public string Dest => Path.Combine(Root, "newplace");
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public Guid InspectionId { get; }

        public Fixture(int photos = 2)
        {
            Directory.CreateDirectory(Current);
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Current, "ovst.db"));
            Db.Migrate();
            var site = new SiteFolderService(Db, Current).CreateSite("Church", "1 Main St");
            InspectionId = new InspectionFolderService(Db, Current).CreateInspection(site, D1);
            for (var i = 1; i <= photos; i++) Import($"p{i}.jpg", i);
            new DataLocationSettings(SettingsDir).Save(Current);
        }

        public Guid Import(string name, int seed, Action<string>? hook = null)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return new PhotoImportService(Db, Current, hook).ImportPhoto(InspectionId, path).PhotoId;
        }

        public DataLocationService Service(Action<string>? hook = null, Func<string, long?>? free = null) =>
            new(SettingsDir, hook, free);

        public string? SavedLocation => new DataLocationSettings(SettingsDir).Load();

        public static long Count(string root, string table)
        {
            using var c = new OvstDatabase(Path.Combine(root, "ovst.db")).Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        public static Action<string> CrashAt(string point) =>
            p => { if (p == point) throw new SimulatedCrashException(p); };

        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }
    }

    private static string Norm(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);

    // ---------- the move ----------

    [Fact] public void Move_CopiesEverything_ActivatesNewLocation_AndKeepsOldUntilDecided()
    {
        using var f = new Fixture();
        var photoFiles = Directory.GetFiles(Path.Combine(f.Current, "Sites"), "*.jpg", SearchOption.AllDirectories);

        var result = f.Service().MoveDataLocation(f.Current, f.Dest);

        Assert.Equal(Norm(f.Dest), result.NewRoot);
        Assert.Equal(Norm(f.Dest), f.SavedLocation);
        Assert.Equal(2, Fixture.Count(f.Dest, "photos"));
        Assert.Equal(1, Fixture.Count(f.Dest, "sites"));
        foreach (var file in photoFiles)
        {
            var copy = Path.Combine(f.Dest, Path.GetRelativePath(f.Current, file));
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(copy));
        }
        Assert.True(Directory.Exists(f.Current));            // P31: not deleted automatically
        Assert.Equal(Norm(f.Current), f.Service().PendingOldCopyDecision());
    }

    [Fact] public void Move_DoesNotChangeAnyInspectionStatus_P12()
    {
        using var f = new Fixture();
        new InspectionStore(f.Db).MarkCompleted(f.InspectionId, D1);

        f.Service().MoveDataLocation(f.Current, f.Dest);

        using var c = new OvstDatabase(Path.Combine(f.Dest, "ovst.db")).Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT status FROM inspections";
        Assert.Equal("Completed", (string)cmd.ExecuteScalar()!);
    }

    [Fact] public void KeepOldCopy_LeavesItOnDisk_AndClearsTheDecision_P31()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.MoveDataLocation(f.Current, f.Dest);

        svc.KeepOldCopy();

        Assert.True(File.Exists(Path.Combine(f.Current, "ovst.db")));
        Assert.Null(svc.PendingOldCopyDecision());
        Assert.Equal(Norm(f.Dest), f.SavedLocation);
        Assert.Equal(DataMoveRecoveryOutcome.None, f.Service().Recover().Outcome);
    }

    [Fact] public void DeleteOldCopy_RemovesOnlyTheOldCopy_P31()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.MoveDataLocation(f.Current, f.Dest);

        svc.DeleteOldCopy();

        Assert.False(Directory.Exists(f.Current));
        Assert.Equal(2, Fixture.Count(f.Dest, "photos"));
        Assert.Null(svc.PendingOldCopyDecision());
    }

    [Fact] public void DeleteOldCopy_WithNoPendingDecision_Throws()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidOperationException>(() => f.Service().DeleteOldCopy());
        Assert.True(Directory.Exists(f.Current));
    }

    [Fact] public void DeleteOldCopy_RefusesIfNewLocationIsNotActive()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.MoveDataLocation(f.Current, f.Dest);
        new DataLocationSettings(f.SettingsDir).Save(f.Current); // pretend the active location was changed back

        Assert.Throws<InvalidOperationException>(() => svc.DeleteOldCopy());
        Assert.True(Directory.Exists(f.Current));
    }

    // ---------- P30: destinations ----------

    [Fact] public void Assess_EmptyOrMissingFolder_IsUsableDirectly_P30()
    {
        using var f = new Fixture();
        Assert.Equal(DestinationStatus.UsableDirectly, f.Service().AssessDestination(f.Current, f.Dest).Status);
        Directory.CreateDirectory(f.Dest);
        Assert.Equal(DestinationStatus.UsableDirectly, f.Service().AssessDestination(f.Current, f.Dest).Status);
    }

    [Fact] public void Assess_NonEmptyFolder_IsRefused_P30()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.Dest);
        File.WriteAllText(Path.Combine(f.Dest, "something.txt"), "hi");

        Assert.Equal(DestinationStatus.NonEmpty, f.Service().AssessDestination(f.Current, f.Dest).Status);
        Assert.Throws<DestinationRefusedException>(() => f.Service().MoveDataLocation(f.Current, f.Dest));
        Assert.Equal(Norm(f.Current), f.SavedLocation);                       // nothing changed
        Assert.Equal("hi", File.ReadAllText(Path.Combine(f.Dest, "something.txt"))); // existing files untouched
        Assert.Single(Directory.GetFileSystemEntries(f.Dest));
    }

    [Fact] public void Assess_ExistingOvstDataStore_IsNeverOverwritten_P30()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.Dest);
        var other = new OvstDatabase(Path.Combine(f.Dest, "ovst.db"));
        other.Migrate();

        Assert.Equal(DestinationStatus.NonEmpty, f.Service().AssessDestination(f.Current, f.Dest).Status);
        Assert.Throws<DestinationRefusedException>(() => f.Service().MoveDataLocation(f.Current, f.Dest));
    }

    [Fact] public void Assess_SameInsideOrContainingCurrent_IsRefused()
    {
        using var f = new Fixture();
        var svc = f.Service();
        Assert.Equal(DestinationStatus.SameAsCurrent, svc.AssessDestination(f.Current, f.Current).Status);
        Assert.Equal(DestinationStatus.InsideCurrentData, svc.AssessDestination(f.Current, Path.Combine(f.Current, "Sub")).Status);
        Assert.Equal(DestinationStatus.ContainsCurrentData, svc.AssessDestination(f.Current, f.Root).Status);
    }

    [Fact] public void Assess_NotEnoughFreeSpace_IsRefused()
    {
        using var f = new Fixture();
        Assert.Equal(DestinationStatus.InsufficientSpace,
            f.Service(free: _ => 1L).AssessDestination(f.Current, f.Dest).Status);
    }

    [Fact] public void CreateOvstDataFolder_MakesANewEmptySubfolder_AndMoveWorksIntoIt_P30()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.Dest);
        File.WriteAllText(Path.Combine(f.Dest, "unrelated.txt"), "keep");

        var sub = f.Service().CreateOvstDataFolder(f.Dest);
        f.Service().MoveDataLocation(f.Current, sub);

        Assert.Equal(Path.Combine(Norm(f.Dest), "OVST Data"), sub);
        Assert.Equal(2, Fixture.Count(sub, "photos"));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(f.Dest, "unrelated.txt")));
    }

    [Fact] public void CreateOvstDataFolder_NeverOverwritesOrMergesAnExistingNonEmptyOne_P30()
    {
        using var f = new Fixture();
        var existing = Path.Combine(f.Dest, "OVST Data");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "x.txt"), "x");

        Assert.Throws<DestinationRefusedException>(() => f.Service().CreateOvstDataFolder(f.Dest));
        Assert.Single(Directory.GetFileSystemEntries(existing));
    }

    // ---------- P32: warnings and unavailable locations ----------

    [Fact] public void Warnings_FlagCloudSyncedFolders_ButDoNotBlockThem_P32()
    {
        using var f = new Fixture();
        var synced = Path.Combine(f.Root, "OneDrive", "OVST");

        var assessment = f.Service().AssessDestination(f.Current, synced);

        Assert.Contains(StorageWarning.CloudSynchronized, assessment.Warnings);
        Assert.Equal(DestinationStatus.UsableDirectly, assessment.Status); // allowed if the user chooses it
        Assert.Empty(DataLocationService.WarningsFor(f.Dest));
    }

    [Fact] public void Resolve_FirstRun_UsesTheDefault()
    {
        using var f = new Fixture();
        var emptySettings = Path.Combine(f.Root, "fresh-settings");
        var result = new DataLocationService(emptySettings).Resolve(f.Dest);

        Assert.Equal(LocationStatus.FirstRunDefault, result.Status);
        Assert.Equal(Norm(f.Dest), result.Path);
    }

    [Fact] public void Resolve_ConfiguredAndPresent_IsConfigured()
    {
        using var f = new Fixture();
        var result = f.Service().Resolve(f.Dest);
        Assert.Equal(LocationStatus.Configured, result.Status);
        Assert.Equal(Norm(f.Current), result.Path);
    }

    [Fact] public void Resolve_ConfiguredButMissing_IsUnavailable_AndCreatesNothing_P32()
    {
        using var f = new Fixture();
        Directory.Delete(f.Current, true); // e.g. drive unplugged / sync folder offline

        var result = f.Service().Resolve(f.Dest);

        Assert.Equal(LocationStatus.Unavailable, result.Status);
        Assert.False(Directory.Exists(f.Current));
        Assert.False(Directory.Exists(f.Dest)); // no replacement store anywhere
    }

    [Fact] public void Resolve_ConfiguredFolderWithoutADatabase_IsUnavailable()
    {
        using var f = new Fixture();
        File.Delete(Path.Combine(f.Current, "ovst.db"));
        Assert.Equal(LocationStatus.Unavailable, f.Service().Resolve(f.Dest).Status);
    }

    // ---------- failures and crashes ----------

    [Fact] public void Move_WhenVerificationFails_RollsBackAndChangesNothing()
    {
        using var f = new Fixture();
        // Corrupt one copied photo between copy and verification.
        Action<string> hook = p =>
        {
            if (p != "AfterCopy") return;
            var copied = Directory.GetFiles(f.Dest, "*.jpg", SearchOption.AllDirectories)[0];
            File.WriteAllBytes(copied, [1, 2, 3]);
        };

        Assert.Throws<DataMoveVerificationException>(() => f.Service(hook).MoveDataLocation(f.Current, f.Dest));

        Assert.Equal(Norm(f.Current), f.SavedLocation);
        Assert.False(Directory.Exists(f.Dest));              // the folder OVST created is removed
        Assert.Equal(2, Fixture.Count(f.Current, "photos")); // original untouched
        Assert.Null(f.Service().PendingOldCopyDecision());
        Assert.Equal(DataMoveRecoveryOutcome.None, f.Service().Recover().Outcome);
    }

    [Fact] public void Move_VerificationFailure_IntoAnExistingEmptyFolder_KeepsThatFolder()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.Dest);
        Action<string> hook = p =>
        {
            if (p == "AfterCopy") File.Delete(Directory.GetFiles(f.Dest, "*.jpg", SearchOption.AllDirectories)[0]);
        };

        Assert.Throws<DataMoveVerificationException>(() => f.Service(hook).MoveDataLocation(f.Current, f.Dest));

        Assert.True(Directory.Exists(f.Dest));
        Assert.Empty(Directory.GetFileSystemEntries(f.Dest));
    }

    [Fact] public void Move_BlockedWhileAnotherOperationIsUnfinished_TR1()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Import("c.jpg", 9, Fixture.CrashAt("AfterCopy")));

        Assert.Throws<OperationsPendingException>(() => f.Service().MoveDataLocation(f.Current, f.Dest));

        Assert.Equal(Norm(f.Current), f.SavedLocation);
        Assert.False(Directory.Exists(f.Dest));
    }

    [Theory]
    [InlineData("AfterJournal")]
    [InlineData("AfterCopy")]
    [InlineData("AfterVerify")]
    public void Crash_BeforeActivation_RecoveryRemovesPartialCopy_AndKeepsOldActive(string point)
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt(point)).MoveDataLocation(f.Current, f.Dest));

        var recovery = f.Service().Recover();

        Assert.Equal(DataMoveRecoveryOutcome.RolledBack, recovery.Outcome);
        Assert.Equal(Norm(f.Current), f.SavedLocation);
        Assert.False(Directory.Exists(f.Dest));
        Assert.Equal(2, Fixture.Count(f.Current, "photos"));
        Assert.Equal(DataMoveRecoveryOutcome.None, f.Service().Recover().Outcome); // safe to run twice
    }

    [Fact] public void Crash_AfterSettingsSaved_RecoveryTreatsNewLocationAsActive()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("AfterSettings")).MoveDataLocation(f.Current, f.Dest));

        var recovery = f.Service().Recover();

        Assert.Equal(DataMoveRecoveryOutcome.AwaitingOldCopyDecision, recovery.Outcome);
        Assert.Equal(Norm(f.Current), recovery.OldRoot);
        Assert.Equal(Norm(f.Dest), f.SavedLocation);
        Assert.Equal(2, Fixture.Count(f.Dest, "photos"));
        Assert.True(Directory.Exists(f.Current)); // nothing deleted
    }

    [Fact] public void Crash_AfterActivation_DecisionIsStillPendingAfterRestart()
    {
        using var f = new Fixture();
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("AfterActivate")).MoveDataLocation(f.Current, f.Dest));

        var recovery = f.Service().Recover();

        Assert.Equal(DataMoveRecoveryOutcome.AwaitingOldCopyDecision, recovery.Outcome);
        Assert.Equal(Norm(f.Current), f.Service().PendingOldCopyDecision());
    }

    [Fact] public void Crash_WhileDeletingOldCopy_RecoveryFinishesTheDeletion()
    {
        using var f = new Fixture();
        f.Service().MoveDataLocation(f.Current, f.Dest);
        Assert.Throws<SimulatedCrashException>(() => f.Service(Fixture.CrashAt("DuringDeleteOld")).DeleteOldCopy());
        Assert.True(Directory.Exists(f.Current));

        var recovery = f.Service().Recover();

        Assert.Equal(DataMoveRecoveryOutcome.OldCopyDeletionFinished, recovery.Outcome);
        Assert.False(Directory.Exists(f.Current));
        Assert.Equal(2, Fixture.Count(f.Dest, "photos"));
    }

    [Fact] public void SecondMove_IsRefusedUntilTheOldCopyDecisionIsMade()
    {
        using var f = new Fixture();
        var svc = f.Service();
        svc.MoveDataLocation(f.Current, f.Dest);

        Assert.Throws<InvalidOperationException>(() => svc.MoveDataLocation(f.Dest, Path.Combine(f.Root, "third")));
    }
}
