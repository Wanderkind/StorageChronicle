# StorageChronicle repair: implementation and verification map (preview.8 → v0.2.0)

This maps every task in [the repair plan](superpowers/plans/2026-12-12-storagechronicle-repair.md) to its implementation and evidence. **Verified** means an automated check in this repository passed on the final commit. **Partial** means part of the acceptance needs an environment that was not available (a disposable VM, other display scaling, a removable disk). **Not verified** means no evidence was produced. All evidence uses invented fixtures; no live engine, profile, registry schedule or scheduled task was used.

Final gate: `verify-release-candidate.ps1 -UiTests` on `e495f19`: 226/226 unit tests, warnings-as-errors build, and the lifecycle, end-to-end, scheduling, layout, snapshot manager, enrolled drive, dashboard and close-during-run suites all passed. A local `0.2.0` package built from that commit passed `Test-PackageVersion.ps1`; it was not installed or published.

Test entry points: `dotnet test StorageChronicle.slnx` (unit and isolated-engine tests) and the harnesses in `scripts/tests/` (see README). `scripts/verify-release-candidate.ps1 -UiTests` runs all of them for one commit.

## 0. Baseline

| Item | Status | Evidence |
|---|---|---|
| Baseline build and tests | Verified | Release build 0 warnings; 102/102 tests at `869787e` (.NET SDK 10.0.403) |
| Schema and settings versions in synthetic fixtures; before/after fingerprints | Verified | `DriveProfileMigrationTests` (file hashes, registry snapshot, effective settings), `SnapshotMaintenanceTests` (row counts, integrity), legacy schema fixture |
| Characterize gates, deferrals, cooldowns, defaults | Partial | Bands and timing: `SchedulingPolicyTests`, `Test-JanitorScheduling.ps1`. Cooldown and power/idle guards were kept unchanged but are not exercised by a test (the system engine runs its main body on load, so it cannot be dot-sourced) |
| Isolated UI harness with stub engine | Verified | `New-JanitorSandbox.ps1`, `Test-JanitorLayout.ps1` (refuses the live engine/profile; records bounds, enabled and focus state) |

## A. preview.8

| Task | Status | Implementation | Evidence |
|---|---|---|---|
| A1 layout and header | Partial | `DiskJanitorTab.xaml` (fixed header and action bar, scrolling settings, splitter, review pane, review-only toggle), `MainWindow` subtitle | `Test-JanitorLayout.ps1`: review list 165 DIP at 1120×760, 384 maximized, on screen at 850×600; buttons on screen; Korean long paths with 500 and 2,000 entries; selection kept across drive tabs. Only 100% scaling was available |
| A2 reviewed plans | Verified | `CleanupPlan.cs`, `CleanupPlanValidator.cs`, `CleanupEngine.ps1`, engine `-PlanDirectory`/`-ExecutePlan` | `CleanupPlanTests` (the five named tests), `Test-JanitorLifecycle.ps1` (replaced, changed, locked, moved, hard-linked and junctioned files never deleted), `Test-JanitorEndToEnd.ps1` (A/B/C scenario, replay, unknown selection, Busy lock, legacy refusal) |
| A3 stop modes | Verified | `CleanupPolicy.cs`, executor, mode bar and confirmation | `CleanupPolicyTests` (regression pin, equality, one byte short, large last file, negative delta, external frees, empty selection, localized input), lifecycle stop-mode checks |
| A4 progress, cancel, close, outcomes | Partial | streaming `DiskJanitorProcess`, `CleanupCoordinator`, run records, `Window_Closing` | `CleanupLifecycleTests`, lifecycle (cancel collision, deadlines after 0 and 2 files, records, interrupted, owner gone), `Test-CloseDuringRunUi.ps1`. Power loss was not simulated in a VM |
| A5 versions | Verified | `ReleaseVersion`, `Get-ReleaseVersion.ps1`, `build-preview-package.ps1`, engine manifest | `ReleaseVersionTests`, `Test-PackageVersion.ps1` on a published package |

## B. preview.9

| Task | Status | Implementation | Evidence |
|---|---|---|---|
| B1 structured review | Verified | `CleanupReview.cs`, `CleanupPreviewViewModel.cs`, `CleanupPreviewControl` | `CleanupSelectionTests` (duplicates, skipped, unknown allocation, filter/sort, 20,000 entries); 20,000-file review scrolls to the end in 0.41 s |
| B2 snapshot manager and retention | Verified | `SqliteSnapshotRepository.Maintenance.cs`, `SnapshotManagerControl` | `SnapshotMaintenanceTests` (protection, competing edits, duplicates, empty DB, multiple roots, cutoff equality, rollback, legacy migration twice, `foreign_key_check`, `integrity_check`), `Test-SnapshotManagerUi.ps1` |
| B3 cache pruning and compaction | Partial | cache plans, storage report, verified backup, `VACUUM` | regeneration, busy reader, low space, restored backup, integrity. A real disk-full during `VACUUM` was not simulated |

## C. preview.10

| Task | Status | Implementation | Evidence |
|---|---|---|---|
| C1 drive profiles | Partial | `DriveProfile.cs`, `DriveProfileMigration.cs`, Add drive, enrolled tabs, engine `Resolve-ExtraDrive` | `DriveProfileMigrationTests` (preview.7 profile, clean, older, corrupt, interrupted, repeat, rollback, no letter inheritance, unsupported types), e2e (disconnected drive paused), lifecycle (letter move remap), `Test-EnrolledDriveUi.ps1`. No removable disk was available, so enrollment and unplugging of a real external volume were not exercised |
| C2 rules, scheduling, execution | Partial | `CleanupRule.cs`, pattern groups (plan v4), shared drive module, dispatcher and launcher for every drive | `CleanupRuleTests` (pattern language, depth, age, legacy-rule non-equivalence), `SchedulingPolicyTests`, `Test-JanitorScheduling.ps1` (launcher compiled as installed, four on/off combinations plus a disconnected drive, own checkpoints only, no catch-up), lifecycle pattern checks. Task registration and duplicate-task checks need a VM |

## D. v0.2.0

| Task | Status | Implementation | Evidence |
|---|---|---|---|
| D1 dashboard | Verified | `DashboardSummary.cs`, `SqliteSnapshotRepository.Dashboard.cs`, `DashboardControl`, `DashboardViewModel.cs` | `DashboardTests` (two volumes, irregular times, missing reading, comparable pair, unrelated root, stale preview, empty, single snapshot, inaccessible DB), `Test-DashboardUi.ps1` (opens first, starts nothing, readings table, Compare link) |
| D2 visual and accessibility | Partial | `Styles.xaml`, high-contrast brushes, `Announcer`, focus visual, distinct automation IDs for each status line | layout harness on all pages at two sizes; UIA names and focusability recorded. Windows high contrast, other DPI scaling, text zoom and a real screen reader were not exercised (they need system setting changes) |

### Startup and responsiveness (same machine, synthetic databases)

| Database | preview.7 ready | v0.2.0 ready | Memory |
|---|---|---|---|
| small (3 × 2,000 files) | 2.5–5.8 s | 3.0–4.6 s | +14 to +17 MiB |
| large (12 × 150,000 files) | 7.7 s | 5.5 s | about the same |

Runs vary by more than the differences shown; no consistent startup regression was found. A 20,000-file review is shown well under a second after the engine finishes and scrolls to the end in 0.41 s.

## Final scenarios

| Scenario | Status |
|---|---|
| Clean install | Partial: the app starts without an engine and keeps snapshot features (unit and UI evidence); installing the engine in a VM was not done |
| Upgrade | Partial: synthetic preview.7 profile migrated twice with unchanged effective settings and inventory; task count in a VM not checked |
| Manual cleanup A/B/C | Verified (end-to-end harness and lifecycle) |
| Resilience | Partial: cancellation, failure reports, closing, owner loss, deadlines, restart records verified; power loss not simulated |
| Storage maintenance | Verified (protect, prune caches, regenerate, delete, compact, reopen, restore from backup) |
| Drive isolation | Partial: per-drive schedules, checkpoints, records and drafts verified; swapping real removable media not done |
| Privacy | Verified: branch diff and package contents scanned for personal paths, names, credentials, databases, logs and backups |
