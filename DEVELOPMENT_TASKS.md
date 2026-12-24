# StorageChronicle development tasks

33 focused assignments · One assignment per session · Planned against [c493d6e](https://github.com/Wanderkind/StorageChronicle/tree/c493d6ea008c80238e1f3f44a08b5efe15b91e78)

> **Instruction for the next agent** — Read this file, select one eligible task using the rules below, and read its linked specification. Implement only that task. Test it, commit locally, update the tracking row and handoff log in a separate local commit, report the result and stop. Do not start another task.

## How to run a session

1. **Check the checkout.** Read applicable repository instructions. Run `git status --short --branch` and `git log -5 --oneline`. Preserve unrelated edits. Use the branch containing prior work. If a dependency's implementation is absent, locate the correct branch before building on it. Never assume local commits are visible to another agent on GitHub.
2. **Choose exactly one ID.** Honor an explicit user selection if its prerequisites are met. Otherwise resume the lowest numbered unfinished `Active` or `Partial` task assigned to this workstream, then choose the lowest numbered eligible `Ready` task. All listed dependencies must be `Done` in this checkout. Skip blocked tasks and tasks already owned by someone else. If none qualify, report the blockers. Priority indicates severity. Numeric order resolves default selection.
3. **Read the spec.** Follow its global constraints, review focus and relevant acceptance checks. The linked documents describe multiple sessions. The scope and exclusions here control this session. Check for work already implemented upstream. Prove existing behavior with tests instead of rebuilding it. Mark the row `Active` and note the owner and starting SHA in the local log.
4. **Budget one hour.** Aim for 5 minutes of inspection, 10 for a failing regression or acceptance fixture, 25 for implementation, 15 for verification and 5 for documentation and handoff. Estimates include testing. Finish early by strengthening tests. If the task exceeds its budget, leave a safe checkpoint and record the next precise step under the same ID. Never ship a partial safety mechanism or mark unverified work complete.
5. **Verify and commit.** Follow the checks below. Stage only your files. Make a focused local implementation commit such as `T03: refresh visible history after recording`. Then put that SHA in the tracker, append evidence and commit the tracker separately. This avoids a self-referential commit hash. For a verified upstream fix, record the existing SHA. Leave review pending until someone independently verifies it.
6. **Stop and report.** Give the task ID, behavior changed, test results and counts, unresolved risks, implementation and tracker SHAs, and next eligible ID. Do not push, publish, install, enable automation or alter the live setup without separate user authorization. To continue on another machine, the operator must first make both commits available there.

### Safety and verification for every task

- Use synthetic data and isolated settings, database, volumes, clocks, registry and engine fixtures. A database path override alone does not isolate DiskJanitor. Never delete real files, modify live schedules or scan personal content for tests. Use a disposable VM for real task registration, destructive integration, power loss and disk-full testing.
- Preserve explicit drive settings, user protections, approvals, histories and backup safety. Keep recording, investigation and cleanup authorization independent. No implicit opt-in. Keep private paths, screenshots, credentials and fixture artifacts out of Git.
- Run the smallest relevant tests first. Restore before building a fresh checkout. Run the Release build and solution tests for code changes, plus the affected Windows harnesses. Verify actual discovery, counts and exit codes. Run engine end-to-end tests after build and test processes finish. Inspect each harness's parameters and isolation first.
- For UI work, exercise the user-visible flow in a sandbox. For migrations, compare before/after inventories, retry the migration and test recovery. For schedule work, use fake time and registry plus the compiled launcher. For safety changes, include the negative case that must never execute.
- Use the full Windows gate at T15 and T33 on a clean local commit. Keep existing thresholds intact. Document the exact tested SHA, simulated cases and unavailable environments. A missing required check means `Partial` or `Blocked`. Optional hardware checks can be explicitly deferred to the integration gate. Never describe a simulation as a physical test.

```powershell
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build
git diff --check
git diff --cached --check
# Integration milestones T15 and T33
.\scripts\verify-release-candidate.ps1 -UiTests
```

## Tracking board

**Status** — `Ready` means unstarted, subject to dependencies. `Active` means claimed. `Partial` means resumable. `Blocked` requires a recorded prerequisite. `Done` means implemented with passing acceptance evidence.

**Review** — Use `Pending`, `Passed` or `Changes requested`. A reviewer records their identity, reviewed SHA and evidence in the log. Reopen the same ID as `Partial` if review requires changes. Review is separate from implementation status.

**Priority** — P0 protects data or fixes broken recording. P1 covers core functionality and safety gates. P2 adds analytical depth and convenience. P3 covers optional conversational features. All times are estimates in minutes.

| ID | Assignment | Priority | Minutes | Requires | Status | Implementation SHA | Review |
|---|---|---|---:|---|---|---|---|
| [T01](#t01) | Retention authorization | P0 | 20–30 | — | Done | `7fb0cf7` | Passed |
| [T02](#t02) | Retry and sign-in safety | P0 | 60 | — | Done | `86a0428` | Passed |
| [T03](#t03) | Immediate history refresh | P0 | 45–60 | — | Done | `1703e15` | Passed |
| [T04](#t04) | Readable chart and overlapping points | P1 | 60 | T03 | Ready | — | Pending |
| [T05](#t05) | Range and navigation controls | P1 | 60 | T04 | Ready | — | Pending |
| [T06](#t06) | Dedicated History workspace | P1 | 60 | T05 | Ready | — | Pending |
| [T07](#t07) | Independent measurement storage | P1 | 60 | T01, T06 | Ready | — | Pending |
| [T08](#t08) | Automatic recording engine | P1 | 60 | T07 | Ready | — | Pending |
| [T09](#t09) | Recording settings and background operation | P1 | 60 | T02, T08 | Ready | — | Pending |
| [T10](#t10) | Statistics and coverage | P1 | 60 | T07 | Ready | — | Pending |
| [T11](#t11) | Significant events and thresholds | P1 | 60 | T09, T10 | Ready | — | Pending |
| [T12](#t12) | Janitor events on the timeline | P1 | 60 | T11 | Ready | — | Pending |
| [T13](#t13) | Select and investigate a period | P1 | 60 | T12 | Ready | — | Pending |
| [T14](#t14) | Export, notes and history management | P2 | 60 | T07, T10 | Ready | — | Pending |
| [T15](#t15) | History integration and performance gate | P1 | 60 | T13, T14 | Ready | — | Pending |
| [T16](#t16) | Investigation models and coordinator | P1 | 60 | T15 | Ready | — | Pending |
| [T17](#t17) | Risk and recovery accounting | P1 | 60 | T16 | Ready | — | Pending |
| [T18](#t18) | Quick and Standard inventories | P1 | 60 | T17 | Ready | — | Pending |
| [T19](#t19) | Disposable-category detectors | P1 | 60 | T18 | Ready | — | Pending |
| [T20](#t20) | Investigator tab and results UI | P1 | 60 | T19 | Ready | — | Pending |
| [T21](#t21) | Deep duplicate verification | P1 | 60 | T20 | Ready | — | Pending |
| [T22](#t22) | Archives, installers and downloads | P2 | 60 | T21 | Ready | — | Pending |
| [T23](#t23) | Application ownership and leftovers | P2 | 60 | T22 | Ready | — | Pending |
| [T24](#t24) | Development artifacts | P2 | 60 | T23 | Ready | — | Pending |
| [T25](#t25) | Historical decline attribution | P1 | 60 | T13, T20 | Ready | — | Pending |
| [T26](#t26) | Recurring growth and regeneration | P2 | 60 | T25 | Ready | — | Pending |
| [T27](#t27) | Preferences and protection manager | P1 | 60 | T20 | Ready | — | Pending |
| [T28](#t28) | Recovery target planning | P1 | 60 | T24, T26, T27 | Ready | — | Pending |
| [T29](#t29) | Safe DiskJanitor handoff | P1 | 60 | T28 | Ready | — | Pending |
| [T30](#t30) | Offline conversational queries | P3 | 60 | T29 | Ready | — | Pending |
| [T31](#t31) | Optional local and cloud providers | P3 | 60 | T30 | Ready | — | Pending |
| [T32](#t32) | AI privacy and adversarial review | P1 | 60 | T31 | Ready | — | Pending |
| [T33](#t33) | Full Investigator integration gate | P1 | 60 | T32 | Ready | — | Pending |

## Assignment cards

Each linked section supplies the detailed design and fixtures. The board above is the single source for dependencies, time, priority and status.

## Phase 1 — Safety and free-space history

### T01

**Retention authorization** · [Repair §1][repair]

- **Deliver** — Validate every required retention field before planning and under the SQLite write lock. Show invalid policies as paused and require explicit recovery.
- **Boundary** — Leave scheduler behavior and manual removal semantics unchanged.
- **Accept when** — Reproduce both five-snapshot fixtures. Missing minimum and malformed age must preserve all five snapshots and every report. Test corruption after planning, valid recovery and protection.

#### Completed T01 follow-up — Independent review of `d04537e`

**Passed on `7fb0cf7`.** Preserve the downgrade, revision consistency, corruption, stale-preview and token regressions. The next assignment is [T02](#t02).

**P1 — Prevent modern policies from silently reverting to legacy authorization**

`ReadRetentionAuthorization` in `StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs` treats the absence of all three modern fields as evidence of a legacy policy. In a disposable database, removing those fields from a valid modern policy left automatic retention on. The next scan removed snapshot #1. This required deliberate fixture corruption. The review found no evidence of ordinary use removing these fields.

- [x] Add a failing regression, e.g. `ModernPolicyCannotDowngradeWhenAllMarkersDisappear`, in `StorageChronicle.Tests/SnapshotMaintenanceTests.cs`. Create two unprotected snapshots of the same root, one several years old and one recent, plus a dependent comparison. Save an enabled modern policy of 1 day and keep 1. In a second fixture connection remove `retention.formatVersion`, `retention.token` and `retention.revisionFloor` together. Leave the enabled flag, age, minimum and revision intact. Reopen the database before testing the next scan.
- [x] Persist a database-level minimum policy format independently of those three rows and outside the `retention.*` cleanup performed by `SaveRetentionPolicy`. Update it atomically with modern saves. During upgrade recognize existing modern and unversioned T01 metadata before it can be lost. Never lower the marker when disabling, reopening or saving. Do not enable or silently repair a policy during migration.
- [x] Check the marker before planning and under the immediate write lock. Once modern authorization is required, incomplete or contradictory records must pause retention. Preserve genuine pre-migration v0.2.1 policies. Document the limit that a database already missing every modern indicator before the first migration may be indistinguishable from a genuine legacy database.
- [x] Extend `scripts/tests/Test-SnapshotManagerUi.ps1` to verify Paused, an unchecked box and no automatic repair. After the third scan, require IDs 1, 2 and 3, the original comparison and an unchanged last-applied marker. Repeat corruption between planning and application in the repository suite. Test reopen, repeated migration, legitimate legacy behavior, explicit disable and recovery by fresh preview and save.

**P2 — Resolve revision-floor consistency**

- [x] The writer saves matching revision and floor values. The reader rejects a lower floor but accepted revision 1 with floor 2 in the sandbox. No independent unauthorized removal was established for this mismatch. Check supported writers and migrations. If no valid case requires a higher floor, enforce equality. Otherwise document and test the exact supported exception. Cover both mismatch directions, normal saves and overflow recovery.

**Completion gate passed** — See the final independent review in the session handoff log for results and the pre-migration limitation.

#### Completed T01 follow-up — Independent review of `1b4bba5`

Both five-snapshot regressions and both earlier follow-up findings passed review on `d04537e`. Preserve these checks.

**P0 — A stale preview can enable a different retention policy**

In `StorageChronicle.App/SnapshotManagerControl.xaml.cs`, `PreviewRetention_Click` publishes a result after an asynchronous query even if the draft changed. `UpdateButtons` accepts any non-null preview. `SaveRetention_Click` saves the current draft without verifying that it matches the preview.

- [x] Extend `scripts/tests/Test-SnapshotManagerUi.ps1` with a disposable database containing two unprotected snapshots of the same root and a comparison. Make snapshot #1 several years old and #2 recent. Start with retention off. Check Enable, set 30 days and keep 10, and start Preview. Hold the query with a deterministic barrier or a second SQLite connection holding `BEGIN IMMEDIATE`. While pending, change both limits to 1. Release the query. Use a bounded wait and always release the lock.
- [x] Reproduce the failure on the reviewed build. The old result said nothing would be removed, Save became available, and the database accepted 1 day and keep 1. The third sandbox scan removed #1 and left only #2 and #3.
- [x] Bind the preview to an immutable draft, repository context and request generation. Invalidate it on edits, toggles, refresh, a newer request or a failed preview. Ignore obsolete completions and errors, including when values change back. Never let an earlier request overwrite newer feedback.
- [x] Require a matching completed preview both when enabling Save and immediately before saving an enabled policy. Persist exactly the reviewed values. Keep explicit disabling available without a preview.
- [x] Prove the stale result leaves Save disabled and the stored policy unchanged. After a third scan all three snapshots and the original comparison must survive. Verify a fresh preview of the stricter policy shows its actual impact and allows explicit save. Cover out-of-order completions and editing back to the original values.

**P1 — Damaged modern authorization tokens still allow retention**

In `StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs`, `SaveRetentionPolicy` writes a random 16-byte token as 32 hex characters. `ReadRetentionAuthorization` accepts any nonempty hex string and permits absence. Replacing a newly saved token with `a` or deleting its row left the UI reporting retention on. This test established acceptance of invalid state. It did not independently demonstrate deletion.

- [x] In `StorageChronicle.Tests/SnapshotMaintenanceTests.cs`, start each case with a newly saved enabled policy and eligible history. Remove `retention.token` or replace it with empty, non-hex, one-character, 31-character and 33-character values. Repeat damage between planning and removal using `AfterRetentionPlanned`.
- [x] Write an explicit policy format version atomically with new saves. Require exactly 32 ASCII hexadecimal characters for token-bearing formats before planning and under the write lock. Recognize existing unversioned T01 records using their token or revision-floor metadata. Never downgrade a damaged modern record to legacy because a field disappeared. Preserve proven valid legacy policies and pause unknown, inconsistent or ambiguous formats for explicit review.
- [x] Verify invalid policies show Paused, never auto-repair on load and leave snapshots, dependent reports and the last-applied marker unchanged. Test valid legacy and existing T01 records, valid new saves, revision overflow and recovery through a fresh preview and explicit save. Keep token values out of logs.

### T02

**Retry and sign-in safety** · [Repair §§2–4][repair]

- **Deliver** — Consume each retry before dispatch. Bind it to a sign-in and per-drive schedule generation. Coordinate schedule saves and result commits across processes.
- **Boundary** — No new recording service, interval changes or extra retries.
- **Accept when** — Simulate interruption after deletion, a stale retry 30 seconds after sign-in, an interval change during work and disable/re-enable with identical settings. No early replay. Valid retries still work. UI and dispatcher agree.

#### T02 non-blocking follow-up — Independent review of `86a0428`

T02 passed review. These items do not block T03. Address them in a small T02 addendum or before the T15 integration gate.

**R16 · Low — Keep an interrupted attempt when an older app saves**

- [ ] Use a legacy schedule and fail at T so a retry is issued. At T + 5 minutes let the retry worker set `deleted` and lose the process. Then save `1:480` the way app 0.2.1 does at T + 5 minutes 30 seconds and poll at T + 6 minutes. `Remove-SupersededLegacyClaim` in `scripts/diskjanitor/DiskJanitorSchedule.ps1` deletes the attempt, so `lastOutcome` and `<Drive>LastOutcome` revert to the earlier failure and nothing is logged. Without the save, recovery records "Interrupted: … progress is unknown" and logs it.
- [ ] Record the superseded claim as Interrupted and not retry-eligible, keep the newer legacy timer and log it, instead of deleting the attempt. Keep zero early callbacks and one regular check at the saved time plus the interval.

**Harness reliability — Do not abort the Dashboard suite on a slow close**

- [ ] `scripts/tests/Test-DashboardUi.ps1` waits 5 seconds after `CloseMainWindow()` and then calls `Kill()` unguarded. One review run under load stopped after 20 checks with "Access is denied" from `Kill()` on an exiting process, skipping the rest. Tolerate a process that is already exiting, then confirm it is gone, so a slow shutdown cannot hide later checks.

#### Completed T02 follow-up — Independent review of `c09a56b`

**Passed on `9264770`.** R13–R15 are fixed in `86a0428`. Preserve the R13–R15 shared fixtures in `scripts/tests/JanitorRetryCases.ps1` alongside every earlier regression. The next assignment is [T03](#t03).

**R13 · Medium — Never persist a schedule record the readers reject**

- [x] Enable System at 480 minutes and fail at T with a `TimeoutException` whose message is 299 × `x`, then U+1F600, then ` tail`. `Protect-DispatchText` in `scripts/diskjanitor/DiskJanitorSchedule.ps1` cuts at 300 UTF-16 code units and stores a lone high surrogate in `attempt.reasonText` and `lastOutcome`. Both strict readers then reject the record. The drive shows Paused and the T + 5 minute retry never runs. A control with the character away from the cut retries normally.
- [x] Truncate on whole characters and replace unpaired surrogates before persisting any outcome text. An exception message that already contains an unpaired surrogate (NTFS allows them in file names) must not pause the drive either. Consider checking that each record the dispatcher writes parses with its own reader before writing it.
- [x] Require that the record stays valid in both readers, the retry runs once at T + 5 minutes and the visible reason keeps a valid supplementary character. Keep rejecting damaged records written by others.

**R14 · Low — Align the two parsers' limits**

- [x] Add an unknown root field nested 32 arrays deep to an otherwise valid due retry. Windows PowerShell dispatched it while .NET reported Paused, because the PowerShell depth check allows one more level than .NET's `MaxDepth = 32`. With `1e400` or `-1e400` in an unknown field, PowerShell paused the drive while .NET reported a due retry.
- [x] Use the same depth limit and the same handling of out-of-range numbers in both readers. Add both vectors to the shared parity test. Require identical decisions, no early callback and agreement with the Dashboard and schedule tab.

**R15 · Low — Prevent an older app's saves from keeping a retry**

- [x] App 0.2.1 accepts this engine (still 2.1.0 with `cleanup-plan-v1`) and saves only `<Drive>Schedule` and `<Drive>LastAutomaticCheck`. With a legacy schedule, fail at T. An identical re-save, or a disable and re-enable with no poll between, kept the unbound retry because the derived `legacy:<Drive>:<0|1>:<M>` generation did not change. The retry still ran at T + 5 minutes.
- [x] Reject an unbound retry when `<Drive>LastAutomaticCheck` is newer than its issuing attempt's start, or make the engine refuse apps that cannot rotate the generation. At minimum, document that app and engine must be upgraded together. Require zero callbacks at T + 5 minutes after either old-app save, and keep valid retries working.

#### Earlier T02 follow-up — Independent review of `714f94a`

**Passed on `9dcc959`.** The R10–R12 fixtures below passed independent review. Preserve them alongside R1–R9.

**R10 · High — Keep legacy schedules working on the first poll**

- [x] Start Windows PowerShell 5.1 without a loaded JSON parser. Give System a 480-minute schedule with a due legacy QWord timestamp and no `ScheduleState`. Read status without writes, verify the precheck sees work and require one callback across two polls. Keep integer validation independent of lazily compiled JSON types.

**R11 · High — Match identifiers exactly and reject malformed Unicode**

- [x] Test embedded nulls in drive names, attempt states, retry IDs and generations. Reject invalid UTF-16 in keys or values without throwing, including lone surrogate escapes. Preserve a valid supplementary character. Require identical authorization decisions in Windows PowerShell and .NET, no early retry and no UI crash.

**R12 · High — Block retries when the regular deadline is unavailable**

- [x] Pair an otherwise valid due retry with a maximum FILETIME anchor. Verify read-only status, normal and quick dispatch, .NET timing and both UI surfaces. Require no advertised retry, zero callbacks for the affected drive, unchanged history and one callback for the independently due peer.

#### Earlier T02 follow-up — Independent review of `6700495`

The original R7–R9 cases passed on `714f94a`. Preserve the upgrade, raw JSON, deadline and concurrency fixtures alongside R1–R6.

**R7 · High — Preserve the last attempt's timing across upgrades**

- [x] Capture a synthetic record from the dispatcher at `ace0bc7` using a fake registry and worker. Enable System at 480 minutes without an explicit generation, disable Data, set sign-in to T − 1 day and `SystemLastAutomaticCheck` to T − 480 minutes. At T throw a timeout before deletion. Preserve the original JSON and compatibility values. The old generation is `legacy:1:480`. The existing upgrade test removes drive fields from a new record but retains `legacy:System:1:480`, missing the actual migration.
- [x] At T + 30 seconds the old dispatcher waited. On `6700495` the new dispatcher invoked a **Regular** worker and .NET reported T as the next deadline. Inspect `Get-DiskJanitorTimingAnchor` in `scripts/diskjanitor/DiskJanitorSchedule.ps1` and `EffectiveGeneration` / `TimingAnchorFor` in `StorageChronicle.Core/DiskJanitorSchedule.cs`. Preserve the applicable prior attempt as timing evidence only. Discard unattributed retries and keep newer saves, sign-in delays and drive ownership intact.
- [x] Require zero callbacks at T + 30 seconds and T + 5 minutes, even after reopening. With these aligned clocks both readers must show T + 480 minutes. Permit exactly one regular check then, with no duplicate on a repeated poll. Retain cross-drive rejection and valid current-generation retries. Keep a stable fixture with its source SHA so future tests exercise the original format.

**R8 · High — Reject ambiguous JSON consistently before dispatch**

- [x] Generate a valid first retry due at T + 5 minutes. Mutate the raw JSON text directly, one case per copy. Insert conflicting duplicate `ordinal` (2 then 1), `outcome` (`Cleaned` then `Failed`) or `drive` (`Data` then `System`) properties. Both readers accepted the final value. Also test an unquoted or single-quoted `ordinal` key, `"state":["Completed"]` and `"reason":["Regular"]`. PowerShell dispatched all four while .NET reported invalid state.
- [x] Align `ConvertFrom-DiskJanitorScheduleStateJson` and `ParseStateJson`. Enforce strict JSON syntax, unique decoded property names at the record, attempt and retry levels, and exact scalar types before values can be overwritten or coerced. Test both duplicate orders. Preserve independently trustworthy regular timing when only a retry is invalid. Pause an ambiguous schedule without falling back to legacy permission.
- [x] At the retry deadline every malformed case must yield zero callbacks and no advertised retry. Status, Dashboard and the schedule tab must agree with dispatch. Verify read-only queries leave the stored bytes unchanged. An unmodified control must still retry once when due.

**R9 · Medium — Handle timestamps that overflow deadline calculations**

- [x] In a synthetic retry record set both `startedFileTimeUtc` and `completedFileTimeUtc` to `2650467743999999999`, the maximum representable FILETIME. The reviewed PowerShell status query, .NET `ValidRetryFor`, Dashboard timing and schedule text all threw during date arithmetic. Also exercise an extreme regular anchor without a retry.
- [x] Guard retry additions, regular interval arithmetic, sign-in boundaries and display rounding before they overflow. Cover `Get-DiskJanitorValidRetry`, `NextCheckUtc` and their callers. Report invalid timing as paused or unavailable without throwing, wrapping, treating the drive as immediately due or silently rewriting history.
- [x] Test both sides of representable deadline boundaries for the 5- and 15-minute delays and the maximum regular interval. Require zero callbacks for the affected drive, one for an independently due second drive and no duplicate on a repeated poll. Confirm both UI surfaces remain usable and a valid control retains its expected deadline.

**T02 verification** — Run the Release build with warnings as errors, solution tests, Git whitespace checks and the isolated `Test-JanitorScheduling.ps1`, `Test-JanitorLifecycle.ps1`, `Test-JanitorEndToEnd.ps1`, `Test-DashboardUi.ps1`, `Test-EnrolledDriveUi.ps1` and `Test-JanitorLayout.ps1` harnesses under `scripts/tests`. Follow the ordering and safety rules above. Record counts, tested SHA and remaining limits in the handoff log.

#### Earlier T02 follow-up — Independent review of `ace0bc7`

**Regression coverage to preserve.** The original five R1 mutations and R2 cross-drive tests passed on `6700495`. R8 covers additional malformed records and R7 covers the upgrade regression. R3–R6 passed independent review. The checked items below describe the earlier work.

Use `scripts/tests/Test-JanitorScheduling.ps1` and `StorageChronicle.Tests/SchedulingPolicyTests.cs` for shared cases. Start with an isolated fake registry, a 480-minute interval and sign-in a day before T. Have a synthetic worker time out before deletion at T. Clone the resulting state for each mutation. Compare Windows PowerShell 5.1 dispatch, quick dispatch, read-only status and .NET timing using the same UTC inputs. Count callbacks by drive and reason. Never invoke a live cleanup worker.

**R1 · High — Reject contradictory or malformed retries**

- [x] In separate fixtures, change the first deadline to T + 5 seconds and poll at T + 10 seconds, remove the completion time, change the issuing outcome to `Cleaned`, replace `ordinal` with `[1]`, or rename it to `ORDINAL`. Poll the latter four at T + 5 minutes. All five dispatched during review. The last two also disagreed with .NET.
- [x] Align the JSON readers and `Get-DiskJanitorValidRetry` in `scripts/diskjanitor/DiskJanitorSchedule.ps1` with `ValidRetryFor` in `StorageChronicle.Core/DiskJanitorSchedule.cs`. Require exact property names and scalar types, a completed eligible failure with coherent timestamps, matching identity, reason and ordinal, and the correct deadline for that attempt. Reject ambiguous state without inferring permission from compatibility values.
- [x] Require zero early callbacks and no advertised retry for every invalid case. Preserve valid regular timing and history. Prove a valid retry runs once at T + 5 minutes and a second eligible retry once at T + 20 minutes, with no third retry. An earlier regular check still supersedes a retry.

**R2 · High — Bind authorization to the originating drive**

- [x] Give System and Data identical enabled legacy schedules. Anchor Data at T and prove it is idle at T + 5 minutes. Copy only `SystemScheduleState` into `DataScheduleState`. The reviewed dispatcher ran a Data retry because both schedules derived `legacy:1:480`.
- [x] Persist the canonical drive key with the issuing attempt and retry. Verify both against the independently selected drive when reading, claiming and committing. A missing or mismatched binding must never authorize early work. Preserve legitimate regular schedules and historical evidence when upgrading older records. Document compatibility and rollback.
- [x] Test a copied whole record and a transplanted retry alone across System, Data and an enrolled volume. Include both legacy and explicitly saved schedules. Require zero target retries, unchanged source state when evaluating the target, and one legitimate source retry when due.

**R3 · High — Retry only known transient failures before deletion**

- [x] Exercise `Test-DiskJanitorTransient` through the dispatcher. Windows errors 5 (access denied) and 87 (invalid parameter), and `PathTooLongException` all scheduled retries. Cover wrapped exceptions, unknown I/O errors, invalid settings and `UnauthorizedAccessException` too.
- [x] Classify by specific exception and native error code. Default unknown failures to ordinary cadence. Replace generic “locked” exceptions in positive fixtures with a real sharing or lock violation code. Retain timeout coverage. Require no retry for permanent failures, partial deletion or uncertain progress, even when the final exception looks transient.

**R4 · Medium — Report the outcome of the correct attempt**

- [x] Complete one check, then capture state inside the next worker before it returns. `DashboardSummary.DescribeLastCheck` combined the new start time with the previous success. Repeat with a schedule save during that worker and with interrupted recovery.
- [x] Associate each outcome with its own attempt and timestamp. Show a current attempt as in progress or unfinished until a matching result arrives. Show a recovered interruption accurately. A superseded worker must never appear as a new success or an active check under a different generation. Verify both Dashboard and DiskJanitor schedule text in `scripts/tests/Test-DashboardUi.ps1`.

**R5 · Medium — Isolate retry maintenance failures by drive**

- [x] Disable System, seed a stale `SystemNextRetry`, make its deletion throw an I/O error and leave Data due. The reviewed poll aborted before Data ran. Also inject a failed state write while clearing a disabled drive's retry.
- [x] Handle each drive's maintenance failure independently in `Clear-DisabledDiskJanitorRetries` and its callers, including the production precheck. Skip the affected drive safely, log a diagnostic and continue with independently authorized drives. Preserve shared lock requirements. Assert zero System callbacks, exactly one Data callback, no duplicate on repeat polling and safe recovery after the error clears.

**R6 · Medium — Preserve legacy attempt history after saving**

- [x] Start with a legacy schedule, last attempt, last successful check and outcome, with no versioned state. Save a different interval and reopen. The reviewed app lost the displayed attempt time even though the outcome survived.
- [x] Preserve the historical timestamp and matching outcome through both `DiskJanitorScheduleStore.Save` and `Save-DiskJanitorSchedule`, serialization and reload. Keep history separate from the new timing anchor. Never invent a session, attempt ID or retry authorization for legacy history. Verify repeated saves, disable/re-enable, missing history and a failed last attempt after an earlier success. Check both UI surfaces.

### T03

**Immediate history refresh** · [Chart §§0–1][chart]

- **Deliver** — Trace recording through SQLite and WPF. Explicitly update the selected series, marker, count and table after commit. Separate save feedback from reload errors.
- **Boundary** — No chart redesign, schema migration or automatic recording.
- **Accept when** — Without restarting, resizing or switching tabs, see 26 → 27 → 28 readings and correct marker IDs. Test equal values, partial saves, stale reads and a display retry that inserts nothing.

#### T03 non-blocking follow-ups — Independent review of `1703e15`

**Done / Passed on `1d5870a`.** R1–R8 passed [independent review](#t03-final-review). The next assignment is [T04](#t04). Address R9 and R10 separately before the T15 integration gate. Neither blocks T04.

**R9 · Low — Keep diagnostic failures from stalling a recording**

- [ ] In `StorageChronicle.Core/FreeSpaceHistory.cs`, isolate failures from the optional `FreeSpaceRecording.Trace` callback. In the sandbox, `DashboardFixture.Log` can throw during a file append. A failure at `ready` can leave a finished drive marked as waiting. A failure at `writing` can leave the write turn occupied. A failure at `written` can hide a successful save. Always release waiting and writer state and wake other drives. Preserve actual save errors and expose diagnostic failures separately.
- [ ] Add bounded regressions with E: selected and F: already waiting. Inject an `IOException` on E: at each stage in separate runs. Verify completion, one outcome and one committed row per successful drive, no overlapping writes, and no loss of the R8 ordering guarantees. The installed app leaves the hook unset.

**R10 · Low — Make window startup and drive selection failures diagnosable**

- [ ] In `scripts/tests/Test-DashboardUi.ps1`, wait for a valid sandbox window and Dashboard controls with a bounded timeout. Handle transient windows and early process exit. Never pass a zero handle to UI Automation. Report the scenario, elapsed time, handle and process state on failure.
- [ ] In `scripts/tests/DashboardHistoryCases.ps1`, make `Select-HistoryDrive` fail the affected case if the requested drive is still unconfirmed at the deadline. Capture requested and actual selections, chart drive, foreground and focus state. Release gates and close the sandbox even on failure. Exercise missed selection and startup failures, then repeat R2 and R8 and run the full Dashboard suite. Keep existing assertions. The cause of the intermittent selection changes remains unconfirmed.

#### Completed T03 follow-up — Independent review of `6ef1426`

**Resolved in `1703e15` and verified on `1d5870a`.** See the [original review](#t03-r7-r8-review), [implementation handoff](#t03-r7-r8-handoff) and [verification record](docs/VERIFICATION_free-space-history.md). Preserve the R1–R8 regressions, including `Invoke-QueuedWritersFollowLatestSelection` in `scripts/tests/DashboardHistoryDriveCases.ps1`.

**R7 · Medium · Required Release build fails on a fresh compilation**

- [x] On .NET SDK 10.0.403, restore and run `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror --no-incremental`. Expect exit 0 and zero warnings. At `6ef1426` this exits 1 with CS8714 in `StorageChronicle.Tests/DashboardTests.cs:943`, function `Snapshot(string folder)`. An incremental build can reuse outputs and hide the error.
- [x] Make the filename key selector return a non-null string for each enumerated file. Passing `Path.GetFileName` directly infers a nullable dictionary key. The trailing null suppression on the dictionary does not satisfy the key constraint. Preserve the case-insensitive comparer, byte comparison and full inventory. Keep compiler checks enabled.
- [x] Verify the fresh warnings-as-errors build before running focused and full tests. Record SDK, actual command and exit code. Do not rely on a build that skipped compilation.

**R8 · Medium · A queued writer can delay the newly selected drive**

- [x] Seed one reading each on E:, F:, G: and Z: in the WPF sandbox. Select E:. Hold `write-F`, `probe-G`, `write-G`, `probe-Z` and `write-Z`. Record once. Wait for E:'s new marker, F: inside its write and both held probes. Release `probe-G` so G: queues behind F:. Select Z:, release `probe-Z` and let Z: queue while F: is still held. Release `write-F`. Observe which write gate is reached first. In three review runs G: entered first. Even with `write-Z` released, Z: kept its old row count and marker until G: was released.
- [x] Inspect `FreeSpaceRecording.Work`, `MayWrite` and `Prioritize` in `StorageChronicle.Core/FreeSpaceHistory.cs:182,247,296–313`. Eligibility is checked before `_writeGate.Wait()`. A selection change wakes monitor waiters but cannot revoke an earlier decision for a worker already queued on the semaphore. Honor the latest verified selection when granting the next write. Let an in-flight write finish. Avoid holding the writer slot while waiting for another drive's turn.
- [x] Add a deterministic state regression that observes admission to the queue and a WPF regression with bounded gates. After F: finishes, Z: must write and display its exact stored ID, count, latest label and table row while G: remains held. Release all holds in cleanup. Verify one new row per distinct successful drive, no starvation or duplicate inserts, a single final announcement and Record re-enabled. Repeat after a selection change to an absent or failing drive.
- [x] Rerun focused and full .NET tests and the isolated Windows UI suites sequentially. Preserve the original 26 → 27 → 28 case, recovery, focus and configuration checks. Update verification evidence and this tracker with the implementation SHA, counts, skips, failures and exit codes. Request a fresh independent review before T04.

#### Earlier T03 follow-up — Independent review of `7bb8d69`

**Reviewed at `62ca85f`.** The original R5–R6 scenarios passed. See R7–R8 above for outstanding work. The original checklist below records the previous assignment. The [verification record](docs/VERIFICATION_free-space-history.md) and [implementation handoff](#t03-r5-r6-handoff) describe the WPF cases in `scripts/tests/DashboardHistoryDriveCases.ps1` and the earlier intermittent focus failure.

**Resume T03 with R5, then R6.** The original R1–R4 scenarios passed. R5 extends R2 to reassigned drive letters. R6 covers a configuration failure before the R4 resolver runs. Preserve the passing cases. See [the latest independent review](#t03-r5-r6-review) for evidence. T04 waits for a fresh review of both fixes.

**R5 · Medium — Prioritize the selected drive after Windows reassigns letters**

- [x] Reproduce in the WPF sandbox with two enrolled USB profiles. A has saved mount E: and resolves to F:. B has saved mount F: and resolves to E:. Seed one reading per current mount and select E:. Hold both probes and both writes with the existing history gates. Release only `probe-E`. On `7bb8d69`, E: cannot reach its write. After releasing `probe-F`, the first write reached is `write-F`.
- [x] In `StorageChronicle.Core/FreeSpaceHistory.cs`, inspect the `FreeSpaceRecording` constructor, `Prioritize`, `Work` and the priority wait. A promotion based on `MountHint` currently survives resolution to the wrong drive. Track the latest selection and reevaluate priority when each verified mount resolves and when the user changes drives. A stale hint must neither reserve a write for another drive nor keep the selected drive waiting. Preserve identity checks, serialized SQLite writes and one attempt per distinct connected mount. Let the remaining work finish if the selected drive is absent or fails.
- [x] Add state and WPF regressions. While F: remains held, wait for `write-E`, release it and verify E:'s new SQLite row ID matches the last canvas marker, count, latest label and first table row. The request must still be active and F:'s row count unchanged. Release F: and verify exactly one new row per drive and one final announcement. Also cover a single reassignment to a letter with no matching hint and selection changes during a held lookup. Use bounded gate waits and release holds in cleanup.

**R6 · Medium — Surface invalid enrolled-drive configuration before resolving mounts**

- [x] Exercise the actual file-loading path in an isolated sandbox. Start with a valid `config/drives.json` containing an Extra profile, then remove its volume identity. `DriveProfileSet.Load` rejects the file in `StorageChronicle.Core/DriveProfile.cs`. `DashboardData.Drives` in `StorageChronicle.App/DashboardViewModel.cs` catches the error and silently returns defaults. Direct calls to `RecordingCandidates.FromProfiles` and the scripted `DashboardFixture.Candidates()` branch bypass this failure.
- [x] Preserve strict validation. Distinguish an absent file, where normal defaults apply, from invalid or unreadable configuration. Carry the load failure through Dashboard display and `PlanRecording` to visible recording feedback. Explain that enrolled drives could not be loaded and identify any limited fallback scope. Report only verified outcomes. Never imply complete coverage, invent an unavailable-drive count, trust a rejected profile's old letter, or rewrite the file or its backup.
- [x] Test absent, valid, missing-identity and malformed files through the production loader with synthetic probes and temporary SQLite. Verify the warning and final feedback in WPF, including after unrelated panel refreshes. Check that invalid profiles cause no probe or insert under an unverified mount, safe recordings are counted accurately and the configuration stays byte-identical. Restore a valid fixture and verify the warning clears on a successful reload. Keep the existing valid-but-disconnected profile cases passing.

**Verification and handoff**

- [x] Start with failing regressions in `StorageChronicle.Tests/DashboardTests.cs` and the sandboxed Dashboard UI suite. Preserve 26 → 27 → 28, R1–R4, the combined recovery case and duplicate protection. Update [the verification record](docs/VERIFICATION_free-space-history.md) with before/after evidence for both fixes, especially the distinction between profile loading and mount resolution.
- [x] Run restore, the Release build with warnings as errors, focused Dashboard tests, full solution tests, `scripts/tests/Test-DashboardUi.ps1`, affected Windows harnesses and both Git whitespace checks. Record executed counts, failures, skips, exit codes and limitations. Confirm the new WPF cases ran.
- [x] Commit fixes, regressions and verification evidence locally. In a separate tracker commit, update the checklist, board, implementation SHA and handoff log. Leave T03 Partial if any required check remains unverified. Otherwise mark Done with review Pending. Stop before T04.

#### Completed T03 follow-up — Independent review of `c1e9819`

**Original R1–R4 cases passed on `7bb8d69`.** See [the original review](#t03-independent-review), [the implementation handoff](#t03-follow-up-handoff) and [the verification record](docs/VERIFICATION_free-space-history.md). The WPF cases live in `scripts/tests/DashboardHistoryReviewCases.ps1` with gate helpers in `DashboardHistoryCases.ps1`. R1 and R3 were reproduced on `c1e9819`. The implementer also reversed each fix in turn to verify that the corresponding new tests failed.

**R1 · High — An older read can falsely report recovery**

- [x] Reproduce in the sandbox with one C: reading. Hold a Refresh result after it has read that row. Record a second reading, let the insert commit, then fail the post-save reload. Verify that **Retry display** appears. Release the older result. The current app displays “History reloaded.” and hides Retry while SQLite has two rows and the canvas still shows only `m:1`.
- [x] Fix `HistoryLoadTracker` in `StorageChronicle.Core/FreeSpaceHistory.cs` and `ReloadHistoryAsync` / `HistoryShown` in `StorageChronicle.App/DashboardControl.xaml.cs`. Invalidate pre-commit results and errors when a save commits, even if the newer read fails. Only clear pending recovery when a current read confirms the committed sample ID for the correct drive. Preserve the warning and retry action until then.
- [x] Extend `DelayedAndOutOfOrderReadsNeverReplaceNewerHistory` in `StorageChronicle.Tests/DashboardTests.cs`. Its `TryApply(older)` assertion currently permits an older result after a newer failure. Distinguish ordinary overlapping reads from a read that predates a commit. In WPF, release both stale success and stale error callbacks. Neither may clear or replace the warning. Retry must show the second marker, label, count and table row with exactly two rows still stored.

**R2 · High — A slow secondary drive delays the selected drive**

- [x] Give C: and D: one reading each, select C: and hold D:'s write open after C: commits. In `DashboardControl.xaml.cs`, `RecordAsync` awaits all of `RecordNow` before reloading. `FreeSpaceRecorder.Record` processes mounts sequentially. The selected drive can also be delayed when it comes last in the list.
- [x] Make the selected drive's committed result available to the UI immediately, independently of slower probes, writes and unrelated panels. Use the verified stored sample and reconcile with SQLite, or an equivalent safe path. Keep I/O off the UI thread. Show remaining work as pending and finalize the per-drive totals once. Prevent duplicate activation until the whole request finishes.
- [x] Use a controllable per-drive delay in the sandbox. Assert the new marker ID, summary, count and table **before releasing the slow drive**. Repeat with D: selected and C: delayed, then change selection during recording. Keep the user's current selection, update the correct series and verify one row per successful drive even if the slow drive fails.

**R3 · Medium — Retry display can report the wrong attempt**

- [x] Save attempt A and fail its reload. Let attempt B fail every write, then click **Retry display**. The chart recovers A but the feedback reports B's failure followed by “History reloaded.” Automation reports `state=Displayed` with `saved=0`.
- [x] In `RecordAsync` and `HistoryShown`, keep the pending committed outcome, drive and sample IDs together. Currently `_lastRecording` is overwritten while `_savedNotDisplayed` still refers to A. Keep B's failure distinct from A's recovery. A later failed attempt must never discard an unresolved successful save.
- [x] Verify the recovered marker, timestamp, bytes and feedback all identify A. B must remain a failed write. Assert no additional insert on retry, no false success for B and no duplicate recording announcement.

**R4 · Medium — Additional drives can disappear from the results**

- [x] Test the production profile-to-mount resolution path in `RecordNow` using an injected resolver. For an enrolled Extra drive, `VolumeIdentity.FindMount` may return null or throw a `Win32Exception`. The current `.OfType<string>()` drops missing mounts, and an exception during list construction can prevent other drives from being recorded. The scripted mount list bypasses this step.
- [x] Resolve profiles individually. Retain a safe display name and reason for each unavailable or failed lookup. Continue with the remaining drives, deduplicate connected mounts and preserve volume identity checks. Never substitute a disconnected drive's old letter or store a fabricated zero.
- [x] With C:, D: and a synthetic enrolled USB drive, exercise a missing mount, a throwing resolver and a duplicate mount. Verify that C: and D: each save once, the skipped USB is named with its reason, totals account for the skipped profile and no duplicate or unavailable reading is inserted.

**Verification and handoff**

- [x] Add failing cases first. Use isolated SQLite, synthetic profiles and deterministic synchronization in `scripts/tests/DashboardHistoryCases.ps1`. Keep the existing 26 → 27 → 28 regression and verify actual canvas markers against stored row IDs. Avoid timing thresholds tied to one machine.
- [x] Run the Release build with warnings as errors, focused Dashboard tests, full solution tests, `scripts/tests/Test-DashboardUi.ps1`, other affected Windows harnesses and both Git whitespace checks. Record actual discovery, counts, skips, failures and exit codes. Update `docs/VERIFICATION_free-space-history.md` with before/after evidence and limits.
- [x] Commit the implementation and regressions locally, then update this card, board and handoff log in a separate commit. Leave review Pending for a fresh independent review. Keep T03 Partial if any required check remains unverified. Stop before T04.

### T04

**Readable chart and overlapping points** · [Chart §2][chart]

- **Deliver** — Improve responsive ticks, grid, units, latest marker, signed delta, precise timestamps, accessible point inspection and gap handling.
- **Boundary** — No navigation gestures, new History tab or recording worker.
- **Accept when** — Test constant values, close timestamps, two readings weeks apart and missing data. Every overlapping reading remains inspectable by keyboard. No fabricated connecting line.

### T05

**Range and navigation controls** · [Chart §§2–3][chart], [Roadmap §4][road]

- **Deliver** — Add time presets and custom ranges, zoom, pan, reset, Follow latest and return-to-latest. Query per drive before paging. Preserve user selection.
- **Boundary** — No interval investigation or background sampling.
- **Accept when** — A quieter drive remains visible after 2,000 newer observations on another. Follow advances only when enabled. Pan, zoom and filtering never write measurements.

### T06

**Dedicated History workspace** · [Chart §3][chart], [Roadmap §4][road]

- **Deliver** — Extract the shared chart into a History tab with a compact Dashboard entry point, expansion, responsive layout and retained per-drive view state.
- **Boundary** — Keep snapshot and Janitor workflows intact. No new storage format.
- **Accept when** — Navigate both ways with the same drive and range. Verify controls and current reading at 850 × 600, 1120 × 760 and maximized. Comparison controls return on their own tabs.

### T07

**Independent measurement storage** · [Roadmap §2][road]

- **Deliver** — Implement a durable observation store with source keys, verified volume identity, separate space metrics and idempotent endpoint migration. Switch history reads and successful snapshot saves.
- **Boundary** — No background scheduling or automatic measurement pruning.
- **Accept when** — Three snapshots and four explicit observations yield ten readings after two migrations. Removing two snapshot inventories preserves all ten. Test interrupted upgrade, letter reuse and quota differences.

### T08

**Automatic recording engine** · [Roadmap §3][road]

- **Deliver** — Build the opt-in per-volume probe and timing logic with fake providers, sign-in/resume coalescing, failure diagnostics, bounded retries and deduplication.
- **Boundary** — No task registration, UI, file enumeration or cleanup engine invocation.
- **Accept when** — Use a fake clock for sleep, duplicates, locked database, offline media and disabled state. One scheduled slot writes at most once. Deliberate manual clicks remain separate.

### T09

**Recording settings and background operation** · [Roadmap §3][road]

- **Deliver** — Add per-drive settings, health and next-run display. Wire quiet closed-app recording with explicit consent and upgrade-safe registration.
- **Boundary** — Never modify Janitor permissions, timers or retries. No waking the machine.
- **Accept when** — Test every combination of recording and cleanup enabled/disabled. With the app closed and cleanup off, history grows once per due slot with no cleanup calls or visible console. Use a VM for registration.

### T10

**Statistics and coverage** · [Roadmap §§4, 7][road]

- **Deliver** — Compute observed endpoints, extrema, gains, declines, consumption rates, daily ranges, gap duration and coverage. Add metric and source filters.
- **Boundary** — No forecasting or event notifications.
- **Accept when** — Compare against hand-calculated irregular fixtures. Exclude unknown periods from duration claims. Do not mix quota and total-free metrics. Show unavailable for insufficient evidence.

### T11

**Significant events and thresholds** · [Roadmap §5][road]

- **Deliver** — Detect configurable losses, recoveries, sustained declines, crossings, lows and missing observations. Group repeated incidents and distinguish historical thresholds from reference lines.
- **Boundary** — No cleanup triggers or external alerts.
- **Accept when** — A long gap never proves a 30-minute event. Boundary crossings show uncertainty. Repeated refreshes create no duplicate incidents or cleanup actions.

### T12

**Janitor events on the timeline** · [Roadmap §§2, 5][road]

- **Deliver** — Link manual and scheduled runs, deferrals and interruptions to interval markers. Display details, measured before/after values and separately reported file bytes.
- **Boundary** — No rerunning cleanup, double recording or assuming causal attribution.
- **Accept when** — Matched events appear once. A failed final probe stays unknown. Expired details leave observations intact. Unrelated concurrent writes cannot be described as cleanup gains.

### T13

**Select and investigate a period** · [Roadmap §6][road]

- **Deliver** — Add interval selection, compatible snapshot-pair choice and links to comparisons, coverage, shadow data and reconciliation. Show requested versus actual evidence windows.
- **Boundary** — No automatic scans, speculative diagnoses or Investigator ranking.
- **Accept when** — Test matching, mismatched and absent pairs. Explain residuals without double counting. Ask before expensive comparisons. Missing historical evidence remains explicit.

### T14

**Export, notes and history management** · [Roadmap §7][road]

- **Deliver** — Add scoped CSV/JSON export, chart image export, bookmarks, private annotations and reversible exclusion of erroneous readings. Show export scope and omissions.
- **Boundary** — No automatic pruning, raw-data rewriting, forecasting or cloud upload.
- **Accept when** — Round-trip exact times, units and unknowns in exported data. Confirm private fields are omitted by default, image scope matches the view and undo restores statistics.

### T15

**History integration and performance gate** · [Chart §4][chart], [Roadmap §8][road], [Repair §5][repair]

- **Deliver** — Exercise T01–T14 together. Benchmark dense and sparse histories, migration, chart latency, background isolation and accessibility. Fix focused integration regressions and report evidence.
- **Boundary** — No new feature work or public release.
- **Accept when** — Full Windows gate passes. Record exact tested SHA, actual metrics, outstanding hardware checks and any reopened IDs. Verify no cleanup side effects with recording on.

## Phase 2 — Storage Investigator

### T16

**Investigation models and coordinator** · [Investigator §§0–1][inv]

- **Deliver** — Define immutable evidence, request, observation, finding and result types. Add cancellable, bounded detector orchestration with progress and partial outcomes.
- **Boundary** — No production detectors, content reads, UI or deletion paths.
- **Accept when** — Fake detectors prove bounded work, cancellation, failure isolation and evidence references. Incomplete results never imply a clean drive.

### T17

**Risk and recovery accounting** · [Investigator §1][inv]

- **Deliver** — Implement deterministic protection precedence, separate confidence and deletion risk, and deduplicated estimates by volume and physical identity.
- **Boundary** — No AI scoring or permission grants.
- **Accept when** — A verified backup remains protected. Overlapping detectors, hard links, unknown allocations, compressed files and replaced volumes cannot inflate estimates.

### T18

**Quick and Standard inventories** · [Investigator §2][inv]

- **Deliver** — Implement Quick from stored evidence and Standard from explicit scoped metadata collection. Add freshness, skipped areas, identity checks, paging and cancellation.
- **Boundary** — No deep hashing, archive reads or out-of-scope traversal.
- **Accept when** — Quick performs no new enumeration. Standard respects roots, redirects, links, access denial, remounts and cancellation. Verify fixture contents unchanged.

### T19

**Disposable-category detectors** · [Investigator §2][inv]

- **Deliver** — Add provider-specific cache, temporary file, unfinished download, dump and diagnostic log detection. Include consequences, activity checks, evidence and limitations.
- **Boundary** — No blanket extension deletion, automatic changes to exclusions or cleanup.
- **Accept when** — Active downloads and locked files stay protected. Known disposable content has evidence and regeneration costs. Age alone grants no eligibility.

### T20

**Investigator tab and results UI** · [Investigator §2][inv]

- **Deliver** — Build scope, mode, start/cancel, coverage, virtualized results, evidence detail and risk-separated totals. Expose only implemented actions.
- **Boundary** — No cleanup handoff, fake results or AI dependency.
- **Accept when** — UI works offline without an engine. Exercise empty, partial, large and stale results, narrow layouts, keyboard navigation and drive switching during a run.

### T21

**Deep duplicate verification** · [Investigator §3][inv]

- **Deliver** — Implement Deep opt-in, byte/time limits, size grouping, sample hashes, full digest and streaming equality checks. Revalidate metadata and identities before and after reads.
- **Boundary** — No archive expansion, automatic survivor choice or deletion.
- **Accept when** — Equal samples with different middles are rejected. Preserve backups, independent copies and hard-link accounting. Cancellation and budget exhaustion stop I/O cleanly.

### T22

**Archives, installers and downloads** · [Investigator §3][inv]

- **Deliver** — Compare ZIP manifests and contents with extracted trees under budgets. Flag superseded installers and forgotten downloads using multiple signals. Use an inventory interface for software evidence.
- **Boundary** — No extraction to user folders, executing installers or deleting originals.
- **Accept when** — Test partial matches, unsafe archive paths, unsupported encryption, excessive expansion, offline recovery media and paused downloads. Explain inconclusive findings.

### T23

**Application ownership and leftovers** · [Investigator §4][inv]

- **Deliver** — Provide the real read-only application inventory and ownership resolver. Correlate verified versions and installation roots with possible leftovers and obsolete datasets.
- **Boundary** — Do not run uninstallers, elevate or infer disuse from missing inventory.
- **Accept when** — Test portable apps, shared runtimes, side-by-side SDKs, user documents and ambiguous owners. Retain private data and expose uncertainty.

### T24

**Development artifacts** · [Investigator §4][inv]

- **Deliver** — Use project structure, manifests and toolchain evidence to identify potentially reproducible outputs, package caches and obsolete environments. Include recovery costs.
- **Boundary** — Never run project scripts or assume a directory name proves disposability.
- **Accept when** — Protect custom source directories, unpublished binaries, private dependencies, local configuration and environments with unrecorded packages.

### T25

**Historical decline attribution** · [Investigator §5][inv]

- **Deliver** — Connect History’s selected period to Investigator. Correlate observed growth, offsets, capacity, coverage, shadow and cleanup evidence. Separate explanation from eligibility.
- **Boundary** — No repeat implementation of T13, unrequested inventory or recurring classification.
- **Accept when** — Use the 8 GiB fixture. Account for 3.8 + 2.1 + 1.3 GiB and a 0.8 GiB residual. Show the actual comparison window and never label the residual removable.

### T26

**Recurring growth and regeneration** · [Investigator §5][inv]

- **Deliver** — Identify multiple growth and recovery cycles tied to a verified provider. Show rate, coverage, regeneration cost, competing explanations and possible settings changes.
- **Boundary** — No extrapolation across sparse gaps or automatic cleanup rules.
- **Accept when** — Two observed cycles can support a recurrence finding. One isolated decline, sparse gaps and replacement volumes cannot. Show evidence behind the estimate.

### T27

**Preferences and protection manager** · [Investigator §6][inv]

- **Deliver** — Add transactional per-user decisions, scoped protections, intentional backups, temporary ignore, undo, expiry and a manager. Explain conflicts with existing Janitor rules.
- **Boundary** — Never infer permission from behavior or silently alter scheduled rules.
- **Accept when** — Test folder boundaries, identifier changes, expiry, two users, corruption, remount and restart. Protections win and damaged state pauses actionable proposals.

### T28

**Recovery target planning** · [Investigator §7][inv]

- **Deliver** — Build Conservative, Balanced and Extensive proposals for bytes to recover or desired free space. Rank by downside, regrowth, confidence and allocation. Expose every exclusion.
- **Boundary** — Planning only. No engine execution or silent expansion to reach a goal.
- **Accept when** — 15 GiB requested with 8.4 GiB eligible shows a 6.6 GiB shortfall. Test unknown free space, already-met targets, duplicate copies, integer overflow and changed protections.

### T29

**Safe DiskJanitor handoff** · [Investigator §7][inv]

- **Deliver** — Request a fresh engine-owned preview. Intersect verified identities, revisions, metadata and consent. Recheck protections, retain exclusions and use normal Janitor confirmation.
- **Boundary** — No arbitrary paths, manufactured approvals, bypasses or recurring rule creation.
- **Accept when** — Isolated fixtures prove unrelated, replaced and newly protected items survive. No engine means read-only. Cancellation deletes nothing. Only approved fixture identities may disappear in an isolated execution test.

### T30

**Offline conversational queries** · [Investigator §8][inv]

- **Deliver** — Implement bounded typed queries, local evidence lookup, deterministic natural-language templates and links for supported questions. Include interval, growth, finding and target queries.
- **Boundary** — No model dependency, network, raw SQL, shell or direct filesystem operations.
- **Accept when** — With networking blocked, answer the guide’s example questions from evidence. Ask for ambiguous scope and reject unknown IDs or requests to execute cleanup.

### T31

**Optional local and cloud providers** · [Investigator §8][inv]

- **Deliver** — Implement optional provider adapters, consent UI, minimum redacted payloads, OS credential protection, deterministic fallback and evidence validation. Keep external access gated pending T32.
- **Boundary** — No real user-data transmission, automatic cloud fallback or model control of tools.
- **Accept when** — Mock providers prove local-only mode, denial, timeout and malformed output are safe. No credentials enter logs. A user without any provider retains T30 functionality.

### T32

**AI privacy and adversarial review** · [Investigator §8][inv]

- **Deliver** — Independently exercise redaction, consent boundaries, hostile metadata, answer validation and side-effect isolation. Repair failures and document residual risks before exposing provider options.
- **Boundary** — No real secrets, live uploads or widening the query allowlist to satisfy a model.
- **Accept when** — Capture fake payloads. No private paths, raw content or hashes escape. Fabricated IDs, wrong totals and injected instructions cannot change permissions, start work or replace verified evidence.

### T33

**Full Investigator integration gate** · [Investigator §9][inv]

- **Deliver** — Run the integrated synthetic fixture across both volumes, all modes, preferences, historical attribution, target planning, handoff and optional AI. Measure resource use and document evidence.
- **Boundary** — No feature expansion, deployment, real cleanup or public release.
- **Accept when** — Run the full gate. Record counts, latency, memory, bytes read, cancellation, accessibility and remaining gaps. Verify subject-file integrity across investigation and protected survivors after fixture-only cleanup.

## Session handoff log

Append one entry per attempt or independent review. Keep prior entries. Use synthetic evidence only. Record any failed checks, the exact next test or implementation step for unfinished work, and the branch containing the commits.

```text
Date / task / owner / branch / starting SHA
Status / implementation SHA or checkpoint / review status
Behavior changed and files touched
Commands and observed pass, fail, skip counts
Limits, outstanding risks or blocker
Next step under this ID or next eligible ID
Independent reviewer, reviewed SHA and findings if applicable
```

```text
2026-12-15 / T01 / Antigravity / main / f834014
Done / 1b4bba5 / Pending
Validated all required retention fields (enabled flag, age limit, minimum per root, positive revision, and optional hex token) before planning and under the SQLite immediate write lock; added typed RetentionAuthorizationState (Unconfigured, Disabled, Enabled, Invalid) with pause reasons and preserved valid numeric limits for review; prevented revision overflow or corruption from reviving earlier authorizations via revision floor and per-save cryptographic token; updated Snapshot Manager to display paused policies without auto-repair or auto-enabling and MainWindow post-save status reporting; added 35 unit test cases and 11 UI checks. Files: StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs, StorageChronicle.App/SnapshotManagerControl.xaml.cs, StorageChronicle.App/MainWindow.xaml.cs, StorageChronicle.Tests/SnapshotMaintenanceTests.cs, scripts/tests/Test-SnapshotManagerUi.ps1
Pre-fix reproduction: IncompleteOrMalformedRetentionPolicyPreservesAllHistory failed 2/2 on f834014 (30d/10 missing retention.minimumPerRoot removed 1 snapshot and 2 reports; 3650d/1 retention.maxAgeDays='bad' removed 3 snapshots and 4 reports). Post-fix: dotnet restore StorageChronicle.slnx (exit 0); dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 (0 errors, 0 C# warnings, 4 offline NU1900 audit warnings); dotnet test StorageChronicle.slnx -c Release --no-build (288 passed, 0 failed, 0 skipped; 253 baseline + 35 new); Test-SnapshotManagerUi.ps1 (34 passed, 0 failed); Test-JanitorLayout.ps1 (0 failed); git diff --check (exit 0).
Limits/risks: Offline NuGet audit emits NU1900 without network access; README/VERIFICATION_v0.2.2.md documentation updates and full verify-release-candidate.ps1 gate remain scheduled for T02/T15; independent review pending.
Next eligible ID: T02
Independent review: Pending
```

#### 2026-12-15 · T01 independent review · Codex

- **Changes requested** on `1b4bba5`, reviewed with tracker commit `82595d2` on local main. This supersedes the previous entry's Pending review and T02 handoff.
- **Passed** — Release build with zero warnings and errors (NuGet audit disabled for this run), 288/288 .NET tests, 34/34 isolated Snapshot Manager UI checks and `git diff --check`. Both original corruption cases passed.
- **Additional checks** — A delayed sandbox preview allowed unreviewed limits to be saved and the next scan removed snapshot #1. A one-character or missing token on a newly saved policy left retention enabled. These were separate review probes. Add them to the permanent suites.
- **Next step** — Resume [T01](#t01) with the stale-preview regression. Complete both findings before requesting another review. No live data was used for the deletion test.

```text
2026-12-15 / T01 (follow-up) / Antigravity / main / acdc935
Done / d04537e / Pending
Fixed both findings from the independent review of 1b4bba5: (1) Added RetentionPreviewCoordinator to bind every async retention preview to its immutable RetentionPolicy draft, repository/refresh context, and monotonic request generation; wired SnapshotManagerControl to invalidate on edits, toggles, refresh, attach, newer requests, and failures, ignore stale/out-of-order completions and errors (including editing away and back), revalidate immediately before saving, persist exact reviewed values, and keep explicit disabling available without a preview; (2) Added explicit retention.formatVersion='2' written atomically on SaveRetentionPolicy (cleaning unknown retention.* keys while keeping retention.lastAppliedUtc), enforced exact 32-char ASCII hex token and revisionFloor>=revision validation before planning and under the SQLite immediate write lock for both versioned v2 and unversioned T01 records without downgrading damaged modern records to legacy, preserved proven valid v0.2.1 legacy policies, paused unknown/inconsistent formats, and redacted tokens in RetentionAuthorization.PrintMembers. Files: StorageChronicle.Core/RetentionPreviewCoordinator.cs, StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs, StorageChronicle.App/SnapshotManagerControl.xaml.cs, StorageChronicle.Tests/SnapshotMaintenanceTests.cs, scripts/tests/Test-SnapshotManagerUi.ps1
Pre-fix reproductions against 1b4bba5: (1) Finding 1 UI regression in Test-SnapshotManagerUi.ps1 failed 7 checks — stale 30/10 preview enabled Save for modified 1/1 draft (savedEnabled=1), and third scan deleted snapshot #1 (ids=2,3) and comparison #1 (comparisons=0); editing away and back to 30/10 also failed; (2) Finding 2 .NET regressions (EveryInvalidOrMissingRetentionFieldPausesWithoutDeleting and DamageAfterPlanningStopsRemovalUnderWriteLock) failed 9/44 — missing-token, one-char-token, 31-char-token, 33-char-token, and missing-revision-floor remained Enabled pre-plan and were not rejected as invalid under the write lock. Post-fix on d04537e: dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 -warnaserror -p:NuGetAudit=false (0 warnings, 0 errors); dotnet test StorageChronicle.slnx -c Release --no-build (314 passed, 0 failed, 0 skipped; 288 prior + 26 new including RetentionPreviewCoordinatorRejectsStaleOutOfOrderRevertedAndCrossContextPreviews and ModernSavesWriteFormatVersion2ValidLegacyAndT01RecordsWorkAndTokensStayRedacted); Test-SnapshotManagerUi.ps1 (57 passed, 0 failed); Test-JanitorLayout.ps1 (0 failed); git diff --check / git diff --cached --check (exit 0).
Limits/risks: Offline NuGet audit disabled (-p:NuGetAudit=false) for clean -warnaserror verification; full verify-release-candidate.ps1 gate and README/VERIFICATION_v0.2.2.md documentation remain for later integration; UI stale-preview harness holds BEGIN EXCLUSIVE via a disposable Python SQLite barrier rather than injecting production test hooks.
Next step: Awaiting fresh independent review of T01 (d04537e) before proceeding to T02.
Independent review: Pending
```

#### 2026-12-15 · T01 follow-up review · Codex

- **Changes requested** on `d04537e`, reviewed with tracker commit `29eec0d` on local main. This supersedes the pending review above.
- **Passed** — Release build with warnings as errors and NuGet audit disabled, 314/314 .NET tests, isolated Snapshot Manager UI and Janitor layout suites with zero failures, and `git diff --check`. The delayed preview could no longer authorize edited limits. One-character and missing tokens paused retention.
- **Additional probes** — Removing all three modern metadata rows together left retention enabled and only IDs 2 and 3 survived the next synthetic scan. A higher revision floor was also accepted. The probes used disposable databases only.
- **Next step** — Resume [T01](#t01) with the three-field regression and resolve the revision-floor rule before requesting another independent review.

```text
2026-12-15 / T01 (follow-up 2) / Antigravity / main / bf25b85
Done / 7fb0cf7 / Pending
Fixed both findings from the independent review of d04537e: (1) Persisted database.minRetentionFormatVersion='2' outside retention.* in maintenance_settings atomically during SaveRetentionPolicy (never lowered when disabling, reopening, or saving, and refusing to lower any future version > 2) and via an atomic, idempotent EnsureRetentionFormatFloorMigration during EnsureMaintenanceSchema whenever existing modern or unversioned T01 metadata (retention.formatVersion, retention.token, retention.revisionFloor) is detected without enabling or repairing any policy; checked the database floor before planning and under the SQLite immediate write lock so removing all three modern rows together pauses retention instead of downgrading to legacy, while preserving genuine pre-migration v0.2.1 legacy databases; (2) Verified no supported writer or migration legitimately writes unequal retention.revision and retention.revisionFloor values, and enforced strict equality (floorValue != revision rejected in both directions) while preserving monotonic recovery (Math.Max) and long.MaxValue overflow wrap to 1 with a fresh 32-char hex token. Files: StorageChronicle.Core/SqliteSnapshotRepository.Maintenance.cs, StorageChronicle.Tests/SnapshotMaintenanceTests.cs, scripts/tests/Test-SnapshotManagerUi.ps1
Pre-fix reproductions against d04537e: ModernPolicyCannotDowngradeWhenAllMarkersDisappear failed (Actual: Enabled instead of Invalid); EveryInvalidOrMissingRetentionFieldPausesWithoutDeleting failed on delete-all-modern-markers and higher-revision-floor (Actual: Enabled); DamageAfterPlanningStopsRemovalUnderWriteLock failed on delete-all-modern-markers (not rejected as invalid) and higher-revision-floor (actually committed removal of 2 snapshots and 3 dependent reports under the write lock) — 5/61 failed. Post-fix on 7fb0cf7: dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 -warnaserror -p:NuGetAudit=false (0 warnings, 0 errors); dotnet test StorageChronicle.slnx -c Release --no-build (320 passed, 0 failed, 0 skipped; 314 prior + 6 new including ModernPolicyCannotDowngradeWhenAllMarkersDisappear and DatabaseRetentionFormatFloorMigrationReopenInterruptedWritesAndRevisionFloorRecovery); Test-SnapshotManagerUi.ps1 (74 passed, 0 failed, including 17 new reopened 3-marker downgrade + recovery checks); Test-JanitorLayout.ps1 (0 failed); git diff --check / git diff --cached --check (exit 0).
Limits/risks: Unavoidable pre-migration ambiguity — a database whose retention.formatVersion, retention.token and retention.revisionFloor were all removed before first opening on this build (so database.minRetentionFormatVersion was never recorded) is indistinguishable from a genuine v0.2.1 legacy database; once opened with any modern/T01 row present or saved once, database.minRetentionFormatVersion='2' prevents silent downgrade permanently. Offline NuGet audit disabled (-p:NuGetAudit=false) for clean -warnaserror build; full verify-release-candidate.ps1 gate and README/VERIFICATION_v0.2.2.md documentation remain scheduled for later wrap-up/T15.
Next step: Awaiting fresh independent review of T01 (7fb0cf7) before proceeding to T02.
Independent review: Pending
```

#### 2026-12-15 · T01 final independent review · Codex

- **Done / Passed** — Reviewed implementation `7fb0cf7` at checkout `814d710`. Both remaining findings are resolved. This supersedes the pending review and earlier requests for changes.
- **Verification** — Release build with warnings treated as errors passed with zero warnings and errors. NuGet vulnerability auditing was disabled for this build. All 320 .NET tests and 74 isolated Snapshot Manager UI checks passed. Janitor layout and Git diff checks passed.
- **Independent sandbox** — Removing the three modern policy fields paused retention. The third scan preserved snapshots 1, 2 and 3, the comparison and the unchanged last-applied state. Both revision mismatch directions paused retention. Stale previews and malformed or missing tokens remained blocked.
- **Known limitation** — If all modern indicators disappeared before the database first migrated, the remaining policy can be indistinguishable from a genuine legacy policy. The database-level marker protects migrated records against the tested three-field loss.
- **Next assignment** — [T02 — Retry and sign-in safety](#t02). No further T01 work is pending.

```text
2026-12-15 / T02 / Antigravity / main / eefdd10
Done / ace0bc7 / Pending
Implemented all three T02 objectives (Repair §§2–4) with a shared version-2 per-drive schedule/dispatch state contract (<Drive>ScheduleState JSON synchronized with <Drive>Schedule and compatibility values): (1) Interrupted retry safety — dispatcher now consumes any pending retry and persists an InProgress attempt (with attempt ID, generation, sign-in session, and retry ordinal) BEFORE invoking the worker, aborts before invoking the worker if claim persistence fails, recovers abandoned InProgress attempts under the execution mutex as Interrupted without inventing removal counts or scheduling early retries, prevents duplicate concurrent pollers via the execution mutex, and handles commit write failures per drive without blocking other drives; (2) Sign-in timing — every retry is bound to the originating Windows interactive sign-in FILETIME UTC, rejecting previous-session retries (both overdue and future-due after new sign-in) and unbound legacy NextRetry values, preserving full configured interval after sign-in (including 05:53+30m -> 06:23, 06:53 and 480m after relogin) and same-session retries across sleep/resume and lock/unlock, treating unavailable sign-in safely as Unavailable without consuming retries, and aligning dispatcher, status snapshot, Dashboard, and DiskJanitor Schedule NextRunText (plus non-sticky sign-in caching in WindowsSession); (3) Schedule revision safety — every explicit schedule save (interval increase/decrease, disable, re-enable, identical-value save) rotates a persistent per-drive schedule generation under a dedicated short cross-process settings lock (Global\DiskJanitor-Settings-<SID>; sandbox Local\DiskJanitor-Settings-<hash>) kept separate from the long-running execution mutex, uses fail-closed write ordering, detects concurrent app saves via ExpectedGeneration, pauses torn/corrupted Schedule vs ScheduleState inconsistencies, and rejects stale worker commits (logging historical evidence tagged with attempt ID and generation without overwriting newer schedule, anchor, outcome, success, or retry state) while keeping other drives independent. Migration: pre-v0.2.2 legacy schedules retain regular timing/history via derived legacy:<0|1>:<M> generation while unbound legacy NextRetry/RetryCount are rejected and cleared; explicit saves upgrade a drive to scheduleBound=true v2 state while mirroring <Drive>Schedule for the unchanged windowless launcher. Files: StorageChronicle.Core/DiskJanitorSchedule.cs, StorageChronicle.Core/DashboardSummary.cs, StorageChronicle.App/JanitorEnvironment.cs, StorageChronicle.App/DiskJanitorScheduleControl.xaml.cs, StorageChronicle.App/DashboardViewModel.cs, StorageChronicle.App/WindowsSession.cs, scripts/diskjanitor/DiskJanitorSchedule.ps1, StorageChronicle.Tests/SchedulingPolicyTests.cs, scripts/tests/Test-JanitorScheduling.ps1, scripts/tests/Test-DashboardUi.ps1
Pre-fix reproductions against eefdd10 in Test-JanitorScheduling.ps1 failed 8 checks reproducing all 3 defects: InterruptedRetryCannotReplay replayed the consumed retry at 10:06 after simulated crash-after-deletion and recorded a false success; PreviousSessionRetryCannotBypassSignIn fired Session A's retry at S+30s instead of waiting 480m in Session B; ScheduleSaveDuringAttemptInvalidatesRetry scheduled a T+5m retry and fired at +5 after saving 1:720 during the 1:480 attempt. Post-fix on ace0bc7: dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 -warnaserror -p:NuGetAudit=false (0 warnings, 0 errors); dotnet test StorageChronicle.Tests\StorageChronicle.Tests.csproj -c Release --no-build (327 passed, 0 failed, 0 skipped; 320 baseline + 7 new T02 tests including 24-vector .NET/PowerShell parity); Test-JanitorScheduling.ps1 (147 passed, 0 failed; +46 new T02 checks); Test-JanitorLifecycle.ps1 (25 passed, 0 failed); Test-JanitorEndToEnd.ps1 (13 passed, 0 failed); Test-DashboardUi.ps1 (16 passed, 0 failed; +4 new T02 next-check display and save-generation UI checks); Test-EnrolledDriveUi.ps1 (8 passed, 0 failed); Test-JanitorLayout.ps1 (41 passed, 0 failed); Test-SnapshotManagerUi.ps1 (73 passed, 0 failed; all T01 protections intact); git diff --check / git diff --cached --check (exit 0).
Limits/risks: Physical Windows sign-out/sign-in, sleep/resume, lock/unlock, hard process termination under live Task Scheduler, and real HKCU/installed-engine registration were verified via deterministic fake-registry, injected-clock, mutex, and isolated sandbox UI simulations (no disposable VM available on this host; full physical OS/VM sign-in & Task Scheduler verification remains a VM gate item). Offline NuGet audit disabled (-p:NuGetAudit=false) for clean -warnaserror verification. Note: in the WPF Schedule editor UI, SaveSchedule remains disabled when draft == saved (dirty-button UX), whereas toggle disable->re-enable and programmatic/PowerShell identical-value saves rotate generation directly.
Next eligible ID: T03 (pending independent review of T02)
Independent review: Pending
```

#### 2026-12-15 · T02 independent review · Codex

- **Partial / Changes requested** — Reviewed `ace0bc7` with tracker commit `d47481f` on local `main`. This supersedes the preceding T02 handoff. Resume [T02](#t02) before selecting another task by default.
- **Passed** — Release build with warnings treated as errors and NuGet auditing disabled, 327/327 .NET tests, 147 scheduling, 25 lifecycle, 13 end-to-end, 16 Dashboard UI and 8 enrolled-drive UI checks. Layout reported zero failures. Git whitespace checks passed.
- **Independent checks** — An interrupted retry at T + 5 minutes stayed consumed until the regular check at T + 485 minutes. A new sign-in waited 480 minutes. Saving a 720-minute schedule during work prevented the old five-minute retry.
- **Changes required** — Synthetic probes reproduced malformed retry acceptance (R1), cross-drive retry transfer (R2), retries for permanent errors (R3), false completion text (R4), a disabled drive blocking a due drive (R5) and missing legacy attempt time after save (R6). See the T02 card for fixtures and acceptance checks.
- **Limits and next step** — No live schedules, installed engine or personal data were touched. Physical sign-in, power loss and Task Scheduler recovery remain unverified. Start with the R1 deadline regression and keep all six fixes under T02.

```text
2026-12-15 / T02 (follow-up) / Antigravity / main / 5beae47
Done / 6700495 / Pending
Resolved all six findings (R1–R6) from the independent review of ace0bc7 with symmetric PowerShell 5.1 and .NET behavior:
- R1 (malformed/contradictory retries): Switched PowerShell JSON reader in DiskJanitorSchedule.ps1 to JavaScriptSerializer + non-unrolling dictionary lookup (case-sensitive ordinal keys, rejecting arrays like [1] and mis-cased keys like ORDINAL) and aligned strict retry property allowlist + ValidRetryFor/Get-DiskJanitorValidRetry checks across PowerShell and .NET: require Completed + retryEligible + outcome=='Failed' + non-null completedFileTimeUtc>=startedFileTimeUtc + startedFileTimeUtc>=sessionFileTimeUtc + matching reason/retryOrdinal + exact expected retry deadline (started + 5m for ordinal 1, +15m for ordinal 2). Invalid retries yield 0 early callbacks and no advertised retry while preserving regular timing and history.
- R2 (drive binding): Persisted canonical drive key ('System', 'Data', or 'Volume<16 hex>') on ScheduleState, attempt, and retry; included drive key in derived legacy generation ('legacy:<Drive>:<0|1>:<M>'); verified drive key when reading, claiming, recovering, and committing. Copied foreign bound records pause the target drive; copied foreign unbound records fall back to the target drive's own legacy values with zero foreign retries; transplanted retries and pre-R2 records missing drive binding never authorize early work while preserving regular schedules and history. Compatibility/rollback: older v0.2.2 readers ignore extra 'drive'/'lastOutcomeAttemptFileTimeUtc' fields; pre-v0.2.2 readers continue using mirrored <Drive>Schedule and compatibility values.
- R3 (strict transient filter): Replaced broad IOException/Win32Exception matching in Test-DiskJanitorTransient with an explicit allowlist: TimeoutException, Win32Exception with known transient Win32 codes (32 ERROR_SHARING_VIOLATION, 33 ERROR_LOCK_VIOLATION, 170 ERROR_BUSY, 258 WAIT_TIMEOUT, 1460 ERROR_TIMEOUT), and exact IOException carrying one of those FACILITY_WIN32 HRESULT codes, unwrapping only transparent PowerShell/reflection/single-inner AggregateException wrappers (never semantic wrappers like InvalidOperationException). Defaulted unknown/permanent errors (Win32 5/87, PathTooLongException, generic IOException, UnauthorizedAccessException, settings errors) and partial deletion or uncertain progress (deleted/uncertain/Partial/Cleaned/removedCount>0) to ordinary cadence. Updated positive fixtures to use real sharing/lock violation HRESULTs.
- R4 (accurate attempt outcome reporting): Added lastOutcomeAttemptFileTimeUtc alongside lastOutcome so each outcome stays paired with its own attempt timestamp; updated DashboardSummary.DescribeLastCheck to show an active-generation InProgress attempt as unfinished (never combining its start time with a prior completion), show Interrupted recovery accurately, and under a newer schedule generation never show a superseded InProgress worker as completed or active (falling back to the prior completed outcome's own timestamp or empty).
- R5 (per-drive retry maintenance isolation): Added per-drive error handling and diagnostic logging in Clear-DisabledDiskJanitorRetries (used by both Invoke-DiskJanitorDispatch and the production -Dispatch precheck under the shared settings lock) and Test-DiskJanitorAnyPollWork so DeleteValue or ScheduleState SetValue failures on a disabled drive skip only that drive while independently due drives run once without duplication and disabled state cleans up once the error clears.
- R6 (legacy attempt history preservation): Preserved legacy <Drive>LastAttempt into lastOutcomeAttemptFileTimeUtc alongside lastSuccessFileTimeUtc and lastOutcome across DiskJanitorScheduleStore.Save and Save-DiskJanitorSchedule, serialization, repeated saves, disable/re-enable, and reopen without coupling history to the new timing anchor or inventing a session, attempt ID, or retry; missing legacy history stays empty.
Files: scripts/diskjanitor/DiskJanitorSchedule.ps1, StorageChronicle.Core/DiskJanitorSchedule.cs, StorageChronicle.Core/DashboardSummary.cs, StorageChronicle.Tests/SchedulingPolicyTests.cs, scripts/tests/Test-JanitorScheduling.ps1, scripts/tests/Test-DashboardUi.ps1
Pre-fix reproductions against ace0bc7 (5beae47): .NET R1/R2/R4/R6 regressions failed 4/4 (R1 accepted T+5s deadline; R2 accepted copied System retry on Data via shared legacy:1:480; R4 rendered 'Last check <t2> completed.' during InProgress check #2; R6 rendered empty string after saving legacy schedule); PowerShell Test-JanitorScheduling.ps1 reproduced all 5 R1 mutations (all dispatched in normal, -Quick, and status), R2 legacy and explicit cross-drive copies (both ran Data retry), R3 permanent/unknown/wrapped/uncertain failures (Win32 5, 87, PathTooLongException, generic IOException, wrapped TimeoutException, AggregateException(5), uncertain progress all scheduled retries), and R5 unhandled DeleteValue I/O error aborting the poll before Data ran.
Post-fix verification on 6700495: dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 -warnaserror -p:NuGetAudit=false (0 warnings, 0 errors); dotnet test StorageChronicle.Tests\StorageChronicle.Tests.csproj -c Release --no-build (331 passed, 0 failed, 0 skipped; 327 prior + 4 new R1/R2/R4/R6 tests plus 31-vector .NET/PowerShell parity); Test-JanitorScheduling.ps1 (182 passed, 0 failed; +35 new R1/R2/R3/R5/R6 checks); Test-JanitorLifecycle.ps1 (25 passed, 0 failed); Test-JanitorEndToEnd.ps1 (13 passed, 0 failed); Test-DashboardUi.ps1 (21 passed, 0 failed; +5 new R4/R6 Dashboard and Schedule NextRunText checks); Test-EnrolledDriveUi.ps1 (8 passed, 0 failed); Test-JanitorLayout.ps1 (41 passed, 0 failed); git diff --check / git diff --cached --check (exit 0).
Limits/risks: Physical Windows sign-out/sign-in, sleep/resume, lock/unlock, hard process termination under live Task Scheduler, and real HKCU/installed-engine registration remain simulated via fake registries, injected clocks, locks, and sandboxed UI fixtures (disposable VM gate remains unverified on this host). Offline NuGet audit disabled (-p:NuGetAudit=false) for clean -warnaserror verification.
Next eligible ID: T03 (pending independent review of T02)
Independent review: Pending
```

#### 2026-12-15 · T02 follow-up review · Codex

- **Partial / Changes requested** — Reviewed implementation `6700495` with tracker commit `d386621` on local `main`. This supersedes the previous T02 handoff. R3–R6 passed. The original R1 mutations and R2 cross-drive cases passed, with remaining gaps tracked under R8 and R7.
- **Verification** — Release build passed with warnings as errors and NuGet auditing disabled. Passed 331/331 .NET tests, 182 scheduling, 25 lifecycle, 13 end-to-end, 21 Dashboard UI and 8 enrolled-drive UI checks. The independent layout report counted 42 passing measurements. Git whitespace checks passed.
- **Independent evidence** — R7 reproduced a regular callback 30 seconds after a failed attempt using genuine `ace0bc7` output. R8 reproduced acceptance of conflicting duplicate properties and a PowerShell callback while .NET reported invalid state. R9 reproduced overflow in status and display calculations. R8 and R9 used deliberately damaged fixtures. Physical sign-in, power loss and live Task Scheduler recovery remain unverified.
- **Next step** — Resume [T02](#t02) with the R7 migration fixture. Complete R7–R9 and request fresh independent review.

```text
2026-12-15 / T02 (follow-up 2) / Antigravity / main / d386621
Done / 714f94a / Pending
Resolved all three findings (R7–R9) from the independent review of 6700495 with symmetric Windows PowerShell 5.1 and .NET behavior:
- R7 (preserve last attempt timing across ace0bc7 upgrades): Captured a verbatim synthetic fixture directly from commit ace0bc7 (generation 'legacy:1:480', SystemSchedule='1:480', DataSchedule='0:480', signIn=T-1d, anchor=T-480m, TimeoutException at T) and embedded it in Test-JanitorScheduling.ps1 and SchedulingPolicyTests.cs with source SHA ace0bc7. Added Test-DiskJanitorAttemptMatchesTiming (PS) and DiskJanitorCheckState.AttemptMatchesTiming (.NET) so unbound pre-R2 legacy records (scheduleBound=false, record.drive==null, attempt.drive==null, attempt.generation=='legacy:<0|1>:<M>') preserve attempt.startedFileTimeUtc as timing evidence only (and abandoned-attempt recovery/display) while ValidRetryFor/Get-DiskJanitorValidRetry still strictly discards unattributed retries and keeps newer explicit saves, sign-in delays, and cross-drive rejection intact.
- R8 (strict duplicate-free JSON parsing): Replaced JavaScriptSerializer in DiskJanitorSchedule.ps1 with an embedded zero-dependency RFC 8259 strict JSON parser (DiskJanitor.StrictJson) returning StrictJsonObject (with HasDuplicateKey on decoded property names) and non-unrolling StrictJsonArray; added explicit -is [string] scalar checks before all -ceq/-cne comparisons (preventing PowerShell array filtering on ["Completed"] / ["Regular"]). Added HasDuplicateProperty(JsonElement) + StrictJsonOptions (no comments, no trailing commas, max depth 32) in .NET ParseStateJson. Duplicate keys at root/attempt levels, invalid JSON syntax (unquoted/single-quoted keys), and non-scalar attempt fields pause the drive without falling back to legacy; duplicate/malformed keys strictly inside retry drop only the retry while preserving trustworthy regular timing and leaving read-only bytes untouched.
- R9 (overflow-safe deadline and display arithmetic): Added overflow-checked tick arithmetic helpers (TryAddSpanUtc / TryAddMinutesUtc in .NET; Add-DiskJanitorSpanSafe / Add-DiskJanitorMinutesSafe and exact [Math]::DivRem tick division in PowerShell) guarding Get-DiskJanitorValidRetry, ValidRetryFor, Phase 3 retry commit, DiskJanitorSchedule.NextCheckUtc, IsDue, Test-DiskJanitorInterval, Test-DiskJanitorDue, DashboardSummary.DescribeTiming (including nowUtc-2m underflow), and DiskJanitorScheduleControl.DescribeNextCheck (display minute-rounding overflow near DateTime.MaxValue and long hours). Extreme timestamps (2650467743999999999) and +1-tick past 5m/15m/1440m boundaries report Unavailable without throwing, wrapping, dispatching early, or rewriting history, while independently due drives run once without duplication.
Files: scripts/diskjanitor/DiskJanitorSchedule.ps1, StorageChronicle.Core/DiskJanitorSchedule.cs, StorageChronicle.Core/DashboardSummary.cs, StorageChronicle.App/DiskJanitorScheduleControl.xaml.cs, StorageChronicle.Tests/SchedulingPolicyTests.cs, scripts/tests/Test-JanitorScheduling.ps1, scripts/tests/Test-DashboardUi.ps1
Pre-fix reproductions against 6700495: .NET R7/R8/R9 failed 3/3 (R7 reported NextCheckUtc=2026-12-14T10:00:00Z instead of 18:00:00Z on genuine ace0bc7 fixture; R8 accepted duplicate ordinal 2 then 1; R9 threw ArgumentOutOfRangeException at DiskJanitorSchedule.cs:605). PowerShell Test-JanitorScheduling.ps1 failed 17 checks reproducing R7 (dispatched Regular at T+30s on normal, -Quick, and status), R8 (accepted duplicate ordinal/unicode-ordinal/retry-drive/attempt-outcome/attempt-drive/root-drive, unquoted/single-quoted keys, and array state/reason), and R9 (threw on MaxFileTime retry and 5m/15m +1 tick boundaries).
Post-fix verification on 714f94a: dotnet build StorageChronicle.slnx -c Release --no-restore -nr:false -m:1 -warnaserror -p:NuGetAudit=false (0 warnings, 0 errors); dotnet test StorageChronicle.Tests\StorageChronicle.Tests.csproj -c Release --no-build (334 passed, 0 failed, 0 skipped; 331 prior + 3 new R7/R8/R9 tests); Test-JanitorScheduling.ps1 (206 passed, 0 failed; +24 new R7/R8/R9 checks); Test-JanitorLifecycle.ps1 (25 passed, 0 failed); Test-JanitorEndToEnd.ps1 (13 passed, 0 failed); Test-DashboardUi.ps1 (25 passed, 0 failed; +4 new R8/R9 Dashboard & Schedule NextRunText checks); Test-EnrolledDriveUi.ps1 (8 passed, 0 failed); Test-JanitorLayout.ps1 (42 measurements passed, 0 failed); git diff --check / git diff --cached --check (exit 0).
Limits/risks: Physical Windows sign-out/sign-in, sleep/resume, lock/unlock, hard process termination under live Task Scheduler, and real HKCU/installed-engine registration remain simulated via fake registries, injected clocks, locks, and sandboxed UI fixtures (no disposable VM on this host). Offline NuGet audit disabled (-p:NuGetAudit=false) for clean -warnaserror verification.
Next eligible ID: T03 (pending independent review of T02)
Independent review: Pending
```

#### 2026-12-15 · T02 follow-up review · Codex

- **Changes requested** — Reviewed implementation `714f94a` at `f734f0a`. The original R7–R9 reproductions passed. A fresh PowerShell process skipped due legacy work before the JSON parser loaded (R10). Unicode mutations led to inconsistent decisions or exceptions (R11). An otherwise valid retry ran despite an unrepresentable regular deadline (R12).
- **Evidence** — The Release build and 334 .NET, 206 scheduling, 25 lifecycle, 13 end-to-end, 25 Dashboard and 8 enrolled-drive checks passed. Layout initially passed 41/42, then 42/42 twice. The first failed measurement was unavailable. R11 and R12 used deliberately damaged records.

#### 2026-12-15 · T02 follow-up 3 · Codex

- **Done / Pending independent review** — Started on `main` at `f734f0a`. Implementation and regressions are in `c09a56b`. The new tests initially failed 11 PowerShell checks and both focused .NET tests against the previous implementation.
- **R10** — Removed the dependency on dynamically compiled JSON types from integer and FILETIME readers. Windows PowerShell 5.1 now sees the due legacy schedule before the first JSON read. The first poll runs once and the second stays idle. Separate normal and quick probes both ran one worker on their own fresh registry copies.
- **R11** — PowerShell now compares authorization fields ordinally. Both parsers validate decoded UTF-16 keys and values. Altered identities and lone surrogates yielded no early callback, and a valid escaped surrogate pair retained its retry.
- **R12** — Status and dispatch require a representable regular deadline before authorizing a retry. With a maximum FILETIME anchor the affected drive stayed idle, its stored record was unchanged, and its due peer ran once in each isolated dispatch mode. Both UI surfaces withheld the retry. An additional PowerShell/.NET comparison matched 256 deadlines, including 121 unavailable cases.
- **Verification** — Restored with NuGet auditing disabled. Release build with warnings as errors passed with zero warnings and errors. `dotnet test StorageChronicle.slnx -c Release --no-build` passed 336/336, with zero skipped. Windows PowerShell harnesses passed 218 scheduling, 25 lifecycle, 13 end-to-end, 29 Dashboard UI, 8 enrolled-drive UI and 42 layout checks. The prior intermittent layout failure did not recur. Git whitespace checks passed.
- **Limits and next step** — Used synthetic workers, registry fixtures and sandboxed UI. Physical sign-in, hard shutdown and live Task Scheduler recovery remain unverified. No deployment or live schedule changes. Request a fresh independent review of `c09a56b`. The next eligible assignment is [T03](#t03).

#### 2026-12-16 · T02 follow-up review · Claude

- **Partial / Changes requested** — Reviewed implementation `c09a56b` at tracker commit `9dcc959` on local `main`. This supersedes the pending review. Resume [T02](#t02) with R13 before selecting another task.
- **Passed** — Release build with warnings as errors and NuGet auditing disabled. 336/336 .NET tests with 0 skipped; TRX counters confirm 336 executed. 218 scheduling, 25 lifecycle, 13 end-to-end, 29 Dashboard UI and 8 enrolled-drive UI checks passed. Layout passed 42/42 on three runs; the earlier intermittent failure did not recur. Git whitespace checks passed.
- **Independent evidence** — A worker lost after deleting during its retry caused no callback until the regular check at T + 485 minutes. A new sign-in waited the full 480 minutes. A save during work prevented the old retry. Fresh Windows PowerShell 5.1 processes confirmed R10 in six cases. Windows PowerShell and .NET agreed on 28 of 31 raw-record Unicode and JSON mutations and on all 400 randomized timing vectors, including 38 unavailable deadlines.
- **Findings** — The dispatcher can store a lone surrogate from an ordinary long failure message and pause the drive (R13). Two deliberately damaged records still produce different decisions in the two readers (R14). App 0.2.1 saving against this engine keeps an unbound retry (R15). None can cause an unauthorized deletion. See the T02 card for fixtures.
- **Limits and next step** — No live registry, task, installed application or personal data was touched. Physical sign-in, power loss and live Task Scheduler recovery remain unverified. Fix R13, then R14 and R15, and request a fresh independent review. Do not start T03 until T02 passes.

#### 2026-12-16 · T02 follow-up 4 · Codex

- **Done / Pending independent review** — Started on local `main` at `9dcc959`. The independent review was already in the working copy and is preserved in this tracker commit. The implementation matched `c09a56b`. Tested the changes committed as `86a0428`.
- **Before the fixes** — All four focused tests failed (exit 1). `WindowsDispatcherAndAppAgreeOnPersistedRetries` reproduced paused retries for the split emoji and unpaired input (R13), parser disagreements at depth 33 and both overflow signs (R14), and callbacks at T + 5 minutes after both older-app saves (R15). `DotNetAndPowerShellAgreeOnWhenADriveIsDue` also failed on depth 33. Additional interrupted and completed worker probes found that recovery could overwrite an older app's newer save timestamp.
- **R13** — `scripts/diskjanitor/DiskJanitorSchedule.ps1` repairs isolated surrogates in outgoing text, truncates at a text-element boundary and validates the serialized record before writing it. Both readers kept the supplementary character visible, retried once at T + 5 minutes and rejected externally damaged records.
- **R14** — The dispatcher and `StorageChronicle.Core/DiskJanitorSchedule.cs` now count the root toward 32 containers and reject nonfinite numbers even in unknown fields. Depth 32 and `1e308` stayed valid. Depth 33 and both signs of `1e400` paused without dispatch. The Dashboard and schedule tab agreed.
- **R15** — A newer legacy timer invalidates a retry for an unbound schedule. Completion and recovery preserve that timer. Identical saves and off/on saves gave zero early callbacks, and an untouched control retried exactly once. `README.md` documents matching app and engine upgrades.
- **Regression files** — `StorageChronicle.Tests/SchedulingPolicyTests.cs`, `scripts/tests/JanitorRetryCases.ps1`, `scripts/tests/Test-JanitorScheduling.ps1` and `scripts/tests/Test-DashboardUi.ps1`. Fresh Windows PowerShell 5.1 processes produced 12 shared records, transferred as raw UTF-16 code units via Base64. Previous assertions were retained. An initial standalone scheduling run stopped after 15 checks because a dot-sourced parameter broke closure creation. Moved its validation onto the helper function and repeated the entire verification sequence.
- **Final verification** — Restore with NuGet auditing disabled, Release build with warnings as errors (zero warnings or errors), solution tests and all Windows harnesses exited 0. TRX confirmed 339/339 .NET tests executed. Scheduling passed 232/232, lifecycle 25/25, Dashboard UI 41/41, enrolled-drive UI 8/8 and layout 42/42. `dotnet build-server shutdown` exited 0 before the final end-to-end run, which passed 13/13. Zero failures or skips across all 700 checks. Both Git whitespace checks exited 0.
- **Limits and next step** — Synthetic registries, workers, clocks and sandboxed UI only. No live scheduling, installation, deployment or push. Physical sign-in, power loss and Task Scheduler recovery remain unverified. Obtain a fresh independent review of `86a0428` before starting T03.

#### 2026-12-16 · T02 final independent review · Claude

- **Done / Passed** — Reviewed implementation `86a0428` at tracker commit `9264770` on local `main`. R13–R15 are resolved, and the three original objectives and R1–R12 still hold. This supersedes the pending review and earlier requests for changes.
- **Verification** — Restore with NuGet auditing disabled. Release build with warnings as errors: 0 warnings and 0 errors. 339/339 .NET tests with 0 skipped; TRX counters confirm 339 executed. Scheduling 232, lifecycle 25, enrolled-drive UI 8 and layout 42/42 passed. After `dotnet build-server shutdown`, end-to-end passed 13/13 with no deferrals. All 700 checks passed. Git whitespace checks passed.
- **Dashboard UI** — The first run stopped after 20 checks with "Access is denied" from `Kill()` while the app was closing. It overlapped with heavy parallel probes. Two reruns passed 41/41. In 12 timed sandbox runs, with and without a schedule save, the app closed in 0.23–0.34 seconds. This is a harness race, not a product defect.
- **Independent evidence** — Fresh Windows PowerShell 5.1 processes and the .NET reader compared raw records as UTF-16 code units:
  - **R13:** 14 failure messages, including split emoji at five offsets, ZWJ and combining clusters, lone surrogates and controls. All produced valid records, and each retried exactly once at T + 5 minutes.
  - **R14:** 58 depth and number vectors agreed.
  - **R15:** after an identical save, an interval change, off/on without a poll, a save during the check, and a crash then save then recovery, there were no early callbacks. One regular check ran at the saved time plus the interval, and the newer timer survived.
  - **Earlier guarantees:** the original objectives, R10 in six fresh processes, 31 parity mutations and 400 timing vectors all agreed.
  - **Performance:** idle polls were unchanged. Claim-and-commit polls cost about 25 ms more for write validation.
- **Non-blocking** — R16 (an interrupted attempt erased when app 0.2.1 saves before recovery) and Dashboard harness hardening are recorded on the T02 card. Optional notes:
  - A single text element can exceed the 300-character outcome limit.
  - A 0.2.1 identical save on a schedule already saved by the new app keeps a pending retry, as the README warns.
- **Limits and next step** — No live registry, task, installed application or personal data was touched. Physical sign-in, power loss and live Task Scheduler recovery remain unverified. The next assignment is [T03 — Immediate history refresh](#t03).

#### 2026-12-20 · T03 · Claude

- **Done / Pending independent review** — Started on `main` at `2ae39f4`. Implementation, regressions and documentation are in `c1e9819`. T04 was not started.
- **Root cause** — The reading was always stored; the window did not redraw. `RefreshAsync` replaced the drive list and restored the same selection, and the summary, table and chart were built only from `SeriesChoice_SelectionChanged`. WPF raises no such event when an equal item stays selected. On `2ae39f4`, a sandbox with 26 seeded C: readings showed "26 reading(s)" after one click while the database held 27, and 27 after a restart. Putting the old logic back under the new regression reproduced `markers=26;latest=m:26` with row `m:31` stored. The success message was also overwritten at once by the refresh.
- **Changes** — `StorageChronicle.App/DashboardControl.xaml(.cs)`:
  - `ApplyHistory` and `ShowHistory` are the single render path from one immutable view, and run even when the selection is unchanged.
  - Saving and showing are separate; only the history is reread after commit.
  - Feedback beside the button names each drive's outcome and stays visible.
  - A read-only **Retry display** appears when a saved reading could not be reloaded.
  - One recording runs at a time, and keyboard focus returns to the button.
- **Supporting files** —
  - `StorageChronicle.Core/FreeSpaceHistory.cs`: view, recorder with per-drive outcomes, feedback text and `HistoryLoadTracker`.
  - `SqliteSnapshotRepository.Dashboard.cs` and `DashboardSummary.cs`: row identity and deterministic order.
  - `ChartSurface.cs`: chart automation element whose state is read back from the canvas.
  - `DashboardFixture.cs`: sandbox-only scripted readings, clock and faults.
  - `MainWindow.xaml.cs`: history reread after snapshot saves and history removal.
  - `DashboardViewModel.cs`, `README.md`, `docs/VERIFICATION_free-space-history.md`.
- **Regressions** — `scripts/tests/DashboardHistoryCases.ps1` (`RecordSameDriveUpdatesHistoryWithoutRestart`, `RecordFirstReadingOnOneDrive`), run by `Test-DashboardUi.ps1`, with `SqliteFixture.ps1` for seeding and row counts. Eight new state tests in `StorageChronicle.Tests/DashboardTests.cs`. No existing assertion was weakened.
- **Same-window evidence** — C: stayed selected with an unchanged drive list. 26 → 27 → 28 readings appeared without any further interaction. The rendered last marker went `m:26` → `m:31` (40.50 GiB, moved) → `m:33` (same value 0.4 s later, new identity). Summary, latest label, first table row, marker and database count agreed at every step. Latency was 237–275 ms in the app and 376–428 ms as observed by the harness.
- **Other cases covered** — D: selected, partial save, every write failing, saved-then-reload-failure with Retry display inserting nothing, a stale slow refresh, repeated activation, read-only display actions, a hidden and reopened dashboard, restart without duplicates, one drive from an empty history, a real zero and an unavailable reading.
- **Verification** — Restore with NuGet auditing disabled. Release build with warnings as errors: 0 warnings, 0 errors. `--filter FullyQualifiedName~Dashboard` 14/14. Full solution 347/347 with 0 skipped; TRX confirms 347 executed (339 + 8). `Test-DashboardUi.ps1` 158/158 (41 + 117) on four consecutive final runs, exit 0. Layout 42/42, Snapshot manager UI 74/74, enrolled-drive UI 8/8. Both Git whitespace checks exited 0. Scheduling, lifecycle and end-to-end were not rerun; no engine code changed.
- **Harness problems fixed during verification** — One earlier Dashboard run failed 8 checks: the extra clicks outlasted a 1.5 s scripted write under load, so the last click legitimately recorded again. The write now takes 6 s and the test asserts the clicks arrived while it was running. Also fixed: a non-ASCII literal misread by Windows PowerShell 5.1, a scroll measurement disturbed by reading table cells, and an app-start helper that could leave a process behind.
- **Limits and risks** —
  - Only 100% scaling was available. High contrast, a screen reader and other scaling factors were not checked.
  - Marker identity is read from the canvas shapes, not from screen pixels.
  - Same-value readings in the same second share a pixel in the chart (plan section 2).
  - The 2,000-row combined history cap remains (plan section 3).
  - The WPF cases use scripted readings; the real `DriveInfo` path was exercised only by the baseline reproduction.
  - The readings table now shows local time as `yyyy-MM-dd HH:mm:ss`.
- **Next step** — Obtain a fresh independent review of `c1e9819`. The next eligible assignment is [T04](#t04).

<a id="t03-independent-review"></a>

#### 2026-12-20 · T03 independent review · Codex

- **Partial / Changes requested** — Reviewed implementation `c1e9819` at tracker commit `aface23` on local `main` against `2ae39f4`. This supersedes the preceding Pending review and T04 handoff. The original same-window defect is fixed in the normal case.
- **Independent verification** — Restore with NuGet auditing disabled and Release build with warnings as errors passed with zero warnings or errors. Dashboard tests passed 14/14, full solution 347/347 with zero skips, and Windows PowerShell 5.1 Dashboard UI 158/158. Both Git whitespace checks passed. The existing suite passed despite the three additional failures below.
- **Same-window evidence** — C: stayed selected through 26 → 27 → 28 readings. The last marker changed from `m:26` to `m:31` and then `m:33` at the same value. The first recording took 302 ms in the app and the harness observed the chart change after 545 ms.
- **R1 and R3 reproduced** — A delayed pre-commit refresh hid Retry and reported recovery with two stored rows and one marker. In a separate sequence, a failed write replaced the outcome of an earlier pending save. Retry recovered the saved point but reported zero saves.
- **R2 reproduced** — With a delayed D: insert in temporary SQLite, C: had two rows by 199 ms and still showed one marker at 3,449 ms. The app reported display at 8,185 ms after waiting for D:. These timings document the observed order only.
- **R4 found by inspection** — The production Extra-drive lookup drops missing mounts and can abort the batch on a lookup error. The sandbox's scripted drive list bypasses this lookup. No physical disconnect was tested.
- **Next step** — Resume [T03](#t03) with the combined stale-refresh and failed-reload regression. Fix R1–R4 and request fresh independent review before T04. This review used synthetic data and isolated UI probes. Only the tracker changed.

<a id="t03-follow-up-handoff"></a>

#### 2026-12-21 · T03 follow-up · Claude

- **Done / Pending independent review** — Started on `main` at `03d76e8`. Fixes for R1–R4, regressions, sandbox gates and documentation are in `7bb8d69`. T04 was not started. Nothing was pushed, published or installed.
- **R1 — stale reads** — Root cause: `HistoryLoadTracker` compared read numbers only, so a read that began before a commit was applied when the post-commit read failed, and `HistoryShown` cleared the warning without checking what was read. Now a commit makes every earlier read obsolete, result and error alike, and `SavedReadingTracker` confirms a saved reading only when an applied read contains its row ID for its drive. `ReloadHistoryAsync` derives the notice, Retry display and feedback from that state.
- **R2 — slow drives** — Root cause: `RecordAsync` awaited every drive, and `FreeSpaceRecorder.Record` was sequential. Now `FreeSpaceRecording` works on each drive independently, the drive on screen writes first (a selection change re-prioritises), each commit is reread and shown at once, progress is shown without an announcement, and one final line is announced when all drives are done. The Record button stays disabled for the whole request.
- **R3 — attempt identity** — Root cause: one `_lastRecording` plus one `_savedNotDisplayed` flag. Now every unshown reading keeps the attempt that stored it. `DescribeFeedback` reports the latest attempt's own outcome and lists earlier readings as “Saved earlier and not shown yet” or “Now shown from an earlier recording”, each with its time and value.
- **R4 — unavailable added drives** — Root cause: `.OfType<string>()` dropped a drive whose lookup returned nothing, and a throwing lookup ended the batch. Now `RecordingCandidates.FromProfiles(profiles, VolumeIdentity.FindMount)` is the production resolver; each profile is looked up on its own, an unavailable drive is counted and named with its reason, its old letter is never used, and duplicate mounts are recorded once. The sandbox fixture goes through the same resolver.
- **Also fixed** — History table rows were records, so rows with identical text compared as equal and WPF reused automation peers of rows that no longer existed; cells then read as blank to UI Automation after two fast rebuilds. `SeriesRow` is now a class. A profile without a stored volume identity is reported as “could not be located” instead of escaping the per-drive isolation.
- **Before** — On `c1e9819` in the sandbox: releasing a held refresh after a failed post-commit reload gave “History reloaded.”, `state=Displayed`, Retry display hidden, one marker and two stored rows (R1). A saved-then-failed sequence followed by Retry display gave `state=Displayed;saved=0` with the failure text plus “History reloaded.” (R3). R2 and R4 are as measured and described in the review.
- **After** —
  - **R1:** the released read is counted `ignored=1`, `applied` and `failed` unchanged; feedback text, status and announcement count are byte-identical; Retry display stays; then Retry display shows `markers=2;latest=m:2` with two rows stored. Same result for a stale success and a stale error.
  - **R2:** while D: is held, the chart shows `markers=4;latest=m:6` equal to the newest stored C: row with `state=Recording;finished=1` and D: rows unchanged. With D: selected and C: held: `latest=m:8`, C: rows unchanged. Also covered: a selection change during recording, a slow drive that finally fails, and a slow lookup of an added drive.
  - **R3:** after A saved, B failed and Retry display: `state=NotSaved;saved=0;attempt=2;recovered=m:2`, marker `m:2` with A's timestamp and bytes, two rows stored. Seven successive attempts cover two pending saves and a save superseded by a later successful one.
  - **R4:** C:, a USB drive whose lookup throws, D:, a drive that is not found and a duplicate of D: give `saved=2;attempted=4`, rows C: 3, D: 2, total 5 and none under any other root.
  - **Combined:** a stale refresh, a failed reload and a held drive in one request, with Retry display used while the request runs, end in one final announcement.
- **26 → 27 → 28** — Unchanged and passing on every run: C: stays selected, the last marker goes `m:26` → `m:31` → `m:33`, and summary, latest label, first table row, marker and database count agree. Latency from click to the selected drive's reading on screen was 101–126 ms in the app (237–275 ms before).
- **Regressions** — 11 new state test cases in `StorageChronicle.Tests/DashboardTests.cs` (25 Dashboard tests). 198 new WPF checks in `scripts/tests/DashboardHistoryReviewCases.ps1`, run by `Test-DashboardUi.ps1`. Ordering is observed through sandbox gates (`resolve-X`, `probe-X`, `write-X`, `refresh-read`), never timed. Undoing each fix in turn fails the matching state tests (five mutations, listed in the verification record). No existing assertion was weakened and nothing is skipped.
- **Verification** — `dotnet restore` with NuGet auditing enabled, exit 0. Release build with warnings as errors: 0 warnings, 0 errors, exit 0. `--filter FullyQualifiedName~Dashboard` 25/25, exit 0. Full solution 358/358 with 0 skipped (347 + 11), exit 0. `Test-DashboardUi.ps1` 356/356 (158 + 198) on six consecutive runs, exit 0 each. Layout 42/42, Snapshot manager UI 74/74, enrolled-drive UI 8/8, exit 0 each. Both Git whitespace checks exit 0. Scheduling, lifecycle and end-to-end harnesses were not rerun; no engine or scheduling code changed.
- **Failures seen on the way** — All in new harness code and fixed before the runs above: a scratch runner that filtered out every case, a case variable `$a` shadowing the harness's `$A`, and a case-insensitive pattern matching “unavailable:”. One run of the existing slow-refresh step failed two table checks before the `SeriesRow` fix; it has not recurred.
- **Limits and risks** —
  - Lookup failures are scripted; no physical USB disconnect was tested.
  - Other drives wait to write until the drive on screen has an outcome or the selection changes, so a selected drive that hangs holds their writes for that time.
  - A saved reading stays “not shown” until a read contains its row; with the 2,000-row cap and a badly wrong clock that could persist until restart.
  - Only 100% scaling; no high contrast or real screen reader.
- **Next step** — Obtain a fresh independent review of `7bb8d69`. The next eligible assignment is [T04](#t04).

<a id="t03-r5-r6-review"></a>

#### 2026-12-21 · T03 follow-up independent review · Codex

- **Partial / Changes requested** — Reviewed implementation `7bb8d69` at tracker commit `b1a2af0` on local `main` against `03d76e8`. This supersedes the preceding Pending review and T04 handoff. Only the tracker changed.
- **Independent verification** — Restore and Release build with warnings as errors passed with zero warnings or errors. Dashboard tests passed 25/25, included in the full 358/358 .NET tests with zero skips. Windows PowerShell 5.1 `Test-DashboardUi.ps1` passed 356/356. Both Git whitespace checks passed. All commands exited 0. The two additional probes below exposed gaps outside those 714 checks.
- **Passing scenarios** — Same-window 26 → 27 → 28 passed. The first recording took 103 ms in the app and the harness observed the chart change after 342 ms. R1 ignored stale successes and errors. R2 displayed C: while D: was held and vice versa. R3 recovered `m:2` while preserving the later failed attempt. R4 counted and named unavailable drives from valid profiles and avoided duplicate rows.
- **R5 reproduced in WPF** — With E: and F: swapped since enrollment, E: was selected and its probe was released. F: reached the first write gate. E: stayed at one stored row and marker `m:1` while F: was held. After release, both drives had two rows and E: displayed `m:4`. The defect delayed the selected drive. No rows were lost or duplicated.
- **R6 reproduced through the compiled loader** — A temporary `drives.json` with a missing Extra volume identity raised “An enrolled drive is missing its volume identity.” The Dashboard returned only default C: and D: profiles without a warning. The resolver's direct unit test cannot prove the production loader reports this condition. Verify the final user-facing behavior in WPF during the fix.
- **Limits and next step** — Synthetic drives, isolated configuration and temporary SQLite only. Physical reconnection, high contrast and other scaling settings remain unverified. Resume [T03](#t03) with the swapped-letter gate test, then cover the real profile loader. Fix R5–R6 and request fresh independent review before T04.

<a id="t03-r5-r6-handoff"></a>

#### 2026-12-21 · T03 follow-up 2 · Claude

- **Done / Pending independent review** — Started on `main` at `646c792`. Fixes for R5 and R6, regressions, sandbox changes and documentation are in `6ef1426`. T04 was not started. Nothing was pushed, published or installed.
- **R5 — reassigned drive letters** — Root cause: `FreeSpaceRecording` granted priority in its constructor from each candidate's `MountHint`, the letter stored at enrollment, before any lookup ran. The promotion stayed with that drive wherever it resolved, and the drive really at the selected letter waited behind it. Now `RecordingCandidate` has no mount hint at all. A drive is “on screen” only when its verified mount equals the latest selection, and it never waits. Another drive may write when the on-screen drive has an outcome, when every lookup has answered and none is the selected drive, or when nothing is selected. Waiting drives look again whenever a lookup answers, a drive finishes or the selection changes. Identity checks, mount deduplication, the single write gate and one row per drive are unchanged.
- **R6 — unusable drive settings** — Root cause: `DashboardData.Drives` caught every error from `DriveProfileSet.Load` and returned the default C: and D: profiles as if no settings existed, so the resolver's own check was never reached. Now `DriveProfileSource.Load` returns the defaults together with the reason; an absent file still gives the defaults with no failure. The dashboard shows a warning above the drive cards (`DriveSettingsWarningText`) that only a newer settings load can change, and a recording made meanwhile appends its limited coverage to its final line and carries `coverage=limited`. Validation is unchanged, nothing from a rejected file is used, and the file and its backup are only read.
- **Files** — `StorageChronicle.Core/FreeSpaceHistory.cs`, `StorageChronicle.Core/DriveProfile.cs`, `StorageChronicle.App/DashboardViewModel.cs`, `DashboardControl.xaml(.cs)`, `DashboardFixture.cs`, `StorageChronicle.Tests/DashboardTests.cs`, `scripts/tests/DashboardHistoryDriveCases.ps1` (new), `DashboardHistoryCases.ps1`, `Test-DashboardUi.ps1`, `README.md`, `docs/VERIFICATION_free-space-history.md`.
- **Before** —
  - **R5:** on the code of `7bb8d69`, 6 of the 10 new state test cases failed, the swapped-letter one with “the drive now at E: must reach its write while F: is held”. The new WPF case, run against a build of `7bb8d69`, stopped at “The app never reached the 'write-E' gate.”
  - **R6:** a build of `7bb8d69` with a sandbox `drives.json` whose enrolled drive had lost its volume identity showed cards for C: and D:, no warning element and no text about the settings.
- **After** —
  - **R5 swapped letters:** with E: selected and only `probe-E` released, `write-E` is reached while `write-F` is not. After releasing it the chart shows `markers=2;latest=m:5`, equal to the newest stored E: row, with E: rows 2, F: rows 1 and `state=Recording;finished=1`. Releasing F: gives one final announcement and one new row per drive.
  - **R5, also covered:** a drive moved to a letter no profile mentions, a selection made during a held lookup, a selection changed with three probes pending, a selected drive that cannot be measured, one that cannot be located, and two profiles at the selected mount. Normal C: and D: priority and the repeated-activation guard are covered by the unchanged R2 case.
  - **R6:** with the identity removed, the warning reads “Enrolled drive settings could not be loaded: An enrolled drive is missing its volume identity. Only C: and D: can be shown and recorded until drives.json can be read again. The settings file has not been changed.” The recording reads “… 2 of 2 drives saved. Enrolled drives were not recorded: their settings could not be loaded. This recording covered only C: and D:.” with `coverage=limited`. The rejected profile is neither looked up nor probed and stores nothing under E:. The warning survives the panel refresh after a recording, Refresh, and leaving and reopening the dashboard. Settings and backup are byte-identical by SHA-256.
  - **R6, also covered in the same window:** no settings file, valid settings with the drive connected and disconnected, malformed JSON, an unsupported version, a file held open by another program, and recovery, where the next recording loads the settings, clears the warning and records 3 of 3.
- **Regressions** — 25 new state test cases in `DashboardTests.cs` (10 for R5 with every lookup, probe and write held and released through events; 15 for R6 through a real temporary `drives.json` written by the production writer and damaged in 11 ways). 92 new WPF checks in two cases. The fixture's new `useDriveSettings` mode loads the sandbox's own `config\drives.json` through the production loader and scripts only the volume query. Three mutations of the finished code (no priority, failure swallowed, rejected profile kept) fail 10, 12 and 12 Dashboard test cases. No existing assertion was weakened and nothing is skipped.
- **Verification** — `dotnet restore` with NuGet auditing enabled, exit 0. Release build with warnings as errors: 0 warnings, 0 errors, exit 0. `--filter FullyQualifiedName~Dashboard` 50/50, exit 0. Full solution 383/383 with 0 skipped (358 + 25), exit 0. Both Git whitespace checks exit 0. `Test-DashboardUi.ps1`: 448/448 (356 + 92) on five of six full runs, exit 0; 447/448 on one, exit 1. R5 and R6 cases alone: 92/92 on five repeats. Layout 42/42, Snapshot manager UI 74/74, enrolled-drive UI 8/8, exit 0 each. Scheduling, lifecycle and end-to-end harnesses were not rerun; no engine or scheduling code changed.
- **One failed check, not explained** — In the second full Dashboard run the existing check “Record 27: keyboard focus, the expander and the scroll position are kept” reported `focus=False`; everything else in that step passed. It did not recur in four further full runs and ten repeats of that case, 1 failure in 17 executions. Keyboard focus is reported only for the foreground window: on a sandboxed app the button read `focus=False` with another window in front and `focus=True` once the app was in front again. The computer was in interactive use during the runs, so this is the likely cause, but the failed run did not record the window state and it is not proven. The check now reports the foreground state when it fails; its assertion is unchanged. The focus logic was not touched by R5 or R6, and the R2 focus check passed in all six runs. A reviewer may want to rerun this check on an otherwise idle desktop.
- **Other problems on the way** — A test's gate name used the wrong characters of the volume identity and was corrected before the before/after comparison. A scratch script outside the repository left one sandboxed app process running; it was stopped by its process ID and its sandbox folder removed. The first verification run was cut off by a session restart and was run again from the start.
- **Limits and risks** —
  - Lookups, probes and letters are scripted; no physical drive was unplugged or given a new letter.
  - While the selected drive has not been identified, drives that are not on screen wait for every lookup to answer, so a lookup that never returns holds their writes, as it already holds the request open.
  - Other drives still wait for a selected drive that hangs, unless the selection changes.
  - With unusable settings the fallback is the system drive and D:; a data drive at another letter is not covered until the settings load, and the warning names what is covered.
  - A file-system reason is shown in the operating system's language and can include the settings file's path.
  - Unreadable settings were reproduced with a file lock and with a folder in place of the file, not with access-control failures.
  - Only 100% scaling; no high contrast or real screen reader.
- **Next step** — Obtain a fresh independent review of `6ef1426`. The next eligible assignment is [T04](#t04).

<a id="t03-r7-r8-review"></a>

#### 2026-12-21 · T03 follow-up 2 independent review · Codex

- **Partial / Changes requested** — Reviewed local `main` at `62ca85f`, implementation `6ef1426` against `646c792`. This supersedes the preceding Pending review and T04 handoff. Only this tracker changed. Resume [T03](#t03) with R7 and R8.
- **Build** — SDK 10.0.403. Restore exited 0. The requested Release build with `--no-restore -warnaserror` and a second run adding `--no-incremental` each exited 1 with CS8714 at `DashboardTests.cs:943`. A fresh diagnostic build without `-warnaserror` exited 0 with that one warning and supplied the binaries for all runs. A later incremental strict build exited 0 with no diagnostics. The claimed clean build did not reproduce on fresh compilation.
- **Tests** — Each `dotnet test` run discovered one test assembly. Dashboard 50/50, full solution 383/383, zero failures or skips. Windows PowerShell 5.1 UI harnesses ran sequentially. Dashboard 448/448, layout 42/42 at 100%, Snapshot Manager 74/74, enrolled-drive 8/8. All matched claimed counts, no failures or reported skips, exit 0 each. Working tree, cached and implementation-range whitespace checks exited 0. Compared with `646c792`, .NET tests were additive, the previous focus assertion gained diagnostics and the existing UI cases remained enabled. Both `Invoke-ReassignedDriveLettersKeepPriority` and `Invoke-DriveSettingsFailuresAreVisible` ran.
- **R5 and R8** — The supplied swapped-letter case displayed E: marker `m:5` while F: was held. In my own two-drive fixture E: showed two rows and marker `m:3`, equal to SQLite, while F: had one row. Eight requests covered empty selection, swapped mounts, four distinct drives plus a case-insensitive duplicate, eight selection changes, a throwing lookup, no matching mount, a failed write and an unavailable probe. Each finished with one announcement, one row per success and Record enabled. In the separate four-drive queued-writer test, G: won ahead of newly selected Z: in 3/3 runs. Z: stayed at `m:2`, `m:8` and `m:12` respectively until G: finished, then advanced to `m:8`, `m:12` and `m:16`. Four unique rows and one announcement per request. No data loss observed.
- **R6 passed** — My WPF fixture used the real loader with temporary settings, backup and SQLite. Absent settings gave defaults without a warning. Valid and restored settings recorded 3/3. Missing identity, malformed JSON, wrong version, wrong role, duplicate key, invalid mount and exclusive lock each reported limited C: and D: scope, 2/2 actual attempts, no rejected USB lookup, probe or row, and byte-identical files. The warning survived panel refresh, manual refresh, tab navigation and unlocking. A successful reload cleared it. Migration and Add Drive surface errors. The engine rejects unusable Extra profiles. No other silent fallback found in those paths.
- **Earlier guarantees and focus** — Observed 26 → 27 → 28 with `m:26` → `m:31` → `m:33`, accessible rows, stale success/error rejection, read-only retry, correct attempt recovery, slow-drive priority in both directions and repeat-activation protection. Three additional isolated same-window runs passed 300/300 checks. Each recorded foreground and focus true before and after, expanded table and unchanged button top at 432 px. Minimizing my sandbox window made focus false and restoring it made focus true with no new row. The earlier failure is consistent with foreground loss, though its cause remains unproven. Focus alone did not warrant reopening T03.
- **Non-blocking observations and limits** — If no verified drive matches the selection, waiting for the last outstanding lookup is reasonable because it could still match. Selecting a resolved drive released its write immediately. A genuinely hung OS call can still keep Record disabled. The read-only system-drive and D: fallback clearly names its scope. A local error may include the settings path, so redact it in shared diagnostics. Synthetic volume lookups and file locks only. No physical remount, permanent device hang, ACL changes, other scaling, high contrast or real screen reader tested.

<a id="t03-r7-r8-handoff"></a>

#### 2026-12-21 · T03 follow-up 3 · Claude

- **Done / Pending independent review** — Started on `main` at `5a4fc0c`. Fixes for R7 and R8, regressions, sandbox changes and documentation are in `1703e15`. T04 was not started. Nothing was pushed, published or installed.
- **Correction** — The previous handoff reported a clean Release build with warnings as errors. That build was incremental and did not recompile the test project, so it missed the warning a fresh compilation turns into an error. Every build below used `--no-incremental`.
- **R7 — fresh compilation** — Root cause: `Snapshot(string folder)` in `StorageChronicle.Tests/DashboardTests.cs` passed `Path.GetFileName` straight to `ToDictionary`; its `string?` return made the key type nullable (CS8714), and the trailing `!` applied to the dictionary, not the key type. Reproduced on SDK 10.0.403: `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror --no-incremental` exited 1 with CS8714 at line 943. The key now comes from `FileInfo.Name`; inventory, case-insensitive comparer and byte comparison are unchanged, and no compiler check was relaxed. The same command then exited 0 with 0 warnings and 0 errors.
- **R8 — queued writers** — Root cause: `FreeSpaceRecording` checked eligibility under its monitor and then queued on a `SemaphoreSlim`; once queued, a drive kept its place whatever the selection did. The semaphore is gone. One write turn (`_writing`) is granted under the same lock as the selection, the verified mounts and each drive's progress, at the moment it becomes free and from the state at that moment: a write in progress always finishes; the drive on screen, once waiting, takes the next turn; while a lookup that might be the selected drive is still out nobody else does; otherwise the waiting drives go in drive order. Every relevant state change wakes all waiters under the lock. No drive holds a queue place, and none holds the turn while waiting for another. A diagnostic `Trace` hook reports "ready", "writing" and "written"; the installed app sets none, the sandbox fixture logs it.
- **R8 before and after** — Same sandbox probe (E:, F:, G:, Z:; E: selected; F: held in its write; G: ready; Z: selected and ready; F: released), three runs per build. Reviewed build `6ef1426`: the next write went to G: 3/3. Fixed build: to Z: 3/3. At state level the 10 new tests, run against the reviewed write path with only tracing added, failed 3, 3, 4, 3 and 3 cases in five runs; all pass on the fix.
- **R8 WPF evidence** — `Invoke-QueuedWritersFollowLatestSelection` waits for `ready G:\` and `ready Z:\` in the fixture log before releasing F:. While G: was held, every full run printed `chart view=5;drive=Z:\;markers=2;latest=m:8`, newest stored Z: row `m:8`, rows E: 2, F: 2, G: 1, Z: 2, turns E: F: Z: G:, `state=Recording;finished=3;seq=0`; Record was disabled and a repeated activation refused. After release: one new row per drive, no duplicate, `4 of 4 drives saved`, one announcement, Record enabled, Z: still selected. Two more scenarios: the selection moves to Z: which then cannot be measured (G: waits for that outcome, then `3 of 4 drives saved`), and to Q:, which is not recorded (nobody waits; `4 of 4 drives saved … Q: was not part of this recording.`).
- **Regressions** — 10 new state test cases in `DashboardTests.cs` covering the review's sequence, several queued drives and rapid selections, returning to a finished drive, selection of an unmeasurable, unlocatable or absent drive and of nothing, a failing current writer, duplicate profiles at the new selection, and a 150-request storm of eight drives with a second thread changing the selection continuously. All count overlapping writes (maximum 1) and release every hold on disposal. 33 new WPF checks. No existing assertion was weakened and nothing is skipped.
- **Verification** — SDK 10.0.403. `dotnet restore` exit 0. `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror --no-incremental`: 0 warnings, 0 errors, exit 0. `--filter FullyQualifiedName~Dashboard`: one assembly, 60/60, 0 skipped, exit 0. Full solution: one assembly, 393/393 (383 + 10), 0 skipped, exit 0. Both Git whitespace checks exit 0. `Test-DashboardUi.ps1` 481/481 (448 + 33) on three consecutive runs, exit 0 each. R5, R6 and R8 cases alone 125/125 on five repeats. Layout 42/42, Snapshot manager UI 74/74, enrolled-drive UI 8/8, exit 0 each. The new case ran in every full run. Scheduling, lifecycle and end-to-end harnesses were not rerun; no engine or scheduling code changed.
- **Disturbances** — Earlier in this session other programs held the CPU at 100% and an automation tool that sends real input was active. Three runs of the new WPF case then gave one pass, one in which the selection jumped from Z: to Q: mid-request (8 consequential failures; the case had not yet selected Q: itself), and one harness timeout waiting for the app window. None recurred after the load ended, and all results above were taken afterwards. This matches the foreground interference behind the earlier one-off focus failure.
- **Limits and risks** —
  - Lookups, probes, letters and write failures are scripted; no physical drive was unplugged, remounted or hung.
  - A selected drive whose probe or write never returns still holds the other drives and keeps Record disabled, unless the selection changes.
  - Among non-selected drives the turn follows drive order, not arrival order.
  - The trace hook runs under the recording's lock; only the sandbox sets it.
  - Only 100% scaling; no high contrast or real screen reader.
- **Next step** — Obtain a fresh independent review of `1703e15`. The next eligible assignment is [T04](#t04).

<a id="t03-final-review"></a>

#### 2026-12-24 · T03 follow-up 3 independent review · Codex

- **Done / Passed** — Reviewed `main` at `1d5870a`, implementation `1703e15` against `5a4fc0c`. R1–R8 passed. This supersedes the preceding Pending review. Only the tracker changed during sign-off.
- **R7 and regression checks** — SDK 10.0.403. Restore and fresh Release build with `--no-restore -warnaserror --no-incremental` exited 0 with zero warnings and errors. Dashboard tests passed 60/60 within the full 393/393 .NET suite, no skips. Layout passed 42/42, Snapshot Manager 74/74 and enrolled drives 8/8. Git whitespace checks passed.
- **Same-window refresh and R8** — Verified 26 → 27 → 28 readings, including identical values in the same second, markers `m:31` and `m:33`, and retained focus. In three independent WPF recordings, G: was waiting behind F: when Z: became the final selection. Z: displayed its committed SQLite row (`m:8`, `m:12`, `m:16` respectively) before G: was released, including after extra selection changes. Each request saved four rows without duplicates, announced completion once and re-enabled Record.
- **R9 and R10 evidence** — Injecting a trace exception at `ready` or `writing` left the two-drive request unfinished after five seconds. At `written` the request faulted despite both saves. The first Dashboard run reported 428 passes and 12 failures (exit 12), including a zero window handle and R2 showing D: after requesting C:. The unchanged sequential rerun passed 481/481 (exit 0), giving 998 distinct passing checks across the suites. The earlier Z: to Q: jump did not recur in the independent probe. No external cause was established.
- **Limits and next step** — Used synthetic drives, isolated settings and temporary SQLite databases. Physical device failures, other scaling settings, high contrast and a real screen reader remain unverified. Track R9 and R10 before T15. Proceed to [T04](#t04).

[repair]: docs/superpowers/plans/2026-12-12-storagechronicle-v0.2.2-repairs.md
[chart]: docs/superpowers/plans/2026-12-15-free-space-history.md
[road]: docs/FREE_SPACE_HISTORY_ROADMAP.md
[inv]: docs/superpowers/plans/2026-12-15-storage-investigator.md
