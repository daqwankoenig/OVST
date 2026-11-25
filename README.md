# OVST (spike stage)

Free, open-source, local-first drone roof-inspection app. This folder is the first spike package:
solution scaffolding plus the persistence/rules spike. No UI yet.

## Build and test
    dotnet build
    dotnet test

## Layout
- `src/OVST.Domain` - pure rules (lifecycle, Automated Review status). No external dependencies.
- `src/OVST.Infrastructure` - SQLite storage and migrations (Microsoft.Data.Sqlite).
- `src/OVST.Application`, `AutomatedReview`, `Reporting`, `Desktop` - placeholders for later spikes.
- `tests/` - xUnit v3 tests, including a rule that Domain never references UI/storage/PDF/ONNX/Skia.

## Dependency notes
- PDFsharp/MigraDoc must stay on 6.2.4 (later versions are AGPL/commercial). Not added yet.
- Test package versions float within a major version for now; pin after first successful build.
