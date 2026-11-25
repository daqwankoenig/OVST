# Dependencies and licenses

Every dependency added to OVST must be recorded here with its license, why it is used, and
whether the license was verified from the package's own page or repository (not memory).
Update this file in the same commit that adds or upgrades a dependency.

OVST's own license: **not yet chosen** (project-owner decision before the repository is made public).

## Current dependencies

| Component | Version | License | Verified? | Notes |
|---|---|---|---|---|
| .NET SDK / runtime | 10.0 (LTS) | MIT | Background knowledge - verify | Supported to Nov 2028 |
| Microsoft.Data.Sqlite.Core | 10.0.0 | MIT | Background knowledge - verify | SQLite access |
| SQLitePCLRaw.config.e_sqlite3 | 3.0.0 | Apache-2.0 | Yes (package page) | Configuration only, no native code |
| SourceGear.sqlite3 | 3.53.4 | License to confirm | **Not yet** | Native SQLite build; replaces vulnerable bundled build (CVE-2025-6965). SQLite itself is public domain |
| xunit.v3 | 3.2.1 | Apache-2.0 | Yes (package page) | Tests only; not shipped |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 | Yes (package page) | Tests only; not shipped |
| Microsoft.NET.Test.Sdk | 18.0.1 | MIT | Background knowledge - verify | Tests only; not shipped |

## Planned (not yet added; approved only for spikes)

| Component | License notes |
|---|---|
| Avalonia 12 | MIT core. Do not require Avalonia paid/account-based tools for contributors |
| SkiaSharp 4.x | MIT; native FreeType is dual-licensed (use the FreeType License) |
| PDFsharp/MigraDoc | **Pin to 6.2.4 (MIT). Versions 6.5 and later are AGPL/commercial. Never upgrade without a separate licensing review.** |
| ONNX Runtime | MIT; telemetry must be disabled at startup and verified |
| Velopack | MIT (installer/update) |

## Models and datasets

None selected. No pretrained weights or datasets may be added until license, provenance and
redistribution rights are recorded here. Model files are ignored by Git by default.

## Rules
- No real inspection photos, inspection data, secrets or signing credentials in this repository.
- Test photos belong in the ignored `TestData/` folder (or are generated synthetic images).
