# Builds one installer release of the spike. Run from C:\Dev\OVST.
#   .\spikes\InstallerSpike\build-release.ps1 -Version 1.0.0
#   .\spikes\InstallerSpike\build-release.ps1 -Version 1.1.0     (builds the update; keep the same output folder)
# One-time setup:  dotnet tool install -g vpk --version 1.2.161
param([Parameter(Mandatory=$true)][string]$Version)

$ErrorActionPreference = "Stop"
$publish = "spikes\InstallerSpike\publish\$Version"
$releases = "TestData\InstallerSpike\releases"

dotnet publish spikes\InstallerSpike\InstallerSpike.csproj -c Release --self-contained -r win-x64 -p:Version=$Version -o $publish
vpk pack --packId OVSTApp --runtime win-x64 --packVersion $Version --packDir $publish --mainExe InstallerSpike.exe --packTitle "OVST Spike" --outputDir $releases

Write-Host ""
Write-Host "Done. Files in ${releases}:"
Get-ChildItem $releases | Select-Object Name, @{n="MB";e={[math]::Round($_.Length/1MB,1)}} | Format-Table -AutoSize
