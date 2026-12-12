# StorageChronicle v0.2.1 safety and reliability repairs: verification report

This maps every requirement of [the v0.2.1 repair plan](superpowers/plans/2026-12-12-storagechronicle-v0.2.1-repairs.md) to its implementation, local commit, regression and evidence. The [v0.2.0 report](VERIFICATION_v0.2.0.md) is unchanged.

Status terms:
- **Passed**: an automated check in this repository passed on the tested commit.
- **Simulated**: a deterministic substitute passed (fake registry, fault injection, killed worker process), but the real environment the plan asks for was not available.
- **Unverified**: no evidence; the missing prerequisite is named.
- **Failed**: a check failed.

All evidence uses invented fixtures in a disposable sandbox, fixture profile or temporary database. No live engine, profile, registry value, scheduled task, shortcut or installed application was used or changed. No cleanup ran against real data.

## Baseline and tested commit

| Item | Value |
|---|---|
| Starting commit | `4fc5973` on `main` (reviewed baseline `184f39d` plus the plan document) |
| Branch | `fix/v0.2.1-repairs` (local only; not pushed) |
| SDK | .NET SDK 10.0.403, Windows PowerShell 5.1, Windows 11 (system scaling 100%) |
| Baseline results | Release build 0 warnings and 0 errors; 226/226 .NET tests; `Test-JanitorScheduling.ps1` 0 failures; `Test-JanitorLifecycle.ps1` 0 failures |
| Tested commit | `069f4c6` (clean working tree) |
| Final gate | `verify-release-candidate.ps1 -UiTests`: PASS. Release build with no warnings; 253/253 .NET tests (226 before plus 27 new). Lifecycle, end-to-end, scheduling, layout, snapshot manager, enrolled drive, dashboard and close-during-run suites: 0 failures each. The UI suites ran under Windows PowerShell 5.1 against the sandboxed app. |
| Later changes | This report only (documentation) |

## Commits

| Commit | Scope |
|---|---|
| `b31891d` | Task 1: backups are never deleted by compaction; catalog-owned, reviewed pruning |
| `1baec52` | Task 2: manual cleanup stops when a reviewed file changes |
| `aec5e55` | Task 3: scheduled attempts, outcomes, retries and logs |
| `05d6cb3` | Task 4: a missing schedule is off everywhere |
| `812f8f8` | Task 5: retention applies only under the current authorization |
| `cf69833` | Task 6: an unavailable final free-space reading is unknown, never stale |
| `febc253` | Section 7: power, idle, cooldown and band decisions extracted and tested |
| `155985d` | Section 7: worker loss, storage faults, layout and accessibility checks (and two fixes they found) |
| `4944f82` | README and upgrade notes |
| `069f4c6` | Engine version 2.1.0 |

## Old failures and new passes (tasks 1–6)

Each regression was written first and run against the unchanged code.

| Task | Regression | Observed on the old code | On the tested commit |
|---|---|---|---|
| 1 | `SnapshotMaintenanceTests.CompactionPreservesUntrackedBackups` | Failed: `maintenance-backup-20200101-000000-0123…db was deleted` (a manual file in the exact generated format) | Passed |
| 2 | `Test-JanitorLifecycle.ps1` → `ChangedMiddleEntryStopsRemainingSelection` | Failed: `unchanged C survives (AllSelected, C in a later group: False)`; C was deleted after B was replaced | Passed (3 modes × same group and later group) |
| 3 | `Test-JanitorScheduling.ps1` → `FailedDispatchDoesNotAdvanceSuccess` | 5 of 7 checks failed: no success record or outcome per drive, no retry (full interval), failure not in the persisted log, no typed result | Passed (7/7) |
| 4 | `Test-JanitorScheduling.ps1` → `MissingScheduleNeverStartsWorker` | Failed: the compiled launcher started PowerShell for absent values, an absent System value and a stale retry; an unreadable value crashed the harness with an unhandled exception | Passed (launcher, PowerShell and .NET, all vectors) |
| 5 | `SnapshotMaintenanceTests.DisableBetweenPlanAndApplyPreservesHistory` | Failed: retention committed the removal after another connection's disable had committed | Passed |
| 6 | `Test-JanitorLifecycle.ps1` → `FailedFinalProbeDoesNotReusePreviousSample` | Failed: `final free space is unknown, not the stale 5100 (throw, got 5100)` | Passed (throw, null, invalid; zero kept) |

## Changed and removed assertions

| Assertion | Change | Why |
|---|---|---|
| Lifecycle "Replaced, changed, locked, moved or linked files are never deleted" | Split into ten independent guard cases, each with an unchanged sentinel file | The old single fixture asserted `Partial` from skip-and-continue, the behaviour task 2 removes. Every original guard still runs as the first selected file. Locks and activity guards are still skips. |
| Scheduling "launcher keeps the historical default for missing System and Data values" | Replaced by `MissingScheduleNeverStartsWorker` | Task 4 replaces the historical default (missing means on). |
| Scheduling "writes only each due drive's own checkpoint" | Each due drive now also writes its own `LastAttempt`, `LastAttemptId` and `LastOutcome`; still no other drive's values | Task 3 stores attempts and outcomes. |
| `CompactionBacksUpVerifiesAndReportsPhysicalSizes` | Unchanged; compaction message now states the backup is kept | — |

No check was weakened. One UI check was made deterministic: the snapshot manager harness activates the review dialog before reading which control has focus, because another application in the foreground could otherwise make the check fail.

## Task 1: protect backups during database compaction

Files: `SqliteSnapshotRepository.Maintenance.cs`, new `SqliteSnapshotRepository.Backups.cs` and `BackupFiles.cs`, `SnapshotManagerControl.xaml(.cs)`, `SnapshotMaintenanceTests.cs`, `Test-SnapshotManagerUi.ps1`. Commits `b31891d`, `155985d`.

| Requirement | Evidence | Status |
|---|---|---|
| Untracked look-alikes, same-prefix files and another database's backups survive three compactions byte for byte | `CompactionPreservesUntrackedBackups`; UI: `compaction 1/2 keeps older backups`, `manual look-alike unchanged` | Passed |
| No implicit pruning; verified backup, integrity and capacity checks and recovery kept; backup location and physical sizes reported without promising a net gain | `CompactionKeepsEveryBackupAndAnyRetainedBackupRestores` ("No older backup was removed"), report text includes database and backup total | Passed |
| Separate action, configurable keep count, pruning off by default; a saved count only proposes; preview lists exact files, total and newest recovery point; Cancel is the default | `BackupPruningIsOffByDefaultAndRejectsZeroOrInvalidCounts`; UI: `backup removal is off by default`, `keep count saved without deleting`, `review dialog focuses Cancel`, `review lists exact files, total and newest recovery point`, `cancel deletes nothing` | Passed |
| Private catalog scoped to the source database (persisted database ID and path, backup ID, canonical location, volume and file identity, verification time, SHA-256); legacy, copied, unknown or ambiguous files unmanaged | `ACopiedDatabaseOrMissingCatalogManagesNothing`, `DatabasesSharingABackupFolderNeverManageEachOthersBackups`, `ExplicitPruneDeletesOnlyReviewedCatalogedBackupsAndKeepsTheNewest` (a byte-identical copy is not adopted) | Passed |
| Recheck before pruning; refuse links, replaced files, missing catalog, changed database and the latest recovery point; handle-based deletion; oldest first, stop on first problem | `PruneRefusesMovedReplacedLinkedOrChangedBackups` (moved, replaced, rewritten same-size, second hard link), `PruneNeverDeletesWhenTheNewestRecoveryPointNoLongerVerifies` | Passed |
| A crash before registration leaves an unmanaged backup; a failed backup or compaction never prunes | `ACrashBeforeRegistrationOrAFailedBackupLeavesEverythingUnmanaged` | Passed |
| Zero and invalid counts, cancellation, explicit pruning, shared folders, moved or replaced files, missing catalog, failed verification; a retained backup restores into a fresh fixture with matching inventory, foreign keys and integrity | Tests above, plus `StorageFaultsDuringBackupOrVacuumKeepHistoryAndOldBackups` restores | Passed |

## Task 2: stop manual cleanup when review becomes stale

Files: `CleanupEngine.ps1`, `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1`, `CleanupPlan.cs`, `DiskJanitorTab.Cleanup.cs`, `CleanupLifecycleTests.cs`, `Test-JanitorLifecycle.ps1`, `Test-JanitorEndToEnd.ps1`. Commit `1baec52`.

| Requirement | Evidence | Status |
|---|---|---|
| Changed middle entry stops the remaining selection: A removed, replacement B and C survive, no attempt reaches C; also with C in a later group | `ChangedMiddleEntryStopsRemainingSelection` (records every deletion attempt) | Passed |
| Same on the real system path, deterministically | `Test-JanitorEndToEnd.ps1` → "A reviewed file replaced during execution stops the remaining selection": the engine pauses after its first removal (fixture-only pause point), the harness replaces the next file, the result is `Partial` with `reviewRequired`, offending path and code, 1 unattempted, and the plan cannot be reused | Passed |
| Same on the D: data path checks | "ChangedMiddleEntryStopsRemainingSelection on the D: data path checks" (`Get-DataDriveEntryProblem` in all three modes) and a folder that became protected | Passed |
| Full preflight kept; a changed selection, new eligible file, invalid profile or stale drive prevents the first deletion; no added files | Existing end-to-end checks ("A newly eligible file blocks execution", "A file replaced after review is never deleted", "never mapped to another volume", "Busy") | Passed |
| Stop on missing or changed identity, metadata, parent, volume, rule permission, eligibility or native check failure; structured codes; ambiguous failures stop; locks and activity guards still skip | Guard cases: replaced, changed, missing, hard link, junctioned parent, no longer eligible, lost rule permission, lost volume, native failure, unrecognized problem; lock and activity guard skip | Passed |
| Explicit review-required reason; blocked before any deletion, partial after; removed, offending, skipped and unattempted recorded separately; plan invalidated; Run disabled; Preview offered; record kept; no rollback | Lifecycle assertions on `status`, `reviewRequired`, `offendingEntry`, `unattemptedCount`; `AStopOnAChangedReviewedFileIsReadAsReviewRequired` (.NET parsing, older records); the app clears the review before each run and shows `ReviewRequiredText` | Passed (message text not exercised by a UI test) |
| All three modes, system and data paths, changed first file, missing file, link swap, changed folder, lost volume, cancellation, target reached before a later entry | Above, plus the existing cancellation and stop-mode checks | Passed (a symbolic-link swap of the file itself needs elevation; hard links and junctions were used) |

## Task 3: distinguish attempts, successful checks and failures

Files: `DiskJanitorSchedule.ps1`, `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1`, `DiskJanitorSchedule.cs`, `DashboardSummary.cs`, `DiskJanitorScheduleControl.xaml.cs`, `DashboardViewModel.cs`, `JanitorEnvironment.cs`, `SchedulingPolicyTests.cs`, `Test-JanitorScheduling.ps1`, `Test-JanitorEndToEnd.ps1`. Commit `aec5e55`.

| Requirement | Evidence | Status |
|---|---|---|
| Two due drives, first throws, second succeeds: separate outcomes, one invocation each | `FailedDispatchDoesNotAdvanceSuccess` | Passed |
| Typed per-drive result (drive, attempt ID and time, completion, outcome, reason, retry eligibility); exceptions, explicit failures, missing terminal result and non-zero exit are failures; engine output separate | Same, plus "no reported outcome", "a non-zero exit", "an authorization error", "a settings error"; the real engine fills a result table passed in-process (end-to-end "A scheduled dry run reports its outcome") | Passed |
| Last attempt, last success, outcome and next retry stored apart from the Save-schedule anchor; an old checkpoint is used for timing only | Registry assertions; `AnOldCheckpointTimesTheNextCheckButIsNeverShownAsSuccess` | Passed |
| A no-action check is a success; a deferral is named and keeps normal timing; busy, failed launch or incomplete is never success; failures persisted; bounded logs without personal paths | "missing drive" deferral, persisted-log checks (path redacted to `%USERPROFILE%`, 256 KiB cap kept) | Passed |
| Bounded retries for transient failures before deletion (5 min, then 15 min, coalesced), then normal cadence; no replay of partial, uncertain or authorization failures; no retry while disabled; permission rechecked | "retries", "short interval", "disable", "a schedule turned off during an attempt", "a failure after a deletion", "a partial check" | Passed |
| Consistent time calculation across dispatcher, status, dashboard and settings; sign-in fix and mutex kept; no repeated attempts after restart; short, long, sleep, sign-in, exhaustion, disable/re-enable, missing drive, mixed results | `DotNetAndPowerShellAgreeOnWhenADriveIsDue` (16 vectors), "long interval", "sleep", "restart after an unfinished attempt", existing sign-in and `{ $signIn }` regression | Passed |

## Task 4: require explicit opt-in for automatic checks

Files: `DiskJanitorLauncher.cs`, `DiskJanitorSchedule.ps1`, `Install-DiskJanitor.ps1`, `DiskJanitorSchedule.cs`, `DashboardSummary.cs`, `DiskJanitorScheduleControl.xaml.cs`, `DashboardViewModel.cs`, tests. Commit `05d6cb3`.

| Requirement | Evidence | Status |
|---|---|---|
| `MissingScheduleNeverStartsWorker`: absent key, absent value, wrong type, empty string, out of range, unreadable value, stale retry; compiled launcher, PowerShell and .NET | Scheduling harness (launcher and dispatcher) and `SchedulingPolicyTests.MissingScheduleNeverStartsWorker` (.NET reader and dashboard) | Passed |
| Default off with a 30-minute suggestion; explicit schedules kept; install or migration may write missing values as off; a task alone grants nothing | `Initialize-DiskJanitorScheduleDefaults` checks; `DiskJanitorSchedule.Default` | Passed (fake registry) |
| Missing shown as Off, corrupt or unreadable as Paused with a reason, never overwritten; only Save schedule enables; other drives and checkpoints untouched | `AutomaticCheckState.Paused`, schedule control message; reinstall keeps an invalid value | Passed (dashboard text not exercised by a UI test) |
| All off: the launcher never starts PowerShell; one enabled drive runs alone; permission rechecked; obsolete retries cleared | Launcher and dispatcher vectors | Passed |
| Fresh install, upgrade twice, reinstall, missing value after setup, enrolled volume, disabled legacy task | Fake-registry simulation of the installer's schedule step | Simulated. Real registration needs a disposable VM (see section 7). |

## Task 5: apply retention under current authorization

Files: `SqliteSnapshotRepository.Maintenance.cs`, `SnapshotManagerControl.xaml.cs`, `MainWindow.xaml.cs`, `SnapshotMaintenanceTests.cs`. Commit `812f8f8`.

| Requirement | Evidence | Status |
|---|---|---|
| Disable on a second connection after planning, before removal: nothing removed; the new snapshot stays | `DisableBetweenPlanAndApplyPreservesHistory` | Passed |
| Revision incremented on every save; plans bound to revision, policy, cutoff and candidates; missing, disabled, corrupt or changed policy stops; disable and re-enable with identical values | `EverySaveIncrementsTheRetentionRevisionAndCorruptSettingsDisable`, theory case `disable-reenable-identical` | Passed |
| One immediate write transaction rereads policy and revision and recomputes eligibility at the same cutoff with minimums, protection and dependencies; skip and explain; never expand | Theory cases `max-age`, `minimum`, `protect`, `competing-removal`, `new-comparison`, `new-snapshot` (multiple roots) | Passed |
| Manual removal confirmation kept; off by default; outside the save transaction; cancellation or error rolls back; a disable that commits first wins; commit ordering reported | `RetentionWaitsOutABusyWriterAndRollsBackOnCancellation` (busy writer, cancellation, `LastAutomaticRemovalUtc`); existing manual removal tests | Passed |
| Surviving IDs, dependent rows, `integrity_check` and `foreign_key_check` | Every case above | Passed |

## Task 6: report an unavailable final space measurement accurately

Files: `CleanupEngine.ps1`, `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1`, `CleanupPlan.cs`, `DiskJanitorTab.Cleanup.cs`, `JanitorHistory.cs`, `DashboardViewModel.cs`, tests. Commit `cf69833`.

| Requirement | Evidence | Status |
|---|---|---|
| Final read throws, returns null or an invalid value: no stale reading; a legitimate zero is kept | `FailedFinalProbeDoesNotReusePreviousSample` | Passed |
| Last observed reading separate; final and measured change null; removed count and bytes kept; warning serialized; no null-to-zero conversion | Same (serialized record checked), `AFailedFinalMeasurementLeavesTheChangeUnknownAndKeepsRealDeltas`; null or invalid first reading is a failure | Passed |
| "Files removed. Final free space unavailable."; no measured gain, verified goal or unqualified success from a stale reading; cancellation, failure and partial reasons kept; no further deletion; zero and negative deltas visible | Goal-mode and cancellation cases; app text in `Describe`, last-run details and dashboard | Passed (app text not exercised by a UI test) |
| Serialized results, reload, last-run text, dashboard, chart gaps, logs; all modes; failed initial and mid-run probes; older records; scheduled outcomes; a final failure alone never authorizes a retry | Lifecycle and .NET tests; the dashboard chart uses its own time-stamped readings, so no run result can add a fabricated point; scheduled system and D: checks no longer throw on a failed final read | Passed / Simulated for the scheduled path (code inspection and the dry-run probe; a failing final read was not injected into the real scheduled engine) |

## 7. Outstanding verification gaps

| Scenario | What was run | Status |
|---|---|---|
| Clean install and upgrade | Installer schedule step through `Initialize-DiskJanitorScheduleDefaults` with a fake registry: fresh, upgrade twice, reinstall with explicit, invalid and enrolled values, missing value after setup. Installer parses. | Simulated. A disposable VM for real task registration, launcher behaviour and twice-upgraded fixtures was not available. |
| Removable storage | Lost volume mid-run stops the run (`Guard: a lost volume`); an enrolled drive that is not connected is paused and never mapped to another volume (end-to-end); a drive that moved letters keeps identity-checked files and pauses folder rules (lifecycle) | Simulated. No disposable removable media was used. |
| Power interruption | Worker loss: the engine is killed right after its first confirmed removal; the next start marks the run Interrupted with its progress and the plan cannot be replayed (end-to-end). SQLite rollback on cancellation and faults (maintenance tests). | Simulated. No VM power cut. |
| Disk exhaustion | SQLite runs out of pages part-way through the backup write (real `SQLITE_FULL`); VACUUM fails with an injected `SQLITE_FULL` after the verified backup; preflight refusal reported differently; history and older backups stay readable and restorable. Fault injection found and fixed a partial backup file left behind. | Simulated. No capacity-limited virtual disk. |
| Power, activity and cooldown | Decisions extracted as side-effect-free functions and tested at every boundary (unknown power, battery, unknown idle, 9:59 vs 10:00, wrapped counter, 24 h and 1 h cooldown boundaries, both trigger boundaries, equal triggers, disabled drives); .NET and PowerShell bands agree; a scheduled dry run with real readings deferred for "less than 10 minutes of verified idle time" | Passed |
| Display and accessibility | Minimum, default and maximized windows at 100% scaling, with and without long localized paths; new backup controls on screen, named and keyboard-focusable; Cancel is the dialog's focus. The layout check found the new controls pushed **Save retention** off screen at 850×600; fixed. | Partial. 125%, 150% and 200% scaling, high contrast, enlarged text, keyboard-only traversal and a real screen reader need system setting changes that were not made on this PC. |

## Migration, rollback and risks

- **Schedules:** missing System and D: schedules now mean off; the installer writes `0:30` for them. Explicit schedules are untouched. Users who relied on "missing means on" must turn a drive on again (README).
- **Backups:** pre-existing backup files are not in the catalog and are never pruned by the app.
- **Rollback:** reinstalling 0.2.0 ignores the new registry values and database table; the installer's explicit `0:30` values stay off.
- **Risks:**
  - The test-only pause point and the scheduled dry run are active only with `-FixtureProfile`, which is limited to a `dj-fixture-*` folder in the user's Temp.
  - The fake registry does not reproduce every `RegistryKey` behaviour.
  - UI harnesses can stall when another application owns the foreground. Background runs passed.
