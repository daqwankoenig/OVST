using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class FirstRunDataLocationTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-first-" + Guid.NewGuid().ToString("N"));
        public string LocalAppData => Path.Combine(Root, "Local");
        public string SettingsDir => Path.Combine(LocalAppData, "OVST");
        public string DefaultData => Path.Combine(SettingsDir, "Data");
        public string InstallDir => Path.Combine(LocalAppData, "OVSTApp");
        public string DbPath => Path.Combine(DefaultData, "ovst.db");

        public Fixture() => Directory.CreateDirectory(Path.Combine(InstallDir, "current"));

        public DataLocationStartup Startup(string? settingsDir = null) => new(settingsDir ?? SettingsDir, InstallDir);

        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }
    }

    [Fact] public void FirstRun_CreatesTheDefaultWithADatabase_AndRemembersIt_P38()
    {
        using var f = new Fixture();
        var first = f.Startup().Prepare(f.DefaultData);
        Assert.Equal(StartupLocationStatus.CreatedDefault, first.Status);
        Assert.Equal(Path.GetFullPath(f.DefaultData), first.Path);
        Assert.True(File.Exists(f.DbPath));
        Assert.Equal(Path.GetFullPath(f.DefaultData), new DataLocationSettings(f.SettingsDir).Load());

        var second = f.Startup().Prepare(f.DefaultData);
        Assert.Equal(StartupLocationStatus.Ready, second.Status);
        Assert.Equal(first.Path, second.Path);
    }

    [Fact] public void FirstRun_DefaultAlreadyHoldsOvstData_IsAdopted_NotReplaced()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.DefaultData);
        var db = new OvstDatabase(f.DbPath);
        db.Migrate();
        new SiteFolderService(db, f.DefaultData).CreateSite("Church", "1 Main St");

        var result = f.Startup().Prepare(f.DefaultData);

        Assert.Equal(StartupLocationStatus.AdoptedExistingDefault, result.Status);
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sites";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        Assert.NotNull(new DataLocationSettings(f.SettingsDir).Load());
    }

    [Fact] public void FirstRun_DefaultFolderHasOtherFiles_TouchesNothing()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.DefaultData);
        File.WriteAllText(Path.Combine(f.DefaultData, "someone-elses.txt"), "keep me");

        var result = f.Startup().Prepare(f.DefaultData);

        Assert.Equal(StartupLocationStatus.DefaultFolderOccupied, result.Status);
        Assert.False(File.Exists(f.DbPath));
        Assert.True(File.Exists(Path.Combine(f.DefaultData, "someone-elses.txt")));
        Assert.Null(new DataLocationSettings(f.SettingsDir).Load());
    }

    [Fact] public void DefaultInsideTheInstallFolder_IsRefused_AndCreatesNothing_TR5()
    {
        using var f = new Fixture();
        var bad = Path.Combine(f.InstallDir, "Data");
        var result = f.Startup().Prepare(bad);
        Assert.Equal(StartupLocationStatus.InsideAppInstallFolder, result.Status);
        Assert.False(Directory.Exists(bad));
        Assert.Null(new DataLocationSettings(f.SettingsDir).Load());
    }

    [Fact] public void SettingsFolderInsideTheInstallFolder_IsRefused_TR5()
    {
        using var f = new Fixture();
        var result = f.Startup(Path.Combine(f.InstallDir, "current", "settings")).Prepare(f.DefaultData);
        Assert.Equal(StartupLocationStatus.InsideAppInstallFolder, result.Status);
        Assert.False(Directory.Exists(f.DefaultData));
    }

    [Fact] public void RememberedLocationInsideTheInstallFolder_IsNotOpened_TR5()
    {
        using var f = new Fixture();
        var bad = Path.Combine(f.InstallDir, "Data");
        Directory.CreateDirectory(bad);
        new OvstDatabase(Path.Combine(bad, "ovst.db")).Migrate();
        new DataLocationSettings(f.SettingsDir).Save(bad);

        Assert.Equal(StartupLocationStatus.InsideAppInstallFolder, f.Startup().Prepare(f.DefaultData).Status);
    }

    [Fact] public void RememberedLocationMissing_IsUnavailable_AndNoNewStoreIsCreated_P32()
    {
        using var f = new Fixture();
        var gone = Path.Combine(f.Root, "UnpluggedDrive", "OVST Data");
        new DataLocationSettings(f.SettingsDir).Save(gone);

        var result = f.Startup().Prepare(f.DefaultData);

        Assert.Equal(StartupLocationStatus.Unavailable, result.Status);
        Assert.False(Directory.Exists(gone));
        Assert.False(Directory.Exists(f.DefaultData));
    }

    [Fact] public void ChangeDataLocation_IntoTheInstallFolder_IsRefused_TR5()
    {
        using var f = new Fixture();
        f.Startup().Prepare(f.DefaultData);
        var service = new DataLocationService(f.SettingsDir, appInstallDir: f.InstallDir);
        var assessment = service.AssessDestination(f.DefaultData, Path.Combine(f.InstallDir, "MyData"));
        Assert.Equal(DestinationStatus.InsideAppInstallFolder, assessment.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstallRoot_IsTheParentOfCurrent_OrTheFolderItself(bool installed)
    {
        using var f = new Fixture();
        var baseDir = installed ? Path.Combine(f.InstallDir, "current") + Path.DirectorySeparatorChar : f.Root;
        var expected = installed ? f.InstallDir : f.Root;
        Assert.Equal(Path.GetFullPath(expected), OvstPaths.InstallRootFor(baseDir));
    }

    [Fact] public void OvstFolder_IsNotInsideOvstApp_NorTheOtherWayRound()
    {
        using var f = new Fixture();
        Assert.False(OvstPaths.IsSameOrInside(f.SettingsDir, f.InstallDir));
        Assert.False(OvstPaths.IsSameOrInside(f.InstallDir, f.SettingsDir));
        Assert.True(OvstPaths.IsSameOrInside(Path.Combine(f.InstallDir, "current", "x"), f.InstallDir));
    }

    [Fact] public void DefaultDataLocation_IsLocalAppDataOvstData_NotDocuments_P38()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OVST", "Data");
        Assert.Equal(expected, OvstPaths.DefaultDataLocation());
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(docs)) Assert.False(OvstPaths.IsSameOrInside(OvstPaths.DefaultDataLocation(), docs));
        Assert.NotEqual("OVST", OvstPaths.InstallerPackId);
    }
}
