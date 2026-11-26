# OVST installer spike (throwaway)

Goal: prove that a Velopack-built installer keeps the inspector's data safe through install, update, repair,
uninstall and reinstall (P12, P17), and see what the installer experience looks like unsigned.

The app only writes small marker files in four places (see the top of Program.cs). It never checks for updates on its
own; an update happens only when you run it with `--update <folder>`.

## Build two versions (from C:\Dev\OVST)
    dotnet tool install -g vpk --version 1.2.161        (once)
    .\spikes\InstallerSpike\build-release.ps1 -Version 1.0.0
    .\spikes\InstallerSpike\build-release.ps1 -Version 1.1.0

Installer: `TestData\InstallerSpike\releases\OVST-win-Setup.exe`

## Test steps (write down what you see after each)
1. **Install 1.0.0**: run Setup.exe. Note any Windows SmartScreen / "unknown publisher" warning and its exact wording.
   The app opens and lists markers A-D: all should say "not found".
2. **Run again** (Start menu, "OVST Spike"): markers A-D should say FOUND.
3. **Update to 1.1.0**: in a command window run
   `%LOCALAPPDATA%\OVSTApp\current\InstallerSpike.exe --update C:\Dev\OVST\TestData\InstallerSpike\releases`
   It restarts as 1.1.0. Which markers say FOUND?
4. **Repair**: run Setup.exe again (same or newer version). Which markers say FOUND?
5. **Uninstall**: Windows Settings > Apps > "OVST Spike" > Uninstall. Then check each folder in Explorer:
   A `%LOCALAPPDATA%\OVST\Data`, B `%LOCALAPPDATA%\OVST-Settings`, C `%APPDATA%\OVST`, D `Documents\OVST-Spike`.
   Which still exist? Does D\hooks.log still list the hook lines?
6. **Reinstall**: run Setup.exe. Which markers say FOUND?
7. Also note: Setup.exe size in MB, time to install, whether it asked any questions, and whether it needed admin rights.

Clean up afterwards: delete `Documents\OVST-Spike`, `%APPDATA%\OVST`, `%LOCALAPPDATA%\OVST-Settings`.

## Round 2 (P38 check)
Install folder is now `%LOCALAPPDATA%\OVSTApp` (packId OVSTApp). Marker A is `%LOCALAPPDATA%\OVST\Data`, the proposed default
Data Location. Goal: A must survive update, repair, uninstall and reinstall. Before building, delete `TestData\InstallerSpike`,
`spikes\InstallerSpike\publish`, and the old marker folders (see cleanup). Build 1.0.0, COPY Setup.exe to
`TestData\InstallerSpike\OVST-1.0.0-Setup.exe`, then build 1.1.0.
