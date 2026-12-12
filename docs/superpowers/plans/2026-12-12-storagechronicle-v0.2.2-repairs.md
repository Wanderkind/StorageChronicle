# StorageChronicle v0.2.2 retention and retry repair plan

> **For the implementing agent** — Read the entire plan before editing. Use the executing-plans skill if available. Complete the four repairs, their regression tests and the evidence report. Work on a local branch and make focused commits. Leave publication and installation to a separately authorized step.

**Goal** — Prevent snapshot loss when retention settings are incomplete and prevent an old retry from starting an unauthorized check.

**Architecture** — SQLite remains authoritative for retention. The scheduled dispatcher owns execution and recovery. The app and dispatcher share the same per-drive timing and authorization rules. The launcher remains a quiet prefilter.

**Tech stack** — Windows x64, .NET 10, WPF, SQLite, Windows PowerShell 5.1, Task Scheduler and the existing windowless launcher.

**Spec** — This document captures the independent review of [main at 112a2f8](https://github.com/Wanderkind/StorageChronicle/tree/112a2f8ca92dd6e3e58272c0d6e9eccd22470a60). Read the [v0.2.1 repair plan](2026-12-12-storagechronicle-v0.2.1-repairs.md) and [verification report](../../VERIFICATION_v0.2.1.md) for earlier safeguards and outstanding environmental tests. This plan takes precedence for the four defects below. Paths are repository-relative. Follow the current equivalents if code has moved.

## Global constraints

- Preserve all live data, backup ownership, protected snapshots, priorities, thresholds, explicit enabled or disabled schedules, intervals, history and unrelated checkpoints. Keep all drive state independent. Do not reset a user's preferences to work around migration.
- Use synthetic SQLite databases, temporary profiles, fake registry objects, injected UTC clocks and fake drive callbacks. Keep the installed engine, real HKCU, tasks, shortcuts, live databases and personal folders out of tests. An isolated database alone does not isolate DiskJanitor.
- Only use a disposable VM for actual registration, power loss, removable media or disk exhaustion. Do not interrupt the host, run live cleanup, enable a host schedule, publish a release, push code or install a build as part of this assignment.
- Keep consent checks, file and volume identity checks, native deletion guards, reviewed selections, activity and power gates, cooldowns, foreground behavior and the cross-process execution mutex intact. Never resume a manual deletion after interruption.
- Preserve valid recurring checks when there is no retry. A missing, malformed, disabled or unreadable schedule grants no permission. With all schedules off, the launcher must still exit without starting PowerShell.
- Keep diagnostics and published fixtures free of real user paths, names, databases, registry exports and credentials. Use fake times and volumes. Values in examples are test inputs, never new product defaults.

## Review focus

| Risk | Required invariant | Task |
|---|---|---|
| Saved retention flag survives a damaged policy | Incomplete settings authorize zero automatic removals | 1 |
| A retry worker disappears after deleting a file | The next poll cannot replay the consumed retry | 2 |
| A new sign-in inherits an overdue retry | First check waits a full interval | 3 |
| A save races a worker that is about to report failure | The newer schedule governs every future attempt | 4 |
| A user disables and re-enables with identical values | Old work cannot create a retry under the new authorization | 4 |

## 0. Establish a reproducible baseline

- [ ] Inspect repository instructions, current branch, README and applicable test harnesses. Preserve existing edits. Record the starting SHA and tool versions.
- [ ] Restore before testing. A successful process exit with no discovered tests is inconclusive. Confirm actual test counts and suite summaries.

```powershell
git status --short --branch
git rev-parse HEAD
dotnet --info
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build
```

- [ ] At review time the 253 existing .NET tests and isolated scheduling, lifecycle and end-to-end suites passed. The additional reproductions below were outside that suite. Add them to the repository. For each task demonstrate the old failure, implement the fix, run focused tests and commit the reviewed change locally. If fixed upstream, identify the change and supply the passing regression.
- [ ] Record the previous and corrected behavior in `docs/VERIFICATION_v0.2.2.md`. Distinguish actual results from proposed tests. Keep the v0.2.1 evidence unchanged.

## 1. P0 — Refuse automatic retention under incomplete authorization

**Inspect** `StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs` around `ReadRetentionAuthorization`, `SaveRetentionPolicy`, `PlanRetention` and `ApplyRetentionAfterSave`. Trace the UI in `StorageChronicle.App/SnapshotManagerControl.xaml.cs` and the post-save path in `MainWindow.xaml.cs`. Extend `StorageChronicle.Tests/SnapshotMaintenanceTests.cs` and the snapshot manager UI harness.

The current reader substitutes 180 days or two snapshots per root when a value is missing or unparsable. The enabled flag can stay true. Reading the same fallback again inside the write transaction validates an authorization the user never saved. The existing corruption test only damages the revision.

### Reproduce the loss

- [ ] Add a parameterized regression using a **new** `Fixture()` per case. Its five snapshots span two roots. In the test only, call `store.SetProtected(a[0], false)` to expose all candidates. Save the specified enabled policy. Check that the intact policy at `Base.AddYears(2)` would remove nothing. Capture exact snapshot and comparison IDs, file rows, issues, summaries and shadow measurements.
- [ ] Use a second connection to the fixture database to apply exactly one mutation. Close it before calling `store.ApplyRetentionAfterSave(Base.AddYears(2))`. Never execute these mutations against a user database.

| Saved age / minimum per root | Synthetic mutation in maintenance_settings | Observed on reviewed build | Required |
|---|---|---|---|
| 30 days / 10 | Delete the row keyed `retention.minimumPerRoot` | 5 → 4 snapshots, 2 reports lost | 5 snapshots, all reports intact |
| 3650 days / 1 | Set `retention.maxAgeDays` to `bad` | 5 → 2 snapshots, 4 reports lost | 5 snapshots, all reports intact |

### Repair and acceptance

- [ ] Return a typed read state distinguishing unconfigured, explicitly disabled, enabled and invalid. A clean database with no policy is off. A damaged policy is paused with a reason. Display defaults may help populate an editor but must never authorize deletion.
- [ ] Parse the entire saved authorization consistently. Require the explicit enabled token, both numeric limits within the existing validated ranges and a valid revision for the current format. Reject missing, empty, malformed, overflowing or out-of-range fields. Never infer a legacy format from one missing row. Preserve legacy values for review. If a legacy policy lacks provable authorization, pause it until the user explicitly saves a valid policy. Do not require optional run metadata such as `retention.lastAppliedUtc`.
- [ ] Use the same validation before planning and under the existing immediate write transaction. Require unchanged authorization, cutoff, exact candidate IDs, protection and dependency revision. Stop on any discrepancy, including changes after planning. Commit no removals or last-applied marker for a rejected run. Leave the newly saved snapshot intact and manual snapshot management available.
- [ ] Show a clear explanation in Snapshot manager. No automatic repair, checkbox activation or implicit save when opening the app. Require preview and explicit save to enable again. Save a complete valid policy atomically with a fresh revision. Handle revision overflow or corruption without reviving an earlier authorization.
- [ ] Test each required field missing individually, bad strings, zero, negatives, overflow, invalid flag and revision, damage after planning, a protected baseline and two roots. Verify unchanged inventory and SQLite integrity. Add positive controls for explicit recovery and valid retention that really removes only eligible history. Preserve the existing disable-between-plan-and-apply and rollback tests.

## Scheduling contract for tasks 2–4

**Shared files** — `scripts/diskjanitor/DiskJanitorSchedule.ps1`, `StorageChronicle.Core/DiskJanitorSchedule.cs`, `StorageChronicle.App/DiskJanitorScheduleControl.xaml.cs`, `JanitorEnvironment.cs`, `DashboardViewModel.cs`, `WindowsSession.cs`, `scripts/tests/Test-JanitorScheduling.ps1` and `StorageChronicle.Tests/SchedulingPolicyTests.cs`. Inspect launcher, installer, drive enrollment and migration readers for alternate paths.

Use consistent state in Windows PowerShell 5.1 and .NET. Suggested fields below describe semantics, not mandatory registry names.

| State | Meaning |
|---|---|
| Schedule generation | Per-drive identity changed on every successful explicit save, even when values repeat |
| Session identity | Stable identity of the interactive sign-in that issued the retry |
| Attempt | Unique ID, start UTC, schedule generation, session identity, in-progress or terminal state |
| Retry | Due UTC, ordinal, issuing attempt ID, generation and session identity |
| Timing anchor | Existing regular cadence, including the latest applicable save or attempt |
| Outcome | Actual success, deferral, failure, partial work or interruption independent of permission to retry |

- Keep the existing normal interval and sign-in calculation. A valid retry can occur early only within the same authorized schedule and session. Keep the existing limit of two retries after 5 and then 15 more minutes, coalescing with earlier regular checks. Retry only a known transient failure before any deletion.
- A retry is spendable once. A valid retry requires a completed eligible issuing attempt and matching drive, generation and session. Reject malformed, stale, unbound legacy or ambiguous retry state. Keep valid regular settings and history. Do not treat a missing retry token as permission to synthesize one.
- Coordinate state changes across processes. Prefer a coherent versioned record per drive or an equivalent crash-safe protocol. Independent registry writes are not one atomic update. Serialize short claims, schedule saves and result commits across app and dispatcher. Preserve the existing execution mutex. Do not hold a new settings lock throughout cleanup or block the UI waiting for the whole run.
- If compatibility values remain, define one authoritative source and reject inconsistent reads. The launcher must still understand explicit enabled flags. Document migration, interrupted writes, old readers and rollback. Querying status or refreshing the dashboard must never consume a retry.

## 2. P1 — Consume a due retry before invoking the worker

**Inspect** `Invoke-DiskJanitorDispatch`, `Get-DiskJanitorDispatchReason`, `Clear-DiskJanitorRetry` and the worker result table. The current dispatcher writes LastAttempt before the callback but leaves NextRetry due until the callback finishes. A crash bypasses completion handling.

- [ ] Add `InterruptedRetryCannotReplay` using `New-FakeRegistry` and an injected clock. Enable only the synthetic System drive at 480 minutes. Set sign-in at least one day before T. Trigger a normal attempt at T that throws a transient timeout before deletion. Verify a retry is scheduled at T + 5 minutes.
- [ ] At T + 5 enter the retry callback, mark the simulated result as having deleted an item and clone the persisted fake registry **inside** the callback. Discard later writes by restoring that clone into a fresh dispatcher. A caught exception alone does not simulate loss of the process.
- [ ] At T + 6 poll again. The reviewed implementation invoked the callback again. Require zero new callbacks, no pending authorization from the old retry, no false success, and no immediate restart on repeated polls. At the next valid regular deadline permit exactly one normal check.
- [ ] Revalidate permission and claim the due operation before invoking any worker. Persist a unique in-progress attempt, consume the due retry and retain its ordinal for bounded retry accounting. If the claim cannot be safely persisted, do not invoke the worker. When a regular check supersedes a due retry, invalidate the retry too.
- [ ] On recovery, use the execution lock and durable state to distinguish a live owner from an abandoned attempt. Record an interrupted or unknown outcome without inventing a removal count. Never retry uncertain work early. Only a matching terminal result may issue another retry.
- [ ] Test loss before callback, after one removal and before terminal persistence, including the second retry. Inject write failures at intermediate boundaries. Include two concurrent pollers, an unaffected second drive, long sleep and a coincident regular deadline. Ensure each permitted attempt runs once. Retain a positive test for both legitimate retries and exhaustion.

## 3. P1 — Invalidate retries from an earlier sign-in

**Inspect** `Get-DiskJanitorDispatchReason`, `Test-DiskJanitorAnyPollWork`, `Get-DiskJanitorSignIn`, the status path, `DiskJanitorCheckState.NextCheckUtc` and due-time calculations. The current retry path can bypass the normal sign-in delay.

- [ ] Add `PreviousSessionRetryCannotBypassSignIn`. Schedule an eligible retry in session A, sign in to session B at S and leave the old retry overdue. With 480 minutes configured, the reviewed code selected Retry at S + 30 seconds. Assert zero dispatches then and at S + 479 minutes 59 seconds. The first regular attempt is due at S + 480 minutes, subject to later valid anchors.
- [ ] Bind each retry to the originating sign-in. Use a stable sign-in identity shared across processes, such as the existing verified Windows logon timestamp in UTC with consistent precision. A reused session number alone is insufficient. Reject old, missing or unverifiable provenance. A retry created before sign-out but due after the next sign-in is stale even when its due time is in the future.
- [ ] Apply identical eligibility to normal dispatch, the quick path's final authorization, status output, dashboard and schedule tab. An inexpensive launcher prefilter may be conservative but cannot authorize execution. Do not apply a blanket full-interval delay to a valid same-session retry.
- [ ] Verify 05:53 sign-in with a 30-minute interval yields 06:23 then 06:53 under normal polling. Test same-session sleep/resume, lock/unlock, true sign-out/in, unavailable sign-in evidence, a backward clock change and an enrolled drive. Compare .NET and PowerShell on the same UTC vectors. Show unavailable timing rather than inventing a due time.

## 4. P1 — Prevent stale workers from changing a newly saved schedule

**Inspect** `Schedule_Save`, retry clearing, timing anchor writes, the dispatcher's post-callback enabled check and every terminal-result branch. Checking only that a drive remains enabled cannot distinguish old and new authorizations.

- [ ] Add `ScheduleSaveDuringAttemptInvalidatesRetry`. Start an enabled 480-minute check at T. During the callback simulate a real app save at T + 30 seconds changing the interval to 720 minutes. Then report a transient failure before deletion. Advance the injected clock consistently. The old code scheduled a retry for T + 5 minutes. Require no such retry and no new callback before the full 720 minutes from the save, subject to later sign-in.
- [ ] Advance a drive-specific generation atomically on every successful save, including disable, re-enable and identical-value saves. Clear obsolete retries and their counters together with the new timing anchor. A failed or torn save cannot grant permission. Preserve other drives untouched.
- [ ] Capture the generation and attempt ID on claim. On completion, compare both under the same short synchronization boundary used for schedule saves. A stale worker may append historical evidence tagged with the original attempt. It must not overwrite the new anchor, issue or clear a newer retry, replace a newer outcome or report an obsolete next check.
- [ ] Exercise old-worker success, no action, deferral, transient and permanent exceptions, partial deletion and interrupted recovery. Test interval changes in both directions, disable then re-enable to identical values, a save between result validation and persistence, two app instances and a concurrent change to another drive. Verify schedule display and dispatcher agree after restart.

## 5. Verification and handoff

- [ ] Run the focused tests after each task. Run all suites on the integrated branch. Verify isolation before using the existing script harnesses. Run the end-to-end test after build/test processes have finished to avoid legitimate activity deferrals. Stop on unexpected nonzero exit codes and inspect summary counts.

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

- [ ] Run the repository gate on a clean local commit. Verify zero failures, no lost coverage, real discovery of all new cases, unchanged backup protections, invalidated manual selections, missing schedules off and truthful final free-space reporting. Never relax an existing gate to obtain a pass.
- [ ] Update README and upgrade notes with invalid-policy recovery, retry ownership, sign-in behavior, disabled schedules, interrupted attempts and the effects of saving. Do not claim a simulation proves physical power-loss recovery. Carry forward any unverified VM, hardware and accessibility scenarios from the previous report.
- [ ] In the verification report, map each task to the implementation, regression names, exact tested commit, commands, before/after outcomes and status. Include the two snapshot counts, retry callback times, UI due times and proof that unrelated drive state did not change. Label passed, failed, simulated and unverified work separately. State any prerequisites that blocked a check.
- [ ] Review the complete branch diff for unrelated changes and private data. Report local commits, remaining risks, migration and rollback behavior. Leave the implementation ready for a separate review. Do not publish, deploy or enable any checks.
