# Development notes

## Requirements
- .NET 10 SDK, Git, VS Code with C# Dev Kit. No account is needed for any required tool.

## Build and test
    dotnet build
    dotnet test

## Commit habits
- Commit at each working milestone (tests passing), not in one big batch.
- Message style: short imperative summary, then optional detail.
  Examples: "Add Inspection Date change with journaled recovery", "Pin PDFsharp to 6.2.4".
- Before committing: `git status`, confirm no photos, databases, models or credentials are staged.
- Dependency changes: update docs/DEPENDENCIES.md in the same commit.

## Branches
- `main` always builds and passes tests. Larger spikes may use a short-lived branch such as `spike/photo-gallery`.
