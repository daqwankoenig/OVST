namespace OVST.Infrastructure;

/// <summary>
/// Well-known OVST locations on Windows (P38, TR-5).
///
///   %LOCALAPPDATA%\OVSTApp\        program files. Owned by the installer (Velopack packId "OVSTApp"), which
///                                  replaces or removes this folder on update / uninstall. Never store data here.
///   %LOCALAPPDATA%\OVST\           OVST's own folder: settings.json and recovery journals.
///   %LOCALAPPDATA%\OVST\Data\      default Data Location (P38): local, per-user, not Documents, not cloud-synced.
///
/// Installer testing (2026-11-26) confirmed %LOCALAPPDATA%\OVST survives update, repair, uninstall and reinstall
/// when the installer uses packId "OVSTApp". The packId must therefore never be changed to "OVST".
/// </summary>
public static class OvstPaths
{
    public const string InstallerPackId = "OVSTApp";
    public const string DataFolderName = "Data";

    public static string DefaultSettingsDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OVST");

    public static string DefaultDataLocation() => Path.Combine(DefaultSettingsDir(), DataFolderName);

    /// <summary>
    /// The folder the installer owns, given the folder the program runs from. An installed copy runs from
    /// ...\OVSTApp\current\, and the installer owns all of ...\OVSTApp\. A development build owns only its own folder.
    /// </summary>
    public static string InstallRootFor(string appBaseDirectory)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appBaseDirectory));
        return string.Equals(Path.GetFileName(dir), "current", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(dir) ?? dir
            : dir;
    }

    /// <summary>True when path is folder itself or anywhere below it. "...\OVSTApp" is not inside "...\OVST".</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

public enum StartupLocationStatus
{
    /// <summary>The configured Data Location is present and ready to open.</summary>
    Ready,
    /// <summary>First run: the default Data Location was created with an empty database. No prompt (P38).</summary>
    CreatedDefault,
    /// <summary>
    /// No setting was found but the default folder already holds an OVST database (settings file lost, or a first
    /// run was interrupted). That data is used, never replaced by a new empty store.
    /// </summary>
    AdoptedExistingDefault,
    /// <summary>The configured location cannot be reached. Tell the user; never create a new store elsewhere (P32).</summary>
    Unavailable,
    /// <summary>The default folder holds files that are not an OVST data store. Nothing was touched or created.</summary>
    DefaultFolderOccupied,
    /// <summary>The data or settings location is inside the program folder the installer owns (TR-5). Not used.</summary>
    InsideAppInstallFolder,
}

public sealed record StartupLocation(StartupLocationStatus Status, string Path);

/// <summary>
/// Decides which Data Location OVST opens at startup (P38, P32, TR-5). Run AFTER DataLocationService.Recover() and
/// RestoreService.Recover(), and BEFORE opening the database and StartupRecovery.Run().
/// Only Ready, CreatedDefault and AdoptedExistingDefault may be opened; every other status must be shown to the user.
/// Calling it again is safe: a later run finds the remembered location and returns Ready.
/// </summary>
public sealed class DataLocationStartup(string settingsDir, string appInstallDir)
{
    private const string DbFileName = "ovst.db";

    public StartupLocation Prepare(string defaultLocation)
    {
        if (OvstPaths.IsSameOrInside(settingsDir, appInstallDir))
            return new(StartupLocationStatus.InsideAppInstallFolder, Path.GetFullPath(settingsDir));

        var service = new DataLocationService(settingsDir, appInstallDir: appInstallDir);
        var resolved = service.Resolve(defaultLocation);
        var path = resolved.Path;

        if (resolved.Status != LocationStatus.Unavailable && OvstPaths.IsSameOrInside(path, appInstallDir))
            return new(StartupLocationStatus.InsideAppInstallFolder, path);

        switch (resolved.Status)
        {
            case LocationStatus.Configured:
                return new(StartupLocationStatus.Ready, path);
            case LocationStatus.Unavailable:
                return new(StartupLocationStatus.Unavailable, path);
        }

        // First run (no remembered location).
        if (File.Exists(Path.Combine(path, DbFileName)))
        {
            service.RememberLocation(path);
            return new(StartupLocationStatus.AdoptedExistingDefault, path);
        }
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            return new(StartupLocationStatus.DefaultFolderOccupied, path);

        // Create the store first, remember it last: a crash in between is picked up as "adopt" next time.
        Directory.CreateDirectory(path);
        new OvstDatabase(Path.Combine(path, DbFileName)).Migrate();
        service.RememberLocation(path);
        return new(StartupLocationStatus.CreatedDefault, path);
    }
}
