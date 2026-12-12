# Dependencies and licensing

OVST-owned source code is licensed under GPLv3; see [LICENSE](../LICENSE). This does not relicense third-party packages, assets, models, datasets, or documentation. They retain their own licenses and redistribution terms.

Versions below are those pinned in the repository as of this review. License identifiers were checked against the packages' published NuGet nuspec metadata or, for SQLite, the package's included license file. PASS means the stated license was verified for the named package; it is not approval of an eventual application distribution.

## Current solution and test dependencies

| Component | Version | Scope | License and evidence | Redistribution and GPLv3 notes | Status |
|---|---:|---|---|---|---|
| Microsoft.Data.Sqlite.Core | 10.0.0 | Application persistence | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/microsoft.data.sqlite.core/10.0.0/microsoft.data.sqlite.core.nuspec) | Preserve MIT notices in any distribution. The package does not itself include SQLite native binaries. No apparent GPLv3 incompatibility. | PASS |
| SQLitePCLRaw.config.e_sqlite3 | 3.0.0 | SQLite provider configuration | Apache-2.0; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/sqlitepclraw.config.e_sqlite3/3.0.0/sqlitepclraw.config.e_sqlite3.nuspec) | Preserve the Apache-2.0 license and any applicable NOTICE file. This configuration package does not itself contain the native SQLite library. No apparent GPLv3 incompatibility. | PASS |
| SourceGear.sqlite3 | 3.53.4 | Native SQLite builds | SQLite Public Domain; package nuspec points to `LICENSE.txt`, whose text identifies SQLite as public domain. | Keep the SQLite license/attribution material with any redistributed native build. No apparent GPLv3 incompatibility. Final packaged native-file and notice review remains required. | PASS |
| xunit.v3 | 3.2.1 | Tests only | Apache-2.0; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/xunit.v3/3.2.1/xunit.v3.nuspec) | Development/test dependency, not part of the application. No apparent GPLv3 incompatibility. | PASS |
| xunit.runner.visualstudio | 3.1.5 | Tests only | Apache-2.0; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/xunit.runner.visualstudio/3.1.5/xunit.runner.visualstudio.nuspec) | Development/test dependency, not part of the application. No apparent GPLv3 incompatibility. | PASS |
| Microsoft.NET.Test.Sdk | 18.0.1 | Tests only | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/microsoft.net.test.sdk/18.0.1/microsoft.net.test.sdk.nuspec) | Development/test dependency, not part of the application. Preserve MIT notices if redistributed. No apparent GPLv3 incompatibility. | PASS |

## Spike and distribution-tool dependencies

These packages are referenced by experiments under `spikes/`, which are not included in `OVST.slnx` and are not production application dependencies.

| Component | Version | Use | License and evidence | Redistribution and GPLv3 notes | Status |
|---|---:|---|---|---|---|
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent | 12.1.4 | Photo viewer spike | MIT; [Avalonia](https://api.nuget.org/v3-flatcontainer/avalonia/12.1.4/avalonia.nuspec), [Desktop](https://api.nuget.org/v3-flatcontainer/avalonia.desktop/12.1.4/avalonia.desktop.nuspec), [Fluent theme](https://api.nuget.org/v3-flatcontainer/avalonia.themes.fluent/12.1.4/avalonia.themes.fluent.nuspec) | Preserve MIT notices if redistributed. No apparent GPLv3 incompatibility. | PASS |
| PDFsharp-MigraDoc | 6.2.4 | PDF spike | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/pdfsharp-migradoc/6.2.4/pdfsharp-migradoc.nuspec) | Spike-only. Recheck the exact license and transitive dependencies before selecting a production PDF package or changing this version. No apparent GPLv3 incompatibility for this pinned package. | PASS |
| System.Drawing.Common | 10.0.0 | Photo generator and PDF spike | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/system.drawing.common/10.0.0/system.drawing.common.nuspec) | Spike-only; not a production image dependency. Preserve MIT notices if redistributed. No apparent GPLv3 incompatibility. | PASS |
| System.Security.Cryptography.Pkcs | 8.0.2 | PDF spike | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/system.security.cryptography.pkcs/8.0.2/system.security.cryptography.pkcs.nuspec) | Spike-only. The spike pins this version; preserve MIT notices if redistributed. No apparent GPLv3 incompatibility. | PASS |
| Velopack | 1.2.161 | Installer spike and its build script | MIT; [NuGet nuspec](https://api.nuget.org/v3-flatcontainer/velopack/1.2.161/velopack.nuspec) | Spike/tooling only; not an approved production installer dependency. Review the actual published installer payload and notices if selected. No apparent GPLv3 incompatibility. | PASS |

## Assets, models, and datasets

No third-party application assets, Automated Review models, or datasets are selected or tracked. The repository's ignored local `TestData/` files are generated spike outputs; the photo generator creates synthetic images without inspection data. No permission to redistribute other photos, fonts, icons, models, or datasets should be inferred from their availability online.

Do not add real inspection photographs or records, property/location data, or model/dataset material unless provenance, license, privacy implications, and redistribution rights have been established and recorded.

## Binary distribution review still required

The packages above are direct references and document the third-party material currently relevant to publication of the source repository. Product & Specification confirmed that the eventual production binary-distribution audit is a separate release gate and does not block publication of the source repository during active development.

Before distributing an application or installer, review the actual release being prepared, including the resolved transitive dependency closure, native/runtime components, installer/package contents, required licenses and NOTICE/attribution obligations, and other bundled third-party material. Any unresolved licensing or redistribution issue must block the affected binary release until resolved.

Update this file in the same change that adds or upgrades a dependency. Do not upgrade packages as part of this licensing record.
