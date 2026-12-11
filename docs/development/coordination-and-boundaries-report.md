# OVST Coordination and Boundaries Development Report

## Starting State

- Branch: `dev/coordination-and-boundaries`
- Starting HEAD: `8a2e154581aaeb57a1b2aba9816cadc3941196ef` (`Update overnight report after Product clarification`)
- Initial build: succeeded, 0 warnings, 0 errors
- Initial tests: 239 passed, 0 failed, 0 skipped
- Initial git status: clean

## Executive Summary

For Tasks 1-9:
- Done: Task 1 concurrency spike, Task 3 PhotoImport crash-window fix, Task 4 audit, Task 5 boundary investigation, Task 6 application use-case design, Task 7 regression pass, Task 8 security/data-integrity review, and Task 9 hygiene review.
- Investigation only: Task 2 PhotoDelete coordination and Task 1 production implementation.
- Implemented: Task 3 only.
- Deferred: atomic journal claiming and cross-process coordination beyond the SQLite spike; PhotoDelete guard integration; broader Application implementation.
- Stopped: no implementation task required stopping for a Product Decision.

## Commits

- `736ba67` - `Add operation coordination concurrency spike` - Task 1
- `4bf7a11` - `Journal photo import before managed filesystem changes` - Task 3

## Task 1 - JournalGuard Concurrency Spike

### Operation Coordination Matrix

| Operation | Guard/claim mechanism | Journal mechanism | First filesystem mutation | Recovery implementation | Lifecycle interaction |
|---|---|---|---|---|---|
| Site rename | `JournalGuard.ThrowIfOperationsPending` | `operation_journal`, `RenameSite` | directory intermediate/final move | `SiteFolderService.Recover` | Completed meaningful edit reopens |
| Inspection date change | `JournalGuard.ThrowIfOperationsPending` | `operation_journal`, `ChangeInspectionDate` | Inspection directory move | `InspectionFolderService.Recover` | Completed meaningful edit reopens |
| Photo import | `JournalGuard.ThrowIfOperationsPending` | `operation_journal`, `ImportPhoto` | managed directories then temp copy/final move | `PhotoImportService.Recover` | Completed meaningful edit reopens |
| Photo delete | none; validation/lifecycle first | `operation_journal`, `DeletePhoto` | move stored photo to `.ovst-tmp` | `PhotoDeleteService.Recover` | Completed reopens; Closed refused |
| Inspection delete | `JournalGuard.ThrowIfOperationsPending` | `operation_journal`, `DeleteInspection` | move folder to `.ovst-trash` | `InspectionDeleteService.Recover` | Closed refused |
| Site delete | `JournalGuard.ThrowIfOperationsPending` | `operation_journal`, `DeleteSite` | move folder to `.ovst-trash` | `SiteDeleteService.Recover` | Administrative; includes Closed inspections |
| Backup | `JournalGuard.ThrowIfOperationsPending` | none; snapshot | create temp snapshot/archive | validate/clean temp files | read-only |
| Restore | `JournalGuard` when prior data exists | separate restore journal | stage then swap data root | `RestoreService.Recover` | Closed replacement requires acknowledgement |
| Data Location move | `JournalGuard.ThrowIfOperationsPending` | separate move journal | copy destination; settings activation | `DataLocationService.Recover` | read-only; no Inspection lifecycle change |

### SQLite Spike Findings

Two independent database connections were tested. A transaction holding an inserted `Started` row blocks a competing immediate claim. After the first transaction commits, a second claim reliably observes the existing pending row and refuses. A busy or locked competing writer is treated conservatively as an operations-pending condition.

The result confirms that `BEGIN IMMEDIATE` can materially reduce the guard/insert race for operation-journal participants, but it is only a claim primitive: it was not added to production callers.

### Separate-Process Findings

No process mutex, single-instance service, named lock, lock file, data-root ownership mechanism, or startup process coordination was found. Two process instances therefore cannot be ruled out.

No separate-process executable spike was implemented; the existing test evidence is sufficient to establish that SQLite may coordinate independent connections sharing one writer lock, while the repository does not establish process exclusivity.

### Design Recommendation

Recommend **B: SQLite atomic claim plus application/process coordination**.

An immediate SQLite claim is appropriate for `operation_journal` participants, but it cannot cover Backup, Restore, Data Location movement, or PhotoDelete until those operations participate consistently. Named OS/process coordination would need to cover the complete data root and remain separate from the durable journal used for crash recovery.

Production implementation was deferred because it would not yet cover all relevant operations consistently and could not establish safe cross-process coordination without a broader operation-coordination design.

### Remaining Technical Risk

- The current guard/check and journal-insert sequence remains susceptible to concurrent writers.
- Cross-process exclusivity is not implemented.
- Multi-process behavior remains unsupported and unverified as application policy.

## Task 2 - PhotoDelete Coordination

`PhotoDeleteService` validates and refuses Closed inspections, derives the post-delete Inspection status, journals first, moves the managed stored original to `.ovst-tmp`, commits database deletion plus `FileCleanup`, removes the aside copy, and then marks `Done`.

Recovery:
- `Started` restores or flags the managed copy conservatively.
- `FileCleanup` removes the leftover aside copy.
- Ambiguous states preserve files and set `NeedsAttention`.

Adding only `JournalGuard.ThrowIfOperationsPending` would be mechanical in code but insufficient because it shares the same check/insert race as the other operation-journal callers. A new atomic claim would have to cover PhotoDelete and all competing mutating operations consistently.

Implementation/defer: Deferred. No blind guard call was added.

## Task 3 - PhotoImport Crash Window

Exact ordering is now:
1. Read and validate the Inspection and source file.
2. Check lifecycle and pending operations.
3. Hash and detect duplicates.
4. Build the payload and stored-name decision.
5. Insert the durable `Started` journal row.
6. Signal `AfterJournal`.
7. Create the managed Photos and temp directories.
8. Copy and verify to temp, move into place, and finalize database/journal state.

Crash after journal now leaves no new managed Photos or temp directories. If a crash occurs during copy or move, existing recovery behavior remains intact: partial temp copies are discarded, verified copies are restored/finalized, and mismatches remain flagged.

Implementation: Journal intent now precedes managed directory creation.

Regression: `CrashAfterJournal_BeforeDirectoriesCreated_RecoveryRollsBackWithoutEmptyFolders`.

## Task 4 - TR-1 Consistency Audit

The operation matrix is in Task 1. No additional broad refactor was made.

Findings:
- Operation-journal callers share the guard/insert race.
- PhotoDelete is the clearest small-scope coordination omission.
- PhotoImport's pre-journal directory window was independently corrected.
- Backup is read-only but must not overlap a mutating operation.
- Restore and Data Location use separate durable journals and must participate in the same operation coordination design.
- Ambiguous states consistently favor preservation and `NeedsAttention`.
- Closed inspection behavior remains consistent with the established lifecycle rules.

## Task 5 - InspectionStore Boundary

Public methods:
- Read: `GetStatus`, `GetReviewStates`, `GetAutomatedReviewStatus`.
- Database-only mutations: `CreateSite`, `CreateInspection`, `AddPhoto`, `MarkCompleted`, `RecordAnalysis`, `SetDecision`, `DeletePhoto`, `DeleteInspection`, `DeleteSite`.
- Test/support helper: `ForceStatus`.

Current callers are predominantly infrastructure tests and test fixtures. `PhotoDeleteService` also uses `InspectionStore.GetAutomatedReviewStatus` after a managed filesystem operation.

Future Desktop/Application code must not call the mutation methods directly because they can bypass:
- managed folder creation;
- journal/recovery protocols;
- Closed/lifecycle filesystem checks;
- TR-1 pending-operation coordination.

Recommendation:
- Keep the current public surface temporarily to avoid breaking tests and spike consumers.
- Future Application ports should expose use cases and reads, not raw `InspectionStore`.
- Move lifecycle-sensitive mutation behind Application orchestration with Infrastructure implementations that own both database and filesystem behavior.
- Preserve a narrow read/test surface; `ForceStatus` should remain explicitly test/support-only and not appear in production-facing interfaces.
- No access-modifier tightening was made because doing so would have no clear tiny restriction without a larger test/support composition.

## Task 6 - Application Use-Case Boundary

Recommended first use cases:
- `CreateSite`
- `RenameSite`
- `CreateInspection`
- `ChangeInspectionDate`
- `ImportPhotos`
- `DeletePhoto`
- `CompleteInspection`
- `RecordAutomatedReview`
- `ChangeReviewDecision`
- `CreateBackup`
- `RestoreBackup`
- `MoveDataLocation`

Recommended ports:
- `IInspectionStoreReader` for status/review facts.
- `ISiteInspectionMutation` or operation-specific ports for lifecycle/database mutations.
- `IManagedFileOperations` for Site/Inspection/photo folder orchestration.
- `IBackupArchive`, `IRestoreArchive`, and `IDataLocationStore` only where future implementations need isolation.
- `IOvstOperationCoordinator` for the eventual pending-operation protocol.

Dependency direction remains:
- Desktop -> Application -> Domain.
- Infrastructure implements Application ports and owns SQLite/filesystem packages.
- Domain/Application contain no Avalonia, SQLite, SkiaSharp, PDF, ONNX, or Velopack types.

Reads and mutations should be separate. Lifecycle rules remain Domain-owned, while Infrastructure use-case implementations coordinate persistence and recoverable filesystem changes.

Optional future MCP adapters can call Application use cases through interfaces; no MCP implementation or dependency was added.

No broader Application implementation was made. It would be speculative before production UI composition exists.

## Task 7 - Test Coverage

Added:
- Two separate-database-connection JournalGuard concurrency spike tests.
- One `AfterJournal` PhotoImport interruption test proving no Photos/temp directories remain.

Existing retained coverage continues to cover:
- separate process? no, implementation not established;
- pending-operation blocking;
- source-photo byte preservation;
- Site rename intermediate states;
- completion-date persistence;
- Automated Review Partial semantics;
- recoverable delete/import behavior.

Remaining gap:
- production atomic claim and cross-process coordination should receive deterministic tests once an implementation design is approved.

## Task 8 - Security / Data Integrity

No clear severe security finding requiring an immediate correction was demonstrated.

Positive evidence:
- Backup restore validates manifest paths and refuses rooted, colon-containing, backslash-containing, empty, dot, and dot-dot path segments.
- Restore extracts with `CreateNew` and verifies the destination remains under the staging root.
- Backup validation checks ZIP entries against the manifest, file sizes, SHA-256 hashes, duplicate entries, unexpected entries, and SQLite integrity.
- Data Location deletion verifies the new location is active, locations do not overlap, and the target is an OVST store.
- Photo deletion removes only the OVST managed copy; external source photographs remain untouched.
- TR-1 recovery states favor preserving evidence and flagging ambiguity.

Deferred technical concern:
- Cross-process operation coordination remains a data-integrity risk, but it is architectural rather than an immediately exploitable local vulnerability.

## Task 9 - Dependency / Repository Hygiene

- `.gitignore` covers SQLite files, backups, photos, credentials, signing materials, real data folders, and machine-learning assets.
- No matching real databases, credentials, `.ovstbackup` files, test photos, model assets, or inspection-data folders are tracked.
- Build artifacts, bin/obj, package outputs, and installer releases are ignored.
- Current dependency versions were not upgraded.
- PDFsharp/MigraDoc remains documented as pinned to 6.2.4; no PDFsharp upgrade was made.
- PDF supporting-package mitigation guidance remains confined to the documentation/spike comments.
- The OVST project license remains undecided and no license file was added.
- No model or dataset assets were added.

## Product Decisions Needed

None.

## Technical Risks

- JournalGuard check/insert atomicity remains unresolved for production callers.
- Process exclusivity remains undefined.
- PhotoDelete does not participate in `JournalGuard`.
- Backup, Restore, and Data Location use mechanisms outside the operation_journal claim and need a unified coordination design.
- InspectionStore remains a spike-level mutation API that future production callers could misuse.

## Technical Debt

- Placeholder Application and Desktop composition.
- Spike-level `InspectionStore` direct mutations.
- No approved cross-process operation coordinator.
- Separate Restore/Data Location journals require integration with a common operation protocol.

## Final Validation

- Final source build: succeeded, 0 warnings, 0 errors.
- Final tests: 242 passed, 0 failed, 0 skipped.
- `git diff --check`: passed.
- Working tree was clean after both committed implementation changes.
- Report commit is pending and will be made separately after final source validation.

## Files Changed

### Task 1
- `tests/OVST.Infrastructure.Tests/JournalGuardTests.cs`

### Task 3
- `src/OVST.Infrastructure/PhotoImportService.cs`
- `tests/OVST.Infrastructure.Tests/PhotoImportServiceTests.cs`

## Recommended Next Development Tasks

1. Approve and implement a complete cross-operation and cross-process coordination design, including Backup, Restore, Data Location, and PhotoDelete.
2. Retrofit operation-journal participants onto an atomic claim mechanism only after that complete design is established.
3. Add a small guarded PhotoDelete integration test and implementation in the approved design.
4. Introduce the first genuine Application use-case interfaces and move Desktop from direct Infrastructure orchestration.
5. Tighten or separate `InspectionStore` mutation/read surfaces after Application ports exist.
