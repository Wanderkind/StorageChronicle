# StorageChronicle v0.2.1 safety and reliability implementation plan

> **For Opus and other implementers** — Read this entire plan before editing. Use the executing-plans skill if available. Implement the six repairs and the verification work in order. Track progress in a separate evidence report.

**Goal** — Protect backups and reviewed selections, make retention and scheduled checks honor current permission, and report failures accurately.

**Architecture** — Keep SQLite policy decisions in the repository transaction, deletion checks in the engine, and scheduling consistent across the launcher, dispatcher and app. WPF should display the recorded outcome without guessing from console text.

**Tech stack** — Windows x64, .NET 10, WPF, SQLite, Windows PowerShell 5.1, the existing windowless launcher and Windows Task Scheduler.

**Spec** — This document is the v0.2.1 repair specification. Read the [previous plan](2026-12-12-storagechronicle-repair.md) and [v0.2.0 verification report](../../VERIFICATION_v0.2.0.md) for context. The reviewed baseline is `184f39df101d66d92564200204c4b7d1d8cd311c`, including the dispatcher sign-in fix. This plan supersedes conflicting historical defaults. Follow the equivalent call sites if the branch has moved.

## Global constraints

- Work on a local branch based on the current repository. Preserve unrelated edits. Make focused local commits. Do not push, publish, install on the host, change its task or shortcut, or run live cleanup.
- Preserve existing databases, backups, snapshots, protected baselines, custom paths, thresholds, approvals, empty lists, priority order, history, explicit schedules and checkpoints. Keep per-drive state independent. Never automatically resume interrupted deletion.
- Exercise destructive behavior only in unique disposable fixtures. Isolate the database, engine, profile, registry, clock, free-space provider and scheduler. A database override alone leaves the real Janitor configuration accessible. Use a disposable VM for real registration, power loss, media swapping and disk exhaustion. Never fill or disconnect a host volume.
- Keep public changes and evidence free of real paths, user data, credentials, registry exports, database files and screenshots of live data. Use invented fixtures and redact logs.
- Keep the existing file allowlists, identity and handle checks, volume binding, link protections, activity and power guards, cooldowns, triggers, ordering and cross-process locking. No fallback to an unrestricted manual run. No unrelated redesign.
- Treat proposed method names and retry intervals as design choices. Preserve the observable safety requirements. Support older valid records and reject unsafe combinations of app and engine.

## Review focus

| Condition | Observable requirement | Task |
|---|---|---|
| A manually created file resembles an automatic backup | Its contents and location remain unchanged | 1 |
| The second of three selected files changes during execution | The third survives and the run requires fresh review | 2 |
| A drive throws while another drive is due | The failure remains visible and the other drive runs once | 3 |
| A schedule disappears while a retry is pending | No further automatic operation for that drive | 4 |
| Another connection disables retention after planning | No automatic removal under the old authorization | 5 |
| A final space probe fails after successful deletions | Confirmed counts remain visible and free-space change is unknown | 6 |

## 0. Establish evidence before editing

- [ ] Read repository instructions, README and the existing test harnesses. Record the starting commit, SDK, working tree and baseline failures. Run the following from the repository root.

```powershell
git status --short --branch
git rev-parse HEAD
dotnet --info
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build
```

- [ ] The reviewed baseline passed 226 .NET tests and the isolated scheduling and lifecycle suites. Reproduce the defects even if the existing suite is green. A historical assertion that explicitly expects the unsafe behavior must be replaced with a documented new expectation.
- [ ] For each task below, first write the named regression or equivalent and demonstrate its failure on the old behavior. Implement the smallest complete repair, run the focused suite, inspect the diff and make a local commit. If already fixed upstream, supply a passing regression and identify the fixing change.

## 1. P0 — Protect backups during database compaction

**Files** — `StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs` (`Compact`, `BackupTo`, `PruneBackups`), `StorageChronicle.App/SnapshotManagerControl.xaml` and code-behind, `StorageChronicle.Tests/SnapshotMaintenanceTests.cs`, `scripts/tests/Test-SnapshotManagerUi.ps1`.

**Defect** — Compaction keeps two matching files and deletes older matches by filename and creation time. The confirmation never requests permission to discard backups. A matching name establishes no ownership.

- [ ] Add `CompactionPreservesUntrackedBackups`. Create several old files, including a manual copy matching the precise generated format, a same-prefix file and a backup from another database. Record byte hashes. Compact three times. All old files must survive unchanged.
- [ ] Remove implicit pruning from compaction. Keep verified backup creation, integrity and capacity checks, and recovery on failure. Report the backup location and physical before/after sizes. Avoid promising a net disk gain when keeping another full copy.
- [ ] Add a separate backup management action. Allow the user to configure how many recent verified backups to retain. Default pruning to off. A saved keep count only proposes candidates. Every deletion needs an explicit preview and confirmation listing the exact files, total and newest retained recovery point. Cancel must be the default.
- [ ] Record successful app-created backups in a private catalog scoped to the source database. Bind each record to a unique backup ID, canonical location, volume and file identity, verification timestamp and content fingerprint. Use the existing database identity if suitable or persist a stable identifier. Legacy, copied, unknown or ambiguous files remain unmanaged. Never infer ownership by glob, age or name.
- [ ] Immediately before pruning, recheck the catalog, root, file identity and fingerprint. Refuse reparse points, links, replaced files, missing catalog, changed database and latest verified recovery point. Use safe handle-based deletion. A crash before catalog registration must leave an unmanaged backup. A failed backup or compaction must never trigger pruning.
- [ ] Test zero and invalid counts, cancellation, explicit pruning, multiple databases sharing a directory, moved or replaced files, missing catalog and failed verification. Restore a retained backup into a fresh fixture and check inventory, foreign keys and integrity.

## 2. P0 — Stop manual cleanup when review becomes stale

**Files** — `scripts/diskjanitor/CleanupEngine.ps1` (execution loop around lines 548–600), `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1`, `StorageChronicle.Core/CleanupPlanValidator.cs`, `CleanupLifecycle.cs`, `StorageChronicle.App/DiskJanitorTab.Cleanup.cs`, `scripts/tests/Test-JanitorLifecycle.ps1` and `Test-JanitorEndToEnd.ps1`.

**Defect** — The current loop can skip an unsafe file and continue deleting later entries. The existing all-unsafe fixture proves individual protection but cannot prove that execution stops.

- [ ] Add `ChangedMiddleEntryStopsRemainingSelection`. Review A, B, C in that order. After A succeeds, replace B using a deterministic test hook. Confirm A is gone, replacement B and unchanged C survive, and no deletion attempt reaches C. Repeat with C in a later group.
- [ ] Preserve full preflight validation. A changed selection, additional eligible item, invalid profile or stale drive detected before execution must prevent the first deletion. Never add new files to meet a goal.
- [ ] During execution, stop the entire manual operation on missing or changed identity, metadata, parent, volume, rule permission or eligibility, including a native check failure between preflight and deletion. Use structured failure codes through the callbacks. Ambiguous validation failures stop safely. Preserve guards for locks and deferrals. Never turn a stop into a skip-and-continue through an outer loop.
- [ ] Return an explicit review-required reason. Use a blocked outcome before any deletion and a partial outcome after confirmed work. Record confirmed removals, offending entry, skipped and unattempted counts separately. Invalidate the one-use plan, disable Run, offer Preview again and retain the diagnostic record. Never roll back by recreating a deleted file.
- [ ] Run in all three manual modes and on both system and data paths. Include a changed first file, missing file, link swap, changed folder, lost volume, cancellation and a target reached before a later entry. Split any old multi-error fixture into independent cases so every original guard still executes. Preserve scheduled semantics and explicit exclusions.

## 3. P1 — Distinguish attempts, successful checks and failures

**Files** — `scripts/diskjanitor/DiskJanitorSchedule.ps1` (`Invoke-DiskJanitorDispatch` and the dispatch entry point), `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1`, `StorageChronicle.Core/DiskJanitorSchedule.cs`, `StorageChronicle.App/DiskJanitorScheduleControl.xaml.cs`, dashboard and history readers, `scripts/tests/Test-JanitorScheduling.ps1` and `StorageChronicle.Tests/SchedulingPolicyTests.cs`.

**Defect** — A checkpoint and checked-list entry are written before the drive callback succeeds. A caught exception can therefore produce a misleading Checked log entry and postpone a retry for a full interval.

- [ ] Add `FailedDispatchDoesNotAdvanceSuccess` with a fake registry and clock. Make two drives due. Throw for the first and succeed for the second. Assert separate outcomes and exactly one invocation each.
- [ ] Return a typed per-drive result containing drive ID, attempt ID, attempt time, completion time, outcome, reason and retry eligibility. Cover exceptions, explicit failures, missing terminal results and nonzero worker exits. Keep ordinary engine output separate from results. Never infer success from absence of an exception alone.
- [ ] Store last attempt, last successful check, outcome and next retry separately. Preserve the old checkpoint for initial timing without inventing successful history. Keep the schedule anchor written on settings save distinct from a successful check. Preserve sign-in delays and existing per-drive intervals.
- [ ] A completed no-action threshold check counts as a successful check. Show a policy deferral by name and observe normal policy timing. A busy engine, failed launch or incomplete operation must never log success. Persist per-drive dispatch failures even when console output is discarded. Keep logs bounded and avoid personal paths.
- [ ] Use bounded retries only for clearly transient failures before any deletion. Suggested policy is one retry after 5 minutes and another after 15 more minutes, coalesced with an earlier regular due time. After exhaustion resume normal cadence. Never replay partial, interrupted, uncertain or authorization-related failures. Never schedule a retry while disabled. Recheck current permission, volume, thresholds and guards before each attempt.
- [ ] Use a consistent time calculation in launcher/dispatcher, status, dashboard and settings. Preserve the dispatcher sign-in fix and mutex. Avoid repeated attempts on every poll after restart. Test short intervals, long intervals, sleep, sign-in, retry exhaustion, disable/re-enable, missing drive, changed schedule during an attempt and mixed drive results. Verify the persisted log, not just the callback count.

## 4. P1 — Require explicit opt-in for automatic checks

**Files** — `StorageChronicle.Core/DiskJanitorSchedule.cs`, `DriveProfileMigration.cs`, `StorageChronicle.App/DiskJanitorScheduleControl.xaml.cs`, `JanitorEnvironment.cs`, dashboard readers, `scripts/diskjanitor/DiskJanitorLauncher.cs`, `DiskJanitorSchedule.ps1`, `Install-DiskJanitor.ps1` and scheduling tests.

**Defect** — The launcher, dispatcher and UI assume enabled schedules for missing System and Data values. A missing value cannot establish permission.

- [ ] Replace the historical missing-value test in `Test-JanitorScheduling.ps1`. Add `MissingScheduleNeverStartsWorker` covering absent key, absent individual value, malformed type, empty string, out-of-range interval, unreadable value and a stale retry. Run the same vectors against the compiled launcher, PowerShell and .NET readers.
- [ ] Default every drive to disabled with a 30-minute suggested interval when no valid value exists. Preserve explicit enabled and disabled schedules and their valid intervals. Installation or migration may initialize missing values as disabled. An existing registered or enabled Windows task alone grants no cleanup permission.
- [ ] Audit every read path including missing keys in older profiles and error handling. Show Off for missing state and Paused with a reason for corrupt or inaccessible state. Do not silently overwrite corrupt settings. Require explicit Save schedule to enable. Do not change other drives, reset their checkpoints or recreate a task unnecessarily.
- [ ] When all drives are disabled, verify the launcher exits without spawning PowerShell. With one explicitly enabled drive, only that drive may run. Recheck permission immediately before dispatch. Clear obsolete retry state when disabled. Test fresh install, upgrade twice, reinstall, missing value after initial setup, an enabled enrolled volume and a disabled legacy task.

## 5. P1 — Apply retention under current authorization

**Files** — `StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs` (`ReadRetentionPolicy`, `SaveRetentionPolicy`, `PlanRetention`, `ApplyRetentionAfterSave`, `ApplySnapshotRemoval`), `StorageChronicle.App/SnapshotManagerControl.xaml.cs`, `MainWindow.xaml.cs`, `StorageChronicle.Tests/SnapshotMaintenanceTests.cs`.

**Defect** — Automatic retention reads its policy and plans outside the final removal transaction. A second connection can disable or change the policy before removal. The existing snapshot revision check does not establish current policy authorization.

- [ ] Add `DisableBetweenPlanAndApplyPreservesHistory`. Use two connections and a deterministic barrier after planning. Commit a disable on connection B before A starts the removal transaction. Assert that no snapshot or comparison is removed and that the just-saved snapshot remains committed.
- [ ] Add a policy revision incremented transactionally on every save. Bind automatic plans to the revision, effective policy, evaluation time and exact candidate/dependency revision. Missing, disabled, corrupt or changed policy must stop automatic deletion. Exercise disable then re-enable with identical values.
- [ ] Under one immediate SQLite write transaction, reread the policy and revision, recompute eligibility at the same cutoff, verify per-root minimums, protection and dependencies, then apply only the unchanged reviewed set. Use internal connection-and-transaction overloads to avoid nested transactions and separate reads. If anything differs, skip this cycle and explain why. Never expand a pending plan.
- [ ] Preserve the separate manual removal confirmation and its independent protection checks. Keep retention off by default and outside the snapshot-save transaction. Cancellation or any error before commit rolls back all maintenance changes. A disable that commits first must win. If deletion already holds the writer lock, report the actual commit ordering without promising reversal.
- [ ] Test changed maximum age, changed minimum, newly protected rows, competing removals, multiple roots, newly added comparison, busy writer and rollback. Verify surviving IDs and dependent rows plus `PRAGMA integrity_check` and `PRAGMA foreign_key_check`.

## 6. P2 — Report an unavailable final space measurement accurately

**Files** — `scripts/diskjanitor/CleanupEngine.ps1` (final probe near line 587), scheduled result writers, `StorageChronicle.Core/CleanupLifecycle.cs`, `DiskJanitorRun.cs`, dashboard summary, app history and cleanup views, lifecycle and dashboard tests.

**Defect** — The loop reuses the last pre-deletion reading in `freeAfterBytes`. A failed final probe can leave that stale value in a completed result.

- [ ] Add `FailedFinalProbeDoesNotReusePreviousSample`. Return known free space for initialization and intermediate checks, delete a fixture file, then throw only on the final read. Repeat with a null or invalid result and with a legitimate zero-byte reading.
- [ ] Separate the last observed reading from the final measurement. On final failure set final free bytes and measured change to null. Preserve confirmed removed count and logical bytes. Serialize a measurement warning and reason. Avoid PowerShell conversions that turn null into zero.
- [ ] Display “Files removed. Final free space unavailable.” when applicable. Never claim a measured gain, a verified final target or unqualified success from a stale reading. Preserve cancellation, failure and partial reasons. The final warning must never trigger another deletion attempt. Keep a valid negative or zero delta visible.
- [ ] Check serialized results, reload, last-run text, dashboard, chart gaps and logs. Test all three modes, failed initial and mid-run probes, final failure after cancellation, older records and scheduled outcomes. A final measurement failure alone cannot authorize a retry.

## 7. Close the outstanding verification gaps

Add or extend repeatable harnesses under `scripts/tests/`. Record synthetic inputs, operating conditions, assertions and actual results in `docs/VERIFICATION_v0.2.1.md`. Keep the earlier report intact. Run deterministic substitutes even where hardware tests are blocked. Label substitutes as simulations.

| Scenario | Required evidence |
|---|---|
| Clean install and upgrade | In a disposable VM, install fresh, upgrade an older fixture twice and verify one correct task, quiet launcher, matching app and engine, preserved settings and no unintended activation. Include explicitly enabled and disabled profiles. |
| Removable storage | Simulate disconnect during review and execution, replacement at the same letter and remount at a new letter. Repeat with disposable removable media in an isolated environment when available. Verify no inherited authorization or deletion on the replacement. |
| Power interruption | Interrupt a disposable VM during cleanup and maintenance. On restart verify readable history, no replay, no false success, intact recovery backup and SQLite consistency. Also run deterministic worker-loss tests. |
| Disk exhaustion | Inject storage faults and test an isolated capacity-limited virtual disk during backup and VACUUM. Check that old backups and committed history remain readable. Distinguish a preflight refusal from a mid-operation failure. |
| Power, activity and cooldown | Extract side-effect-free decisions if needed. Test battery, AC, idle, active, cooldown boundaries, urgent and preventive bands and disabled drives. Never dot-source a script whose entry point runs live cleanup. |
| Display and accessibility | Exercise minimum, default and maximized windows at 100%, 125%, 150% and 200% scaling. Include high contrast, enlarged text, keyboard-only use, a screen reader and long localized paths. Check visible bounds, focus order, warnings and action names. |

## 8. Acceptance and handoff

- [ ] Update README and upgrade notes for schedule defaults, explicit existing schedules, retry behavior, backup ownership, retention conflicts, review invalidation and unknown measurements. Explain how to re-enable a drive deliberately. Document recovery using synthetic examples.
- [ ] Run the following from the repository root with a supported Windows environment. Check each exit code. Run the PowerShell suites under Windows PowerShell 5.1. Run the final gate on a clean local commit. Inspect the harness isolation first.

```powershell
git diff --check
git diff --cached --check
dotnet build StorageChronicle.slnx -c Release
dotnet test StorageChronicle.slnx -c Release --no-build --logger trx
powershell.exe -NoProfile -File .\scripts\tests\Test-JanitorScheduling.ps1
powershell.exe -NoProfile -File .\scripts\tests\Test-JanitorLifecycle.ps1
powershell.exe -NoProfile -File .\scripts\tests\Test-JanitorEndToEnd.ps1
.\scripts\verify-release-candidate.ps1 -UiTests
```

- [ ] Preserve the existing test coverage. Explain any changed or removed assertion. Record old failures and new passes for tasks 1–6, plus task 7 results. If a full gate is blocked, run every independent safe check and list the missing prerequisite. Never weaken a check to get a green result.
- [ ] Provide a row per requirement with the changed files, local commit, regression name, expected result, observed result and status. Distinguish passed, failed, simulated and unverified. Identify the exact commit tested and any later documentation-only change.
- [ ] Check the complete branch diff for personal data and unrelated edits. Report unresolved risks, migration behavior and rollback steps. Leave the work local for review. The version label is a planning target and grants no publishing or installation permission.
