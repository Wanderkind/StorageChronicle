# StorageChronicle repair and upgrade implementation plan

> **For agentic workers** — Use the executing-plans skill if available. Work through the checkboxes in order. Each milestone should leave a usable build. Complete all four milestones, including tests and documentation. The milestone names describe scope and imply no permission to publish.

**Goal** — Make manual deletions predictable, keep history manageable, support independent drives through one cleanup engine, and make storage trends immediately visible.

**Architecture** — Keep the .NET core responsible for policy, data contracts and SQLite operations. WPF presents those contracts. The Windows cleanup engine owns final file safety checks and deletion. Both interactive and scheduled runs use the same safety checks with distinct authorization rules.

**Tech stack** — Windows x64, .NET 10, WPF, C#, SQLite, Windows PowerShell 5.1, Task Scheduler and the existing windowless launcher.

**Spec** — This document includes the full repair brief from the preview.7 review. The reviewed source was `Wanderkind/StorageChronicle` at `02051edaac1df8f4994c0eab513696e7b3903fc2`. All source paths below are repository-relative. Proposed types, filenames, defaults and tests describe implementation choices. Adapt them to changes on the working branch while preserving the behavior and evidence required here.

## Global constraints

1. Preserve every existing snapshot, protected baseline, priority, exclusion, approved file identity, rule scope, order, threshold, schedule, checkpoint and history record during upgrade. Preserve the custom database location and existing engine registration. Never replace an empty saved list with defaults.
2. Preserve the enabled state and interval of each existing schedule. Never hardcode test fixture values as public defaults. Installation, migration, tab navigation, dashboard refresh and testing must never enable a drive or invoke real cleanup.
3. Keep the registered task and quiet launcher architecture. No visible console windows. When all drives are disabled the launcher should exit without starting PowerShell. Never reset a timer for one drive while saving another.
4. Use disposable fixtures, isolated settings, a temporary database and fake space, clock and volume providers. Use a disposable Windows VM for real task registration, native deletion or installer tests. Setting `STORAGECHRONICLE_DB` alone does **not** isolate DiskJanitor. Keep real engine paths, HKCU, profiles and tasks out of tests.
5. Never add personal paths, filenames, lists, history, credentials, database copies or machine-specific state to Git, test logs, example configurations, screenshots or packages. Use invented fixtures. No live install, release, push or change to the user's Desktop shortcut as part of this implementation.
6. Keep preview read-only for candidate files. Use normal user permissions. Do not weaken any existing guard to make a test pass. A missing, invalid, unsupported or stale approval must prevent deletion.
7. Keep units consistent. One GiB equals 1,073,741,824 bytes. Store integer bytes and UTC timestamps. Localize display only. Separate logical length, allocated bytes, estimated reclaimable bytes and measured free-space change.
8. Complete the safety changes in milestone A before exposing new deletion capabilities. For each task, add the failing regression first, record why it failed, implement, rerun focused tests and review the diff. Keep changes separable by task. Make local commits only where authorized.

## Review focus

| Failure to exercise | Required outcome | Task |
|---|---|---|
| File replaced at the same path between review and execution | No replacement or unreviewed file deleted | A2 |
| Drive unplugged and a different device gets its letter | No inherited permissions or scheduled run | C1 |
| Cancellation collides with a successful delete | Record confirmed changes and stop before the next file | A4 |
| Database full or locked during maintenance | Committed history remains readable and recoverable | B3 |
| High DPI, translated strings and long paths | The selected drive, preview and actions remain reachable | A1, D2 |

## 0. Establish the baseline

- [ ] Read repository instructions, `README.md`, `docs/PRE_MAIN_AUDIT_20261114.md` and the three verification and packaging scripts under `scripts/`. Inspect current status without discarding local work.
- [ ] From the repository root in PowerShell, run each command separately. Stop on unexpected failures and distinguish pre-existing failures from regressions.

```powershell
git status --short --branch
git rev-parse HEAD
dotnet --info
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build
```

- [ ] Record test counts, warnings and runtime versions. Inspect the actual SQLite schema and all supported settings versions in synthetic fixtures. Capture before/after fingerprints of synthetic snapshot inventory, settings, rule order, schedule values, task action and checkpoints.
- [ ] Map the current control flow. Follow `DiskJanitorTab.xaml.cs` and `DiskJanitorTab.Data.cs` through `DiskJanitorProcess.cs` into `scripts/diskjanitor/Invoke-DiskJanitor.ps1` and `DataDriveCleanup.ps1`. Trace scheduled paths separately through `DiskJanitorLauncher.cs` and `DiskJanitorSchedule.ps1`. Characterize existing urgent and preventive gates, deferrals, cooldowns, lock handling and defaults in tests before refactoring.
- [ ] Add a repeatable Windows UI test harness under `scripts/tests/` with an isolated profile and stub engine. Have it refuse to run against the installed engine or live profile. Record control bounds and accessibility state, not just screenshots.

## A. Safety and usability repairs · preview.8

### A1. Recover the preview area and correct the header

**Edit** `StorageChronicle.App/MainWindow.xaml`, `MainWindow.xaml.cs`, `DiskJanitorTab.xaml`, `DiskJanitorTab.xaml.cs` and `DiskJanitorScheduleControl.xaml` in the app project. **Add** `scripts/tests/Test-JanitorLayout.ps1`.

- [ ] Reproduce the defect at 1120 × 760. In the reviewed build, expanding priorities reduced output height from 96 pixels to zero and placed Preview cleanup below the window. The UI Automation offscreen flag alone was unreliable. Assert positive bounds and intersection with the visible client area.
- [ ] Replace the stack of auto-sized rows above the shrinking output with a bounded, resizable layout. Keep drive selection and action bar visible. Put settings, schedule, priorities and last run in a vertically scrollable region. Reserve a usable preview pane with independent scrolling. At narrow widths stack fields or move settings behind a collapsible pane. Avoid wrapping a virtualized results grid in an unbounded scroll viewer.
- [ ] Give the preview at least 120 device-independent pixels at the default size after expansion. At minimum size allow a dedicated results view if necessary. Keep Preview, Run and Cancel reachable by keyboard. Bring focused controls into view. Keep draft edits and selection when resizing or switching drives.
- [ ] Scope the read-only description to snapshot analysis. For DiskJanitor show “Preview eligible files and review permanent cleanup.” Show the active volume, current free space, target and last measurement time. Keep Reload saved, threshold help, schedule status, next check, last-run formatting and empty states consistent on every drive.
- [ ] Test both tabs at 850 × 600, 1120 × 760 and maximized, at 100%, 125%, 150% and 200% scaling where supported. Include long paths, Korean text, keyboard navigation and expanded priorities. Check real clickable bounds, focus and output after a preview.

### A2. Bind manual cleanup to reviewed files

**Edit** both tab code files, `DiskJanitorProcess.cs`, both cleanup scripts and the native file helpers they use. **Add** `StorageChronicle.Core/CleanupPlan.cs`, `CleanupPlanValidator.cs` and `StorageChronicle.Tests/CleanupPlanTests.cs`.

The reviewed C: path checked settings and priority tokens. D: checked a saved plan revision. Neither token alone describes the exact manual selection. Existing D: exact groups already perform useful identity and metadata checks. Preserve those checks.

- [ ] Add tests named `NewEligibleFileRequiresReview`, `SamePathReplacementSurvives`, `ChangedSettingsInvalidatePlan`, `ExcludedItemNeverReturns` and `LegacyEngineCannotExecuteNewPlan`. Include a new file in a dynamic rule, changed contents, a replaced parent directory and duplicated paths.
- [ ] Define a versioned structured protocol. Use these minimum fields. Keep plan data private to the current user and never interpret human-readable logs as authorization.

| Record | Required fields |
|---|---|
| CleanupPlan | Schema and engine version, random plan ID, creation UTC, stable volume identity, display root, settings and priorities revisions, complete flag, warnings, ordered entries |
| CleanupEntry | Entry ID, rule ID, priority rank, canonical path, volume and file identity, parent identity where applicable, length, last-write UTC, allocated bytes if known, eligibility reason |
| CleanupRequest | Plan ID and digest, selected entry IDs, mode, requested bytes when applicable, target bytes and volume identity |
| CleanupResult | Run ID, volume, mode, status, stop reason, counts, selected and removed bytes, free before and after, timestamps, skipped reasons and errors |

- [ ] Implement `ValidateRequest(CleanupPlan plan, CleanupRequest request)` in Core and enforce equivalent checks inside the engine. Reject duplicate or unknown IDs, unsupported versions, incomplete plans, inconsistent totals, missing fields and changed revisions. The engine must independently enforce its allowlist even for a syntactically valid plan.
- [ ] Keep the original inventory immutable for the current session. Use a private, uniquely created per-run directory or a local pipe for transfer. Verify the exact serialized bytes against the expected digest before use. A digest alone cannot approve a path. Never accept a caller-supplied list of arbitrary deletion paths. Avoid command-line length limits and leaking paths in command arguments.
- [ ] Immediately before a manual run, recompute eligibility without deleting. If the set has grown or a selected file has changed, block the run and show a difference summary with **Preview again**. Excluded items stay excluded. Invalidate review on control changes affecting eligibility, engine change, drive remount, reload, shutdown or a finished attempt.
- [ ] Execute only the frozen selected entries, in reviewed priority order. Revalidate identity, timestamps, size, ancestors, volume, attributes, age, locks and applicable policy immediately before each deletion using existing native handle protections. Perform deletion through the validated handle. If a race is detected after work starts, stop safely and report partial results. Never substitute another candidate.
- [ ] Audit every built-in cache action. A bulk purge that can delete unreviewed files must use a bounded per-file implementation or be unavailable in manual mode with an explanation. Preserve stricter existing exclusions for links, hard links, reparse points, protected paths, sync roots and redirected folders.
- [ ] Keep recurring scheduled authorization separate. Scheduled work may evaluate already approved dynamic rules at run time. A manual preview, exclusion or approval must never silently broaden or rewrite scheduled permissions. Block old UI/engine combinations that could fall back to an unrestricted manual run. Show how to install the matching engine.
- [ ] Test with an isolated native filesystem fixture, including file swaps during execution, concurrent scheduler attempts and malformed or truncated output. Assert that only approved fixture identities disappeared and that preview alone changed no candidate.

### A3. Make the stopping point explicit

**Add** `StorageChronicle.Core/CleanupPolicy.cs` and `StorageChronicle.Tests/CleanupPolicyTests.cs`. **Edit** both cleanup scripts, tab controls and `ConfirmCleanup()`.

- [ ] Pin the existing surprising behavior in a regression test. Both scripts currently allow a manual run above target to ignore the target. Remove this implicit behavior from interactive execution.
- [ ] Implement `CleanupMode` with `ReachTarget`, `FreeAmount` and `AllSelected`. Default each new review to Reach target. Never persist the broadest option as the next default.

| Mode | Stop condition | Example with 20 GiB target |
|---|---|---|
| Reach target | Stop when current free bytes meet or exceed target. Disable Run if already there. | 18 GiB free needs about 2 GiB. At 22 GiB do nothing. |
| Free a specified amount | Stop when measured free-space gain since start reaches the request or the reviewed selection is exhausted. | At 22 GiB, requesting 1 GiB aims for 23 GiB. |
| Remove all selected | Process only selected reviewed entries, subject to every safety guard and time limit. Require explicit selection and confirmation. | At 22 GiB, two selected entries authorize at most those two. |

- [ ] Validate positive amounts using checked arithmetic and localized numeric input. Reject impossible values, overflow and zero. Explain shortfalls before confirmation. Never add unselected files to meet a goal. If selected capacity falls short, explicitly offer a best-effort run or return to review.
- [ ] Recheck free space before each deletion. Show a projected stopping point and possible one-file overshoot. The selection is the maximum scope. Concurrent writes and frees can change the measured result. Distinguish measured change from summed file sizes. Stop safely if free-space measurement fails.
- [ ] Confirmation must name the drive, mode, selected count, estimated bytes, current free space, goal and permanent nature of deletion. Default focus to Cancel. Explicitly state when all selected items may be removed. Do not claim that newly eligible files are included.
- [ ] Test equality at target, one byte short, large last file, negative free-space delta, empty selection and concurrent external frees. Scheduled runs retain the existing threshold and deferral policy. No manual mode switch applies to them.

### A4. Progress, cancellation, closing and truthful outcomes

**Edit** `DiskJanitorProcess.cs`, `MainWindow.xaml.cs`, both tab code files, `StorageChronicle.Core/DiskJanitorRun.cs` and both scripts. **Add** `StorageChronicle.Tests/CleanupLifecycleTests.cs` and `scripts/tests/Test-JanitorLifecycle.ps1`.

- [ ] Reproduce cancellation during preview, between files, during a slow native action, and during window close. Simulate the D: three-minute deadline both while inventorying a group and while removing files. Inject a fake clock so tests finish quickly.
- [ ] Replace the process wrapper's end-only output collection with concurrent streaming of stdout and stderr. Use a versioned event stream with run ID, event type, phase, counts, byte totals and terminal result. Bound diagnostics in memory, throttle UI updates and keep work off the UI thread.
- [ ] Add an overload accepting `IProgress<CleanupProgress>` and `CancellationToken`. Deliver a per-run cooperative stop signal to the child. Check it during enumeration, before each destructive operation and at group boundaries. Finish the current atomic operation and record its outcome before stopping. Cancelling the wait alone leaves the worker running.
- [ ] Use a shared operation coordinator across tabs. Disable conflicting actions while running. Keep the existing cross-process mutex and identify a busy engine separately. Prevent a second manual run or a scheduled run from competing for the same operation.
- [ ] On close during active work offer **Keep window open** or **Cancel and close**. Wait asynchronously for the worker and final report. If an operation is slow, show “Stopping after the current file” with elapsed time. Do not kill unrelated PowerShell processes. Detect loss of the owning UI for manual workers and stop at the next safe boundary. Scheduled workers remain independent.
- [ ] Persist an in-progress record before deletion, then finalize atomically. On restart label unfinished runs Interrupted with last confirmed progress. Never resume deletion automatically. Keep older run records readable.
- [ ] Use distinct final states for no action, deferred, target reached, selection completed, goal unmet, cancelled, interrupted, partial, failed and busy. Include an explicit reason for time limit, inventory cap, skipped group or error. A deadline must never become a plain success through a loop break. An incomplete preview cannot enable Run. A missing terminal event or malformed protocol is a failure even with exit code zero.
- [ ] Test timeout after zero and several deletions, missing child, closed pipe, cancellation race, oversized logs and restart. Verify the last-run panel shows drive, local time, manual/scheduled, status, before/after free space, removed count and reason. Reopening must agree with the engine record.

### A5. Fix build identity and compatibility

**Edit** `StorageChronicle.App/StorageChronicle.App.csproj`, `scripts/build-preview-package.ps1`, release verification and installer packaging as applicable.

- [ ] Add a test that inspects the packaged executable's product version and compares it with the intended release. The reviewed preview.7 binary reported `1.0.0+02051ed…`.
- [ ] Supply one validated release version to build, publish, package names, engine manifest and About display. Strip the leading tag v for SemVer. Retain the prerelease suffix in informational version and include the commit once. Keep numeric Windows file and assembly fields valid. Label unversioned development builds clearly.
- [ ] Verify an extracted package on a clean fixture. Show app version, engine version and compatibility status in the UI. Missing or incompatible engine must leave snapshot features available and prevent unsafe cleanup.

## B. Structured review and storage maintenance · preview.9

### B1. Replace the raw preview with selectable results

**Add** `StorageChronicle.App/CleanupPreviewControl.xaml`, its code-behind, `CleanupPreviewViewModel.cs` and `StorageChronicle.Tests/CleanupSelectionTests.cs`. Reuse the A2 records. Keep selection logic testable outside WPF.

- [ ] Test a mixed selection across two groups with duplicate identities, a skipped item and an unknown allocation. A file can contribute to the estimate only once, at its earliest approved priority.
- [ ] Render a virtualized group list with priority, candidate, eligible count, estimated reclaimable bytes and tri-state inclusion. Expand into individual files with full path, size, modified time, eligibility and checkbox. Put skipped items with reasons in a separate view. Keep raw diagnostics available under Details.
- [ ] Update selected counts, estimates, projected free space and confirmation immediately. Filter and sort affect display only. Display hidden selected counts when filtering. Preserve exclusions across sorting, paging and expansion. Require a fresh decision for changed identities on re-preview. Make selection temporary and independent of Save order.
- [ ] Use allocated bytes where safely measurable. Mark estimates and unknown values explicitly. Never equate file length with guaranteed space gained. Add accessible labels and keyboard controls. Test empty, partial and large inventories, long Unicode paths and selection across pages.

### B2. Snapshot manager, protection and retention

**Edit** `StorageChronicle.Core/SqliteSnapshotRepository.cs`, its comparison and folder partials, and `StorageChronicle.App/MainWindow.xaml` plus code-behind. **Add** `SqliteSnapshotRepository.Maintenance.cs` in Core, `SnapshotManagerControl.xaml` and code-behind in App, and `SnapshotMaintenanceTests.cs` in Tests.

- [ ] Create a synthetic database with two scan roots, a protected baseline, multiple comparisons sharing snapshots, file rows, issue rows, folder summaries and independent shadow measurements. Record integrity, row counts and known comparison results.
- [ ] Add an idempotent additive migration for protected snapshot IDs and opt-in retention preferences. Preserve old rows and existing schema version rules. Existing profiles begin with automatic deletion disabled. New manager rows show snapshot ID, date, root, file count, coverage, protection and dependent comparison count.
- [ ] Implement `PlanSnapshotRemoval(ids)` and `ApplySnapshotRemoval(plan)` with typed ID lists, dependency counts and a revision check. Show the exact selected snapshots and dependent cached reports. Clarify that removing a snapshot affects only stored history. Require explicit confirmation. Protected snapshots must be unprotected separately before deletion.
- [ ] Enable and verify SQLite foreign keys for every maintenance connection. Check actual legacy schema support. Delete within one transaction, rechecking protection and dependencies under the write lock. Account for `snapshot_files`, `snapshot_issues`, both baseline and current references in `comparisons`, `comparison_changes`, `comparison_folder_summaries` and `comparison_folder_summary_runs`. Preserve unrelated snapshots, comparisons and shadow history. Roll back on cancellation before commit or any fault.
- [ ] Refresh snapshot selectors, coverage, comparison pages, dashboard and manager after commit. Discard stale async responses. Handle removal of the currently displayed pair and the final snapshot gracefully.
- [ ] Provide optional retention by age and minimum snapshots to keep per root. Proposed conservative default when enabled is to keep at least the newest two per root plus all protected baselines. Preview the exact impact before opt-in. Run only after a successful snapshot save, outside its transaction. Make disabling immediate. Do not tie retention to DiskJanitor or add a scheduled task.
- [ ] Test protected rows, competing edits, duplicate IDs, empty database, multiple roots, cutoff equality, transaction failure and legacy migration twice. Verify `PRAGMA foreign_key_check` returns no rows and `PRAGMA integrity_check` returns `ok`.

### B3. Cache pruning and compaction

- [ ] In the same maintenance components, distinguish stored snapshots from regenerable comparison results. Show an explicit cache-only action with age or selected comparison filters, dependency counts and confirmation. Prove a cleared comparison can be regenerated from unchanged snapshots.
- [ ] Display actual database size and any WAL or journal usage separately from internally reusable pages. Explain that deleting rows may free pages for reuse without shrinking the file.
- [ ] Make **Compact database** a separate explicit action. Coordinate with scans, comparisons, readers, backups and other app instances. Verify the resolved database path, writable storage and conservative temporary space before starting. Refuse unsafe maintenance without deleting anything to make room.
- [ ] Use SQLite-supported consistent backup and compaction mechanisms. Verify backup integrity before a destructive migration or compaction. Use a dedicated connection outside the removal transaction for VACUUM. Never manually delete live SQLite sidecars or copy an open database file as a backup. Document backup location, recovery and disposal.
- [ ] Report actual before and after physical sizes, elapsed time, and any incomplete maintenance. Distinguish a committed removal from subsequent compaction failure. Test disk-full, busy reader, interrupted maintenance, pristine database and restored backup. Reopen, compare known snapshots and run both integrity checks.

## C. One cleanup engine for independent drives · preview.10

### C1. Introduce stable drive profiles without widening access

**Edit** `StorageChronicle.Core/DiskJanitorPaths.cs`, `DiskJanitorSettings.cs`, `DiskJanitorPriorities.cs`, `DiskJanitorDataPlan.cs`, `DiskJanitorSchedule.cs`, the launcher, installer and schedule scripts. **Add** `DriveProfile.cs`, `DriveProfileMigration.cs` in Core and `DriveProfileMigrationTests.cs` in Tests.

- [ ] Define a versioned per-user profile with stable volume ID, role, display name, current mount, ordered rules, urgent/preventive/target thresholds, enabled flag, interval and references to per-drive history and checkpoints. Use the volume identity as the authorization key. Drive letters are display and lookup hints. Ambiguous or unverified identity must disable execution.
- [ ] Load legacy settings beside the registered engine, per-user `priorities.json`, `data-drive-cleanup.json`, existing schedule registry values and checkpoints through adapters. Preserve absent versus empty, older schema semantics and disabled steps. Do not turn an older urgent-only configuration into preventive cleanup without consent.
- [ ] Prepare migration in a private staging location. Compare effective before/after rule scope, identity, order, thresholds, timing and enabled flags. Back up originals, use atomic replacement and a final version marker. Coordinate launcher and UI readers. A failed migration must retain the last verified state or pause the affected drive. Prevent dual execution by old and new schedulers.
- [ ] Test clean install, current C: and D: profiles, older versions, corrupt JSON, unavailable drive, interrupted migration, repeat migration and rollback. A clean secondary drive starts with no approved candidates. Preserve built-in system priorities and their order. Keep newly enrolled volumes off until explicitly enabled.
- [ ] Support discovery and explicit enrollment of E:, F: and supported external volumes. Unplugging must pause work and preserve history. A replacement on the same letter must never inherit permission. If a known device moves letters, validate the root, remap relative paths safely and require another preview for uncertain mappings. Unsupported network, virtual or filesystem types should explain why cleanup is unavailable.

### C2. Consolidate rules, scheduling and execution

**Add** `StorageChronicle.Core/CleanupRule.cs`, `scripts/diskjanitor/CleanupEngine.ps1` and `StorageChronicle.Tests/CleanupRuleTests.cs`. Update the installer file list and compatibility checks. Gradually reduce the old entry points to adapters over the shared planner and executor.

- [ ] Write cross-drive contract tests first. A portable rule on equivalent allowed fixtures must show the same order, eligibility, preview, mode, cancellation and outcome. Document legitimate role-specific restrictions.
- [ ] Introduce the following rule kinds. Compose age and pattern filters as intersections inside an approved root. Restrict wildcards to filenames. Validate recursion and maximum depth explicitly. Always keep the selected root directory.

| Rule | Default authorization |
|---|---|
| Individual file | Exact reviewed identity and metadata |
| Folder contents | Frozen approved inventory unless the user explicitly chooses a supported recurring rule |
| Filename pattern | Anchored filename match under one approved folder, with examples in preview |
| Older than | Explicit age in whole days and documented UTC cutoff, preserving stricter existing age guards |
| Application cache | Named built-in provider with allowlist, activity and cooldown checks |
| Windows cleanup category | System-only provider with explicit capability checks and bounded review |

- [ ] Preserve C: custom-folder restrictions including profile scope, allowed disposable extensions, creation and modification age over 24 hours, and protected, synced, redirected, project and managed-location exclusions. Preserve D: exact group identity and change detection. No generic type can bypass these rules. Explain disabled options in the shared UI.
- [ ] Replace the public special-purpose monthly download option with a generic pattern editor. Migrate the legacy `lichess` rule only if the new matcher accepts exactly the old filename language, folder restrictions, recursion and future-file semantics. Compare positive and near-miss fixtures against the legacy matcher. If equivalence is uncertain, preserve the old restricted adapter or pause the rule for review. Never substitute a broader wildcard.
- [ ] Require **Preview step → Add step → Save order** before a new rule can run. Clearly distinguish a frozen list from a rule that includes future matches. Obtain explicit opt-in for future matches. Preserve remove, reorder, restore defaults, reload saved and unsaved-edit warnings independently on each drive.
- [ ] Share the engine sequence across drives. Resolve profile and verify volume, check schedule and gates, enumerate safely, deduplicate, apply priority, validate authorization, recheck handles, execute, measure and persist results. Keep legacy CLI commands working safely or return an actionable compatibility error. Update every installer dependency and launcher path dynamically.
- [ ] Preserve scheduled policy. For an 8/15/20 GiB profile, at or above 15 skip, from 8 inclusive to below 15 apply preventive deferrals, below 8 apply urgent policy. Equal triggers disable the preventive band. Urgency never overrides safety checks or an off switch. Stop at 20 when possible. Keep existing cooldowns and power/activity guards as characterized in task 0.
- [ ] Preserve independently adjustable 1–1,440 minute intervals, sign-in timing, last-check logic and next-check display. With a 30-minute interval and 05:53 sign-in the first due time is 06:23, then 06:53 under normal polling. Use the same calculation for display and execution. Cover sleep, resume, clock changes, logoff, overdue checks and simultaneous due drives. No catch-up storm.
- [ ] Test all four C:/D: enabled combinations plus a disconnected third drive using a fake launcher and clock. Verify no console flashes, no PowerShell when all are off, no duplicate tasks and no cross-drive settings writes. Confirm scheduled and manual history stay separate by drive.

## D. Dashboard and navigation · v0.2.0

### D1. Build a read-only overview from real evidence

**Add** `StorageChronicle.Core/DashboardSummary.cs`, `SqliteSnapshotRepository.Dashboard.cs`, `StorageChronicle.App/DashboardControl.xaml`, its code-behind, `DashboardViewModel.cs` and `StorageChronicle.Tests/DashboardTests.cs`. **Edit** the main window and navigation.

- [ ] Build a fixture with two volumes, irregular sample times, one offline drive, a missing measurement, two comparable snapshots, an unrelated root and a stale preview. Test summaries against fixed expected values.
- [ ] Make Dashboard the opening view. Keep File changes, Folder growth, Reconciliation, Shadow storage, Scan coverage, Snapshot manager and DiskJanitor directly reachable. Provide links that open the correct drive or snapshot pair without losing unrelated drafts.
- [ ] Show each metric with a source and timestamp. Use these rules to avoid misleading conclusions.

| Panel | Evidence and fallback |
|---|---|
| Capacity and free space | Query the current volume asynchronously. Offline or denied means unavailable, never zero. |
| Free-space history | Use actual time-stamped volume measurements from compatible stored records. Plot time on the horizontal axis and GiB on the vertical axis. Show gaps. If necessary add a small measurement table populated during existing successful scans or explicit refresh. Never infer free space from summed file sizes. |
| Largest growing folders | Use the latest comparable pair for the same volume and scan root. Label dates and coverage. Avoid double-counting ancestors and descendants in any total. Offer Compare if computation is required. |
| Estimated reclaimable | Use the last complete preview for the matching profile and volume. Show age, stale status and a Preview action. Without evidence show “Preview needed.” |
| Recent activity | Last snapshot, last manual or automatic cleanup, outcome and observed free-space change. Show interrupted or incomplete work prominently. |
| Automatic checks | Per-drive enabled status, interval and next due time from the shared scheduler. Distinguish off, overdue, unavailable and disconnected. |
| StorageChronicle storage | Show database and sidecar size with a link to maintenance. Never suggest deleting the live database. |

- [ ] Load independent panels asynchronously, page large queries and cancel obsolete requests. A failing panel must not block the others. Startup must never launch cleanup, initiate a full scan, enumerate cleanup candidates, request elevation or run expensive comparisons automatically.
- [ ] Cover an empty install, a single snapshot, sparse history, inaccessible database, slow drive and stale async responses. Check that a chart cannot imply continuous sampling from a single point. Provide a keyboard-readable data table for every chart.

### D2. Finish visual and accessibility work

- [ ] Consolidate WPF styles in `StorageChronicle.App/App.xaml` or a merged resource dictionary. Use consistent typography, spacing, alignment, units, status wording and focus order. Keep destructive actions visibly distinct and clearly named. Never encode status using color alone.
- [ ] Verify dashboard, snapshot manager and both drive tabs at the A1 size and DPI matrix. Include Windows high contrast, long translated text, keyboard-only use, screen reader names, zoomed text and narrow widths. Provide status announcements for long operations without announcing every file.
- [ ] Measure startup and responsiveness with small and large fixture databases. Compare with the baseline on the same machine. Record time to first usable view, memory and large-list scrolling. Investigate regressions and document remaining limitations.

## Final verification and handoff

### Required end-to-end scenarios

- [ ] **Clean install** — Portable app starts without an engine. Snapshot functions work. Installing the matching engine in an isolated VM produces neutral user defaults and no personal candidates.
- [ ] **Upgrade** — Load a synthetic preview.7 profile with two disabled 480-minute schedules, independent lists, different thresholds, protected history and a custom database path. Run migration twice. Verify unchanged effective permissions and settings, exact snapshot inventory and unchanged task count. Repeat with one enabled schedule in the VM.
- [ ] **Manual cleanup** — Create disposable files A, B and C. Preview A and B, exclude B, then introduce newly eligible C. Execution must require review. Preview again, select only A and run. Only A may disappear. Repeat with A replaced, locked, moved, or changed into a link. None of those replacements may be deleted.
- [ ] **Resilience** — Exercise cancellation, worker failure, closing the UI, power-loss simulation in the VM, timeout and restart. Confirm no silent successful status, no automatic retry of a manual deletion and no orphaned worker.
- [ ] **Storage maintenance** — Protect a baseline, prune only derived caches, regenerate a comparison, delete another fixture snapshot, compact, reopen and restore from backup. Confirm unrelated history and shadow records survive.
- [ ] **Drive isolation** — Edit C: while D: has an unsaved draft. Save, reload, preview and change schedule independently. Swap removable media. Verify no cross-drive approvals, timings, last-run values or history.
- [ ] **Privacy** — Inspect staged changes, generated artifacts, extracted app and installer contents, and test evidence. Exclude secrets, user paths, real rule lists, DB files, logs, backups, manifests containing file inventories and personal screenshots.

### Build checks

Run from the repository root. Check exit codes after every step. Run Windows integration tests separately from unit tests and report any missing environment honestly.

```powershell
git diff --check
git diff --cached --check
dotnet build StorageChronicle.slnx -c Release
dotnet test StorageChronicle.slnx -c Release --no-build --logger trx
```

Run the new UI and lifecycle harnesses in their isolated Windows environment. On a clean, authorized local commit use the repository's exact-commit verification gate. Do not stash or discard someone else's work to satisfy it.

```powershell
.\scripts\verify-release-candidate.ps1
```

If validating a local package, set `$verificationFile` to the evidence file produced by that gate under `artifacts\qa` for the same commit. Keep the gate's evidence checks intact.

```powershell
.\scripts\build-preview-package.ps1 -VerificationFile $verificationFile
```

Inspect extracted binaries, manifest, dependencies and versions. Test the matching installer separately. Building a portable ZIP alone does not verify the installer.

### Documentation and completion report

- [ ] Update README, setup, upgrade and rollback instructions. Explain manual versus scheduled authorization, future files, stop modes, privacy, interruption, history retention, backups, database maintenance and quiet scheduling. Document compatibility between old and new engines.
- [ ] Supply the changed files and commit IDs where applicable, tests passed/failed/skipped, exact commands, before/after UI measurements, fixture preservation evidence, package identity and known limitations. Keep evidence synthetic and private.
- [ ] Map every task A1–D2 to its implementation and tests. Mark an item complete only when its acceptance checks pass. Explicitly distinguish verified behavior from untested assumptions. Leave the user's live installation and schedules untouched.
