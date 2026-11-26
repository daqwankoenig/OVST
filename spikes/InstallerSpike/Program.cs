// OVST installer spike. It writes small marker files in four places, so that after install / update / repair /
// uninstall / reinstall we can see exactly which locations survive. See README.md for the test steps.
//
//   A  %LOCALAPPDATA%\OVST\                 <- where OVST's settings.json lives TODAY. Velopack installs to
//                                              %LOCALAPPDATA%\{packId}, and we pack with packId "OVST" on purpose,
//                                              so this tests the collision directly.
//   B  %LOCALAPPDATA%\OVST-Settings\        <- same idea, different folder name (no collision)
//   C  %APPDATA%\OVST\                      <- roaming app data
//   D  Documents\OVST-Spike\                <- a user-visible folder (also gets hooks.log)
//
// Nothing here checks for updates by itself. An update only happens when you run:  InstallerSpike.exe --update <folder>

using Velopack;

var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OVST-Spike");
var hooksLog = Path.Combine(docs, "hooks.log");

static void Log(string file, string text)
{
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
}

// Must run first. Velopack uses this to run install/update/uninstall steps and then exit.
VelopackApp.Build()
    .OnAfterInstallFastCallback(v => Log(hooksLog, $"hook: after install, version {v}"))
    .OnAfterUpdateFastCallback(v => Log(hooksLog, $"hook: after update, version {v}"))
    .OnBeforeUninstallFastCallback(v => Log(hooksLog, $"hook: before uninstall, version {v}"))
    .Run();

var versionAttr = typeof(Program).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault();
var appVersion = (versionAttr?.InformationalVersion ?? "unknown").Split('+')[0];

if (args.Length >= 2 && args[0] == "--update")
{
    Console.WriteLine($"Checking {args[1]} for a newer version (explicit request)...");
    var mgr = new UpdateManager(args[1]);
    Console.WriteLine($"Installed by Velopack: {mgr.IsInstalled}, current version: {mgr.CurrentVersion}");
    var update = await mgr.CheckForUpdatesAsync();
    if (update is null) { Console.WriteLine("No newer version found."); }
    else
    {
        Console.WriteLine($"Found {update.TargetFullRelease.Version}; downloading...");
        await mgr.DownloadUpdatesAsync(update);
        Log(hooksLog, $"update requested: {mgr.CurrentVersion} -> {update.TargetFullRelease.Version}");
        mgr.ApplyUpdatesAndRestart(update);
        return;
    }
}

var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var markers = new (string Label, string Path)[]
{
    ("A  LocalAppData\\OVST\\Data   (P38 default; install folder is now OVSTApp)", Path.Combine(local, "OVST", "Data", "spike-marker.txt")),
    ("B  LocalAppData\\OVST-Settings", Path.Combine(local, "OVST-Settings", "spike-marker.txt")),
    ("C  AppData (roaming)\\OVST", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OVST", "spike-marker.txt")),
    ("D  Documents\\OVST-Spike", Path.Combine(docs, "spike-marker.txt")),
};

Console.WriteLine($"OVST installer spike, version {appVersion}");
Console.WriteLine($"Running from: {AppContext.BaseDirectory}");
Console.WriteLine();
foreach (var (label, path) in markers)
{
    var existed = File.Exists(path);
    var runs = existed ? File.ReadAllLines(path).Length : 0;
    Console.WriteLine(label);
    Console.WriteLine($"   {(existed ? $"FOUND from an earlier run ({runs} earlier line(s))" : "not found (this is the first write here)")}");
    Log(path, $"run by version {appVersion}");
}
Console.WriteLine();
Console.WriteLine($"Hook log: {(File.Exists(hooksLog) ? hooksLog : "(none yet)")}");
Console.WriteLine("Press Enter to close.");
Console.ReadLine();
