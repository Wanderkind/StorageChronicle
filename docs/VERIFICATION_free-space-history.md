# Free-space history: verification

Evidence for the [free-space history repair plan](superpowers/plans/2026-12-15-free-space-history.md). Each task adds its own section. All evidence uses invented readings in a sandbox (`New-JanitorSandbox.ps1`) with a temporary database. No live database, registry value, scheduled task or installed application was used.

## T03 — Immediate history refresh (plan sections 0–1)

| Item | Value |
|---|---|
| Starting commit | `2ae39f4` on `main` |
| Tested commit | The T03 implementation commit that adds this section (SHA on the T03 row of `DEVELOPMENT_TASKS.md`). The checks ran on a working tree identical to it. |
| Environment | Windows 11, .NET SDK 10.0.403, Windows PowerShell 5.1, 100% display scaling |
| Baseline | 339 .NET tests and 41 Dashboard UI checks passed at `2ae39f4` |

### Reported symptom

After **Record free space now**, the new reading became visible only after closing and reopening StorageChronicle.

### Root cause, with evidence

The reading was always stored. The window did not redraw.

- **Trace.** `Record_Click` stored a row per drive, then called `RefreshAsync`. `RefreshAsync` loaded all readings into `_measurements`, replaced the drive list of the `SeriesChoice` combo box and restored the same selected drive. The summary, table and chart were built only in `ShowSeries`, and `ShowSeries` ran only from `SeriesChoice_SelectionChanged` (or when there were no drives at all).
- **Why nothing was drawn.** WPF keeps a selection across a replaced item list when the new list contains an equal item, and then raises no `SelectionChanged`. With the same drive still selected, `ShowSeries` never ran, so the window kept the series built at startup.
- **Why a restart "fixed" it.** At startup the selection changes from nothing to the first drive, which does raise the event.
- **Reproduction on `2ae39f4`** (sandbox, 26 seeded C: readings, one click, no other interaction):

| Moment | Summary in the window | C: rows in the database |
|---|---|---|
| Before the click | 26 reading(s) of C: | 26 |
| After the click, same window | 26 reading(s) of C: | 27 |
| After a restart | 27 reading(s) of C: | 27 |

- **Confirmation by mutation.** With the fix in place, putting the old selection-driven logic back into `ApplyHistory` made the new WPF regression fail at its first step: the chart still reported `markers=26;latest=m:26` while row `m:31` was stored. Restoring the fix made it pass.

Two smaller defects were found on the same path and fixed:

- The success message was written to the dashboard status line and overwritten at once by the refresh ("Updated … from stored evidence").
- A failed drive-card load from an obsolete refresh could still overwrite the status line.

No reading was lost in persistence, and overlapping markers were not the cause of this symptom. Identical-value readings do overlap in the chart; telling them apart visually belongs to plan section 2.

### What changed

- **One path to the screen.** `ApplyHistory` updates the cached readings, reconciles the drive list while keeping the selection, and then always calls `ShowHistory`. `ShowHistory` renders the summary, latest reading, table and chart from one immutable `FreeSpaceHistoryView`. Selection callbacks are suppressed while the list is rebound.
- **Saving and showing are separate.** After the rows are committed, only the history is reread and shown. Drive cards and the other panels refresh afterwards on their own and cannot delay or replace the result.
- **Ordering of reads.** `HistoryLoadTracker` numbers every history read. A result is shown only if it is newer than what is shown, and a failure is reported only for the newest read. A slow refresh that read before a recording can no longer replace the newer history or its feedback.
- **Persistent feedback.** A line beside the button names the selected drive, the local time with seconds, the free space and every other drive's outcome. It is announced once to assistive technology.
- **Reload failure.** "Saved. History could not reload." plus **Retry display**, which only reads.
- **Write failure.** Nothing is stored, the previous history stays on screen and the line says so.
- **One recording at a time.** The button is disabled while a recording runs and re-enabled in a `finally` block, with keyboard focus returned to it. Disabling the focused button had moved focus to the tab control.
- **Row identity and order.** Each reading carries a sample ID (`m:<row>` for recorded readings, `s:<snapshot>:start|end` for snapshots). Identical timestamps have a deterministic order.
- **Hidden chart.** A chart that was hidden or had no size redraws the newest view when it becomes visible.
- **Other refresh points.** History is reread after a snapshot save, after history removal and on Dashboard activation.
- **Automation.** The chart is now an automation element (`ChartSurface`). Its item status is computed from the shapes actually on the canvas after drawing.
- **Test seam.** In sandbox mode only, `dashboard-fixture.json` supplies scripted readings, a fixed UTC time per click and injected failures. The installed app never reads it.

### Same-window result: 26 → 27 → 28

`RecordSameDriveUpdatesHistoryWithoutRestart` in `scripts/tests/DashboardHistoryCases.ps1`, run by `Test-DashboardUi.ps1`. C: stays selected, the drive list is unchanged, and after each click the harness only reads the window.

| Step | Readings shown | Rendered last marker | Stored C: rows |
|---|---|---|---|
| Start | 26 | `m:26`, 21.00 GiB | 26 |
| Record once (40.50 GiB, 2026-11-26 10:00:00 UTC) | 27 | `m:31`, 43486543872 bytes, at (1003.0, 22.8) | 27 |
| Record again (same value, 0.4 s later) | 28 | `m:33`, same position, new identity | 28 |

For each step the harness checks the selected drive, the summary count, the first table row (local time with seconds, value, source), the latest-reading label, the marker count and the last marker's sample ID, UTC time and bytes, that chart and table report the same view number, and the database row count. The marker IDs skip numbers because each click also stores a D: row.

Record-to-display latency over five full harness runs: 237–275 ms measured inside the app from the click to the rendered history (two SQLite commits, one read, one render), and 376–428 ms until the harness, polling every 25 ms, observed the changed chart state.

### Other cases in the WPF regression

| Case | Result |
|---|---|
| D: selected while recording | D: history updates (7 readings); C: is current when selected again (29) |
| Partial save (C: saved, D: not connected) | C: 30; D: unchanged; feedback names both outcomes; no zero stored for D: |
| Every write fails | "Nothing was recorded…"; chart state, table and rows identical to before |
| Saved, then reload fails | "Saved. History could not reload."; 31 rows stored while 30 shown; Retry display shows 31 and inserts nothing |
| Slow refresh that read before the recording | 32 shown at once and still 32 after the stale read returned; feedback kept |
| Repeated activation during a 6 s write | Button disabled; one recording; 33 rows |
| Refresh, drive changes, tab away and back | No rows inserted; reopened chart shows the latest marker |
| Restart after all of the above | 33 C: and 10 D: rows, no duplicates |
| One drive, empty history | Empty state explained; a real zero is plotted as 0 bytes; an unavailable reading stores and plots nothing; second reading gives 2 |

### Test results

| Check | Result | Exit code |
|---|---|---|
| `dotnet restore StorageChronicle.slnx` (NuGet audit disabled, offline) | Up to date | 0 |
| `dotnet build … -c Release --no-restore -warnaserror` | 0 warnings, 0 errors | 0 |
| `dotnet test … --filter FullyQualifiedName~Dashboard` | 14 of 14 passed (6 existing, 8 new) | 0 |
| `dotnet test StorageChronicle.slnx -c Release --no-build` | 347 of 347 passed, 0 skipped; TRX counters confirm 347 executed (339 before, 8 new) | 0 |
| `scripts/tests/Test-DashboardUi.ps1` | 158 of 158 passed (41 existing, 117 new) on four consecutive final runs | 0 |
| `scripts/tests/Test-JanitorLayout.ps1` | 42 of 42 measurements | 0 |
| `scripts/tests/Test-SnapshotManagerUi.ps1` | 74 of 74 | 0 |
| `scripts/tests/Test-EnrolledDriveUi.ps1` | 8 of 8 | 0 |
| `git diff --check`, `git diff --cached --check` | Clean | 0 |

The scheduling, lifecycle and end-to-end engine harnesses were not rerun: T03 changes no engine or scheduling code.

New .NET tests in `DashboardTests.cs`: `RecordSameDriveUpdatesHistoryViewWithoutASelectionChange`, `IdenticalValuesAndSubSecondReadingsStayDistinctAndOrdered`, `SelectionIsKeptWhenPossibleAndEmptyHistoryIsExplicit`, `RecordingAttemptsEachDistinctDriveOnceAndKeepsPerDriveOutcomes`, `AWriteFailureStoresNothingAndLeavesThePreviousHistory`, `FeedbackNamesTheSelectedDriveTimeValueAndEveryOtherOutcome`, `DelayedAndOutOfOrderReadsNeverReplaceNewerHistory`, `ReadingHistoryNeverWritesAndReturnsRowIdentity`.

No existing assertion was weakened or removed.

### Harness problems found while verifying

These were defects in the new harness, not in the app. Each was kept, diagnosed and fixed before the final runs.

- **Non-ASCII literal.** Windows PowerShell 5.1 read the middle dot in a BOM-less script as ANSI. The script is now ASCII and builds the character.
- **Scroll measurement.** Asking UI Automation for a table cell scrolls that row into view, which moved the button 88 px. The position is now measured before the table is read; in the app the position is unchanged by recording.
- **App start.** The first window handle can be a transient one without content. The start helper now waits for the dashboard element and never leaves a process behind.
- **Rapid clicks.** With a 1.5 s scripted write, the extra clicks once outlasted the write under load, so the last one legitimately recorded again (one run: 8 failures). The write now takes 6 s and the test first asserts that every extra click arrived while the recording was still running.
- **Drive list.** A fixed 300 ms wait for the drop-down items was replaced by waiting for the item.

### Limits and remaining risks

- **Scaling and accessibility:** only 100% scaling was available. High contrast, a real screen reader and other scaling factors were not checked.
- **Marker check:** the marker identity comes from the shapes on the WPF canvas, not from a pixel comparison of the screen.
- **Overlapping readings:** two readings with the same value in the same second draw on the same pixel. Count, table, latest label and feedback distinguish them; the chart itself does not until plan section 2.
- **Table time:** the readings table now shows local time as `yyyy-MM-dd HH:mm:ss`. Sub-second precision is left to section 2.
- **2,000-row cap:** `ListVolumeMeasurements` still limits the combined history across drives to 2,000 rows (plan section 3).
- **Real drives:** the WPF cases use scripted readings. The real `DriveInfo` path is exercised only by the baseline reproduction and by code review.
- **Database busy:** a busy database is simulated by an injected write failure, not by a competing writer in the UI test.

## T03 follow-up — review findings R1–R4

| Item | Value |
|---|---|
| Starting commit | `03d76e8` on `main` (review of implementation `c1e9819`, recorded after tracker commit `aface23`) |
| Tested commit | The T03 follow-up implementation commit that adds this section (SHA on the T03 row of `DEVELOPMENT_TASKS.md`). The checks ran on a working tree identical to it. |
| Environment | Windows 11, .NET SDK 10.0.403, Windows PowerShell 5.1, 100% display scaling |
| Baseline at `03d76e8` | Dashboard .NET tests 14, full solution 347, Dashboard UI 158, layout 42, Snapshot manager UI 74, enrolled-drive UI 8 |

The independent review of `c1e9819` found four defects. All four are fixed here. Where this section and the section above differ, this section describes the current behaviour.

### Resolution matrix

| Finding | Root cause in `c1e9819` | Fix | Evidence |
|---|---|---|---|
| R1 stale refresh falsely reports recovery | `HistoryLoadTracker` only compared read numbers. A read that started before a commit could still be applied when the read after the commit failed, and `HistoryShown` then cleared the warning without checking what the read contained. | A commit makes every earlier read obsolete (result and error). A saved reading is confirmed only by a read that contains its row ID for its drive. | State tests; WPF cases `R1 stale success` and `R1 stale error` (32 checks); mutations M1 and M2 |
| R2 slow secondary drive delays the selected history | `RecordAsync` awaited `RecordNow` for every drive before the single reload, and `FreeSpaceRecorder.Record` worked through the drives one after another. | Drives are worked on independently; the drive on screen writes first; every commit is shown at once; one final feedback when all drives are done. | State tests with gates; WPF case `R2` (5 scenarios); mutation M3 |
| R3 Retry display reports the wrong attempt | One `_lastRecording` and one `_savedNotDisplayed` flag. A later attempt overwrote the first while the flag still referred to the earlier save. | Each unshown reading keeps the attempt that stored it. The feedback is derived from the latest attempt plus the unshown and recovered readings. | State tests; WPF case `R3` (7 attempts); mutation M5 |
| R4 disconnected added drives disappear | The mount list was built with `.OfType<string>()`, which dropped a drive whose lookup returned nothing, and a throwing lookup ended the list construction for every drive. | `RecordingCandidates.FromProfiles` resolves each profile on its own inside the recording; an unavailable drive keeps its name and reason. | State tests over the production resolver; WPF case `R4`; mutation M4 |

### R1 — stale reads cannot resolve a pending save

**Before (`c1e9819`, sandbox, one stored C: reading, a refresh held after reading it, then one recording whose reload fails):**

| Moment | Feedback | Chart | Retry display | C: rows |
|---|---|---|---|---|
| After the save with a failed reload | `Saved. History could not reload. …` `state=SavedNotDisplayed` | `markers=1;latest=m:1` | offered | 2 |
| After the older refresh returned | `C: recorded at 19:00:00 · 30.00 GiB free · 1 of 1 drives saved. History reloaded.` `state=Displayed;afterRetry=true` | `markers=1;latest=m:1` | **hidden** | 2 |

The window claimed the history was reloaded while it still drew one of two stored readings and no longer offered a way to show the second.

**Change.**

- `HistoryLoadTracker.Commit()` marks every read started so far as obsolete. `TryApply` refuses an obsolete read and `ShouldReportFailure` ignores its error, even when the read that followed the commit failed.
- `SavedReadingTracker` holds each committed reading until an applied read contains that sample ID for that drive. Only then is it confirmed. A read without the row confirms nothing.
- `ReloadHistoryAsync` no longer returns "shown". The notice, the Retry display button and the feedback are all derived from the tracker in `HistoryStateChanged`, so an obsolete callback has nothing it can change.
- Retry display still only reads.
- The unit test `DelayedAndOutOfOrderReadsNeverReplaceNewerHistory` asserted `TryApply(older)` after a newer failure. That remains correct when no commit lies between the two reads, and the comment now says so. The case with a commit in between is covered by the new tests, which assert the opposite.

**After (run 6 of the harness, identical for the stale success and the stale error):**

```
reads started=3;settled=3;applied=1;ignored=1;failed=1
feedback state=SavedNotDisplayed;saved=1;attempted=1;attempt=1;unshown=m:2;recovered=;seq=1
chart view=1;drive=C:\;markers=1;latest=m:1      stored C: rows 2
```

The released read is counted as ignored. It is neither applied nor reported. The feedback text, its item status and its announcement count are byte-identical before and after the release, Retry display stays offered and no other notice appears. Retry display then shows `markers=2;latest=m:2`, the latest label, the count and the table row for the 10:00:00 UTC reading of 32212254720 bytes, with exactly two rows stored, and the feedback becomes `… 1 of 1 drives saved. History reloaded.` with `recovered=m:2` and one new announcement.

### R2 — the selected drive is shown before slower drives finish

**Before.** The review measured the C: commit at 199 ms, the chart still at one reading at 3,449 ms, and the update at about 8,185 ms, because the display waited for every drive. With the drives put back in sequence (mutation M3) the three new state tests fail by timing out on their gates.

**Change.**

- `FreeSpaceRecording` runs lookup, probe and write for each drive on its own worker. A slow drive blocks only itself.
- Writes go through one gate, so a request never contends with itself for SQLite. The drive on screen takes the gate first; other drives wait for its outcome, whatever that outcome is. If the selection changes during the request, the newly selected drive no longer waits (`Prioritize`).
- Each drive reports its outcome as soon as it has one. A committed reading is registered and reread at once, so the screen only ever shows rows that SQLite returned.
- While the request runs the feedback line reports progress, for example `C: recorded at 19:00:00 · 30.00 GiB free. Still recording other drives…`. It is not announced. One final line is announced when every drive has finished.
- The Record button stays disabled until the whole request has finished, including its reads.
- Drive cards and the other panels still refresh afterwards on their own.
- Each located drive root is stored under one spelling (`d:\` and `D:` become `D:\`), and a second profile that resolves to the same mount is not recorded again.

**Sandbox synchronisation.** In sandbox mode the fixture has named gates: `resolve-X`, `probe-X` and `write-X` for drive letter X, and `refresh-read`. While `dashboard-gates\NAME.hold` exists, the app writes `NAME.reached` at that point and waits until the hold file is removed. The harness waits for the `reached` file, checks the window and the database, and only then removes the hold. No assertion depends on how long anything takes.

**After (run 6):**

```
while D: is held: chart view=2;drive=C:\;markers=4;latest=m:6   newest stored C: row m:6   D: rows 2 (unchanged)
                  feedback state=Recording;attempt=1;finished=1;saved=1;shown=m:6;unshown=;seq=0
while C: is held: chart view=5;drive=D:\;markers=4;latest=m:8   newest stored D: row m:8   C: rows 4 (unchanged)
                  feedback state=Recording;attempt=2;finished=1;saved=1;shown=m:8;unshown=;seq=1
```

| Scenario | Checked while the other drive is still held | After release |
|---|---|---|
| C: selected, D: write held | C: count 4, table row, latest label and marker `m:6`; D: rows unchanged; Record disabled; a repeated activation refused | `2 of 2 drives saved`, announced once; one row per drive; focus back on Record |
| D: selected, C: write held (C: is first in the list) | D: count 4 and marker `m:8`; C: rows unchanged | `D: recorded at … 2 of 2 drives saved`; C: shows 5 when selected |
| Selection changed during recording (C: probe held) | Nothing stored at first; after selecting D:, D: count 5 and its new marker; C: rows unchanged | Selection stays D:; C: shows 6 afterwards |
| Slow drive finally fails (D: write held, then fails) | C: count 7 shown first | `1 of 2 drives saved. D: was not recorded (could not be saved: …)`; D: rows unchanged |
| Slow lookup of an added drive (`resolve-E` held) | C: and D: stored and C: shown; `finished=2`; E: has no row | `3 of 3 drives saved`; E: has one row |

Across the five requests every drive stored exactly one row per request it took part in (C: 8, D: 6, E: 1) and no duplicate exists.

Record-to-display latency with two fast drives, over the harness runs of this work: 101–126 ms inside the app from the click to the selected drive's reading on screen, 377–454 ms until the harness observed the changed chart. In `c1e9819` the same figure was 237–275 ms.

### R3 — Retry display keeps the attempt identity

**Before (`c1e9819`, attempt A saved with a failed reload, attempt B failed to write, then Retry display):**

```
feedback 'Nothing was recorded. C: was not recorded (could not be saved: database is locked (fixture)) · 0 of 1 drives saved.
          The history shown is from before this attempt. History reloaded.'
status   state=Displayed;saved=0;attempted=1;afterRetry=true      chart markers=2;latest=m:2
```

A failed write was reported with `state=Displayed`, and nothing named the reading that had been recovered.

**Change.** `SavedReading` pairs a committed measurement with the number of the attempt that stored it. `FreeSpaceRecorder.DescribeFeedback` builds the line from three things: the latest attempt's own outcome, readings a current read failed to show, and readings shown only now. "Saved. History could not reload." and "History reloaded." are used only for readings of the latest attempt. Readings of earlier attempts are listed under "Saved earlier and not shown yet:" and "Now shown from an earlier recording:", each with its own time and value. A later attempt adds to the unshown readings and can never replace or discard them. Retry display reads only.

**After (run 6, same sequence):**

```
feedback state=NotSaved;saved=0;attempted=1;attempt=2;unshown=;recovered=m:2;seq=3
chart    view=2;drive=C:\;markers=2;latest=m:2;latestUtc=2026-11-26T10:00:00.0000000Z;latestBytes=32212254720      stored rows 2
text     Nothing was recorded. C: was not recorded (could not be saved: database is locked (fixture)) · 0 of 1 drives saved.
         The history shown is from before this attempt. Now shown from an earlier recording: C: recorded at 19:00:00 · 30.00 GiB free.
```

The case continues through seven attempts in one window:

| Attempts | Checked |
|---|---|
| A saved and unshown, B fails to write | B is `NotSaved`; A stays listed as `m:2` with its time and value; Retry display offered |
| Retry display | Marker, timestamp and bytes are A's; B is still a failure; one announcement; no row inserted |
| C and D both saved and unshown | `unshown=m:3,m:4`; D leads, C is listed as saved earlier |
| E cannot be measured | E is `NotSaved`; both earlier saves still listed |
| Retry display | 4 markers; both readings named; E is still a failure; 4 rows stored |
| F saved and unshown, then G saved and shown | G is `Displayed`; F is named separately as shown from an earlier recording; Retry display hidden; 6 rows stored |

### R4 — unavailable added drives are named and isolated

**Before.** In `RecordNow` the mounts came from `DashboardData.Drives(janitor).Select(… VolumeIdentity.FindMount(id) …).OfType<string>()`. A disconnected added drive (lookup returns nothing) vanished from the attempt and from the totals. A lookup that threw `Win32Exception` ended the whole recording before any drive was read. The scripted fixture supplied mounts directly, so no test reached this code.

**Change.** `RecordingCandidates.FromProfiles(profiles, findMount)` is the resolver the installed app uses, with `VolumeIdentity.FindMount` passed in. It produces one candidate per enrolled profile and performs no lookup itself. `FreeSpaceRecording` resolves each candidate separately:

- A lookup that returns nothing gives `<name> was not recorded (unavailable: not connected)`.
- A lookup that throws, or a profile without a stored volume identity, gives `… (unavailable: could not be located: <reason>)`.
- Such a drive is counted in the total and reported under its display name, limited to one line of 40 characters. Its stored drive letter is never probed, recorded or used to match the selected drive.
- The other drives are recorded regardless of the order in which lookups fail.
- Two profiles that resolve to the same mount produce one attempt and one row.
- `VolumeIdentity.FindMount` is unchanged, so a mount is still accepted only when the volume identity matches.

The sandbox fixture now describes drives as profiles and goes through `FromProfiles` as well, with a scripted lookup in place of the volume query.

**After (run 6).** Drives in order: C:, "Fixture USB" (lookup throws `Win32Exception` 5), D:, "Fixture backup" (lookup finds nothing), "Fixture twin" (lookup returns `d:\`). A reading of one byte is scripted for each old letter E:, F: and G: and must never be stored.

```
feedback Displayed   saved=2 attempted=4   rows C:=3 D:=2 total=5 other=0
text     C: recorded at 19:00:00 · 30.00 GiB free · 2 of 4 drives saved. Fixture USB was not recorded (unavailable: could not be located: <system message>).
         Fixture backup was not recorded (unavailable: not connected).
```

A second request with D: also unavailable reports `1 of 4 drives saved` and lists the USB drive, D: and the backup drive in drive order. D: keeps 2 rows, 6 rows are stored in total and no row holds a fabricated value.

### Combined sequence

`Invoke-StaleSlowAndFailedReloadTogether` holds a refresh that has read the old rows, starts a recording with the D: write held, and fails the read after the C: commit.

| Step | Result |
|---|---|
| C: committed, its read fails, D: held | `state=Recording`; progress says a saved reading is not shown yet; Retry display offered; 2 markers; C: 3 rows, D: 1 row |
| Stale refresh released | Ignored; feedback, status and chart byte-identical; Retry display still offered |
| Retry display clicked while the request runs | C: shown with 3 markers (`shown=m:4`); still `Recording`; nothing announced; no row inserted |
| D: released | One final line: `C: recorded at … 2 of 2 drives saved. History reloaded.`, announced once; one row per drive |
| Next attempt fails every write | Only its own failure is reported; nothing earlier is mentioned; chart and rows unchanged |

### Table rows and assistive technology

Showing each commit separately means the table can be rebuilt twice in quick succession. That exposed a defect in the table: its rows were records, so two rows with identical text compared as equal. WPF matches automation peers to rows by equality, and after two fast rebuilds it reused cell peers of rows that no longer existed. Those cells then read as blank to UI Automation (seen once as two failed table checks in the existing slow-refresh step). `SeriesRow` is now a class, so every row is its own identity. The existing table checks passed on every run after that change.

### New regression tests

.NET, in `DashboardTests.cs` (11 test cases, 25 Dashboard tests in total):

- `AReadThatPredatesACommitIsObsoleteEvenWhenTheNewerReadFails`
- `AStaleReadCannotResolveAPendingSave`
- `RetryDisplayRecoversTheAttemptThatSavedNotTheOneThatFailed`
- `ALaterSuccessfulReadConfirmsEarlierPendingSavesToo`
- `TheOnScreenDriveIsStoredBeforeASlowDriveIsReleased` (C: on screen with D: slow, and D: on screen with C: slow)
- `ASlowDriveThatFailsDoesNotAffectTheDriveAlreadyStored`
- `ChangingTheOnScreenDriveLetsItWriteWithoutWaitingForTheFirstOne`
- `UnavailableEnrolledDrivesAreNamedAndNeverStopTheOthers` (sequential and concurrent)
- `ProgressFeedbackLeadsWithTheSelectedDriveAndSaysWorkIsPending`

WPF, in `scripts/tests/DashboardHistoryReviewCases.ps1`, run by `Test-DashboardUi.ps1` (198 new checks): `Invoke-StaleReadCannotResolvePendingSave` (success and error), `Invoke-SelectedDriveShownBeforeSlowDrive`, `Invoke-RetryDisplayKeepsAttemptIdentity`, `Invoke-UnavailableEnrolledDrivesAreNamed`, `Invoke-StaleSlowAndFailedReloadTogether`.

**Order of work.** R1 and R3 were reproduced on `c1e9819` before any change (tables above). The new state tests were written against the new types, so they could not be compiled against `c1e9819`. Instead each fix was undone in turn in the finished code:

| Mutation | Tests that then fail |
|---|---|
| M1: a commit does not invalidate earlier reads | `AReadThatPredatesACommit…`, `AStaleReadCannotResolveAPendingSave` |
| M2: any applied read confirms every pending save | `AStaleReadCannotResolveAPendingSave` |
| M3: drives recorded one after another | `TheOnScreenDriveIsStoredBeforeASlowDriveIsReleased` (D: on screen), `ASlowDriveThatFails…`, `ChangingTheOnScreenDrive…` |
| M4: a throwing lookup is not isolated | `UnavailableEnrolledDrivesAreNamedAndNeverStopTheOthers` (both forms) |
| M5: a recovered reading is credited to the latest attempt | `RetryDisplayRecoversTheAttemptThatSavedNotTheOneThatFailed` |

All 25 pass again with the fixes restored. The WPF cases were not run against `c1e9819`: that build has no gates, so they could only time out.

The 26 → 27 → 28 case is unchanged and still passes with the rendered marker identities checked against the stored row IDs (`m:26` → `m:31` → `m:33`), as do the focus, scroll position, expander, selection, partial save, hidden chart and read-only checks. No existing assertion was weakened or removed, and no scenario is skipped.

### Test results

| Check | Result | Exit code |
|---|---|---|
| `dotnet restore StorageChronicle.slnx` | Restored; NuGet auditing was enabled and reported nothing | 0 |
| `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror` | 0 warnings, 0 errors | 0 |
| `dotnet test … --filter FullyQualifiedName~Dashboard` | 25 of 25 passed, 0 skipped (14 existing, 11 new) | 0 |
| `dotnet test StorageChronicle.slnx -c Release --no-build` | 358 of 358 passed, 0 skipped (347 before, 11 new) | 0 |
| `git diff --check`, `git diff --cached --check` | Clean | 0 |
| `scripts/tests/Test-DashboardUi.ps1` | 356 of 356 passed (158 existing, 198 new) on six consecutive runs of 211–229 s | 0 |
| `scripts/tests/Test-JanitorLayout.ps1` | 42 of 42 measurements | 0 |
| `scripts/tests/Test-SnapshotManagerUi.ps1` | 74 of 74 | 0 |
| `scripts/tests/Test-EnrolledDriveUi.ps1` | 8 of 8 | 0 |

The scheduling, lifecycle and end-to-end engine harnesses were not rerun: this work changes no engine or scheduling code.

Failures seen while writing the new cases, all in the harness and all fixed before the runs above:

- A scratch runner passed its case filter as one string, so nothing ran.
- A case variable named `$a` shadowed the harness's `$A` (PowerShell variables are case-insensitive), which broke element lookup in that case.
- A check used a case-insensitive `[EFG]:` pattern that matched the word "unavailable:".

One app defect was found the same way: the first state test of the resolver showed that a profile without a volume identity threw an exception the per-drive isolation did not catch. It is now reported as "could not be located".

### Limits and remaining risks

- **Real volumes.** Lookup failures are scripted. `VolumeIdentity.FindMount` and `DriveInfo` were not exercised against a real disconnected USB drive.
- **A hung selected drive.** Other drives wait to write until the drive on screen has an outcome or the selection changes. The selected drive is never delayed, but a selected drive that takes very long to answer holds the other drives' writes for that time.
- **Unshown reading and the 2,000-row cap.** A saved reading stays "not shown" until a read contains its row. If the row could never be returned (for example a reading older than 2,000 newer rows), the notice would stay until restart. Recorded readings carry the current time, so this needs a badly wrong clock. The cap itself belongs to plan section 3.
- **Slow SQLite writes.** Writes are serialised and the selected drive goes first. A database that is slow for every write still delays every drive.
- **Scaling and accessibility.** Only 100% scaling was available. High contrast and a real screen reader were not checked; the blank-cell defect was found and verified through UI Automation only.
- **Marker check.** Marker identity comes from the shapes on the WPF canvas, not from a pixel comparison.

## T03 follow-up 2 — review findings R5–R6

| Item | Value |
|---|---|
| Starting commit | `646c792` on `main` (second review of implementation `7bb8d69`, tracker `b1a2af0`) |
| Tested commit | The T03 implementation commit that adds this section (SHA on the T03 row of `DEVELOPMENT_TASKS.md`). The checks ran on a working tree identical to it. |
| Environment | Windows 11, .NET SDK 10.0.403, Windows PowerShell 5.1, 100% display scaling, system drive C:, a D: drive present |
| Baseline at `646c792` | Dashboard .NET tests 25, full solution 358, Dashboard UI 356, layout 42, Snapshot manager UI 74, enrolled-drive UI 8 |

The second review confirmed R1–R4 and found two more defects outside the existing suite. Both are fixed here. Where this section and the sections above differ, this section describes the current behaviour.

### Resolution matrix

| Finding | Root cause in `7bb8d69` | Fix | Evidence |
|---|---|---|---|
| R5 reassigned drive letters break recording priority | Priority was granted in the `FreeSpaceRecording` constructor from each candidate's `MountHint`, the letter stored at enrollment, before any lookup had run. The promotion then stayed with that drive wherever it resolved, and the drive really at the selected letter waited behind it. | Priority is decided only from verified mounts and the latest selection, and is looked at again whenever a lookup answers, a drive finishes or the selection changes. `MountHint` no longer exists. | 10 state test cases, 6 of which fail on `7bb8d69`; WPF case with 7 scenarios, which fails on a build of `7bb8d69` |
| R6 invalid drive profiles silently disappear | `DashboardData.Drives` caught every error from `DriveProfileSet.Load` and returned the default C: and D: profiles as if no settings existed. The check for a missing volume identity in `RecordingCandidates.FromProfiles` was never reached, because the file had already been rejected as a whole. | `DriveProfileSource.Load` returns the defaults together with the reason. The dashboard shows a warning, and every recording made meanwhile states its limited coverage. | 15 state test cases over a real temporary `drives.json`; WPF case over the sandbox's own `config\drives.json` |

### R5 — priority follows the drive that is really at the selected letter

**Before.**

- State level, on the code of `7bb8d69`: 6 of the 10 new test cases failed. `AReassignedLetterGivesPriorityToTheDriveNowAtThatLetter` failed with "the drive now at E: must reach its write while F: is held". The others that failed were the unmentioned letter, the selection made during a held lookup, the latest selection with several probes pending, the duplicate profiles and the "not enrolled" selection.
- WPF, new case against a build of `7bb8d69`: `The app never reached the 'write-E' gate.` With USB A (enrolled E:, now F:) and USB B (enrolled F:, now E:), E: selected and only `probe-E` released, the drive at E: could not write, as the review found.

**Change (`StorageChronicle.Core/FreeSpaceHistory.cs`).**

- `RecordingCandidate` no longer carries a mount hint. A candidate has a label and a lookup, nothing else, so no code can use the enrollment letter by mistake.
- `FreeSpaceRecording` keeps the latest selection (`Prioritize`) and, per drive, whether its lookup has answered, its verified mount and whether it has an outcome.
- A drive is "on screen" only when the mount its lookup returned equals the current selection. It never waits.
- Another drive may write when the on-screen drive has an outcome, whatever that outcome is, or when every lookup has answered and none of them is the selected drive, or when nothing is selected.
- Every waiting drive looks again whenever a lookup answers, a drive finishes or the selection changes. The on-screen drive's outcome is reported before any waiting drive is let through.
- Unchanged: `VolumeIdentity.FindMount` and its identity check, case-insensitive deduplication of mounts, one write gate, one attempt and one row per distinct connected drive, and one final announcement per request.

No drive waits for all lookups before the selected drive is processed. Only drives that are *not* on screen can wait for a lookup, and only while the selected drive has not been identified.

**After (swapped letters, run 1 of the harness).**

```
while F: is held: chart view=3;drive=E:\;markers=2;latest=m:5   newest stored E: row m:5   E: rows 2   F: rows 1 (unchanged)
                  feedback state=Recording;attempt=1;finished=1;saved=1;shown=m:5;unshown=;seq=0
```

Sequence, each step waited for through a gate: both probes and both writes held; `probe-E` released; `write-E` reached while `write-F` is not and neither drive has a new row; `write-E` released; E: shows count 2, the latest label, the first table row and marker `m:5`, equal to the newest stored E: row; F: still has one row, the request is still running and a repeated activation is refused; F: released; one final line `E: recorded at … · 2 of 2 drives saved.`, announced once; exactly one new row per drive.

| Scenario | Checked |
|---|---|
| Swapped letters, E: selected | As above |
| Drive moved to G:, a letter no profile mentions; G: selected | G: is stored and shown first; C: reaches its write only afterwards; the enrollment letter E: is never probed or recorded |
| Selection moved to F: while the lookup that resolves to F: is held | F: is shown first once the lookup answers; C:, selected at the start, waits; the selection is kept |
| Three probes pending, selection moved C: → F: → E: | E:, the last selection, is shown first although C: and F: answered earlier; one row per drive |
| Selected drive cannot be measured | The other drive is recorded after that outcome; both outcomes named; `1 of 2 drives saved` |
| Selected drive cannot be located | Nothing waits for it; the other drive is recorded; its old letter is neither probed nor recorded |
| Two profiles resolve to the selected mount (`F:\` and `f:\`) | One attempt, first, one row under one spelling; `2 of 2 drives saved` |

The normal C: and D: priority and the repeated-activation guard are covered by the unchanged R2 case, which still passes.

### R6 — unusable drive settings are reported, not hidden

**Before (build of `7bb8d69`, sandbox `config\drives.json` with an enrolled drive whose volume identity was removed):**

```
drive cards = Open C: in DiskJanitor | Open D: in DiskJanitor     warning element present = False     any text about settings = ''
```

**Change.**

- `DriveProfileSource.Load` (`StorageChronicle.Core/DriveProfile.cs`) calls `DriveProfileSet.Load` unchanged. Validation is exactly as strict as before.
  - No file, or no settings folder yet: the defaults (the system drive, and D: when present) and no failure. This is the normal state before a drive is enrolled.
  - A file that loads: its profiles.
  - A file that exists but is invalid, corrupt or unreadable: the same defaults plus the reason. Nothing from the rejected file is used: no profile, no drive letter and no count of enrolled drives.
- `DashboardData.Drives` returns that result. The drive cards and the recording both use it, so they cannot disagree.
- A warning above the drive cards, `DriveSettingsWarningText`, gives the reason and the remaining scope: `Enrolled drive settings could not be loaded: <reason> Only C: and D: can be shown and recorded until drives.json can be read again. The settings file has not been changed.` It is announced when it appears or changes.
- Only a settings load changes the warning, and only a newer load than the one shown. Refreshing other panels, a failing panel or an older load finishing late can neither erase nor bring back the warning.
- A recording made under a failed load appends to its final line: `Enrolled drives were not recorded: their settings could not be loaded. This recording covered only C: and D:.` Its count is the count of what was really attempted, and its status carries `coverage=limited`.
- The app reads the settings only. It does not repair, rewrite, back up or delete `drives.json` or `drives.json.bak` on this path.
- The next successful load, by Refresh or by a recording, clears the warning.

The sandbox fixture has a new mode, `useDriveSettings`, in which the drives are not scripted. They come from the sandbox's own `config\drives.json` through `DashboardData.Drives`, and only the volume query is scripted, by display name. Every scripted lookup, probe and write is logged to `dashboard-fixture.log`, so a test can show that a drive was never touched.

**After (run 1 of the harness, same damaged file):**

```
warning  Enrolled drive settings could not be loaded: An enrolled drive is missing its volume identity. Only C: and D: can be shown and
         recorded until drives.json can be read again. The settings file has not been changed.
feedback C: recorded at 22:00:00 · 33.00 GiB free · 2 of 2 drives saved. Enrolled drives were not recorded: their settings could not be
         loaded. This recording covered only C: and D:.
status   state=Displayed;saved=2;attempted=2;attempt=4;displayMs=48;unshown=;recovered=;coverage=limited;seq=4
```

One WPF case walks through the settings states in a single window:

| Settings | Checked |
|---|---|
| Absent | No warning; the default drives are recorded with `coverage=full`; nothing is created in the settings folder |
| Valid, enrolled drive connected at E: | No warning; `3 of 3 drives saved`; one E: row; one lookup |
| Valid, enrolled drive disconnected | No warning; `2 of 3 drives saved. Fixture USB was not recorded (unavailable: not connected).`; E: not probed |
| Enrolled drive without a volume identity | Warning with that reason; recording `2 of 2 drives saved` plus the coverage note; the rejected profile is neither looked up nor probed and E: stores nothing; the warning survives the panel refresh after the recording, Refresh, and leaving and reopening the dashboard; settings and backup byte-identical (SHA-256) |
| Malformed JSON | Warning with "The DiskJanitor drive profiles are unreadable. Enrolled drives are paused."; file unchanged |
| Unsupported version | Warning with "Unsupported DiskJanitor drive profile version." |
| Valid but held open exclusively by another program | Warning; recording limited and says so; E: neither probed nor stored |
| Readable again | The warning stays until the settings are loaded again; the next recording loads them, the warning clears, `3 of 3 drives saved`, `coverage=full` |

At the end both files have the hashes they had when written by the test, no value of two bytes or less is stored (the sentinel scripted for E: while it must not be used), and C: has exactly one row per recording.

The state tests (`UnusableSettingsAreReportedAndNeverSilentlyReplacedByDefaults`) write valid settings with the production writer, including a verified backup, then damage the file in 11 ways: missing identity, blank identity, malformed JSON, empty file, unknown property, unsupported version, no profile list, wrong role, invalid mount, duplicate key and JSON `null`. For each they check the exact reason, the defaults, that no enrolled profile and no E: mount survives, the warning and note texts, that every file in the folder is byte-identical afterwards, that a recording under that load probes only C: and D:, and that restoring the valid text clears the failure. Separate tests cover an absent file and folder, valid settings, a file locked by another handle, a folder where the file should be, and valid settings with a disconnected drive.

### New regression tests

.NET, in `DashboardTests.cs` (25 new test cases, 50 Dashboard tests in total):

- R5: `AReassignedLetterGivesPriorityToTheDriveNowAtThatLetter`, `ADriveAtALetterNoProfileMentionsStillGoesFirstWhenSelected`, `ASelectionMadeDuringAHeldLookupIsHonouredWhenTheLookupFinishes`, `TheLatestSelectionWinsWhileSeveralProbesArePending`, `TheOtherDrivesFinishWhenTheSelectedDriveCannotBeRecorded` (4 cases), `DuplicateProfilesAtTheSelectedMountAreRecordedOnceAndFirst`, `WithNoSelectionNoDriveWaitsForAnother`.
- R6: `AnAbsentSettingsFileGivesTheDefaultsWithoutAWarning`, `ValidSettingsLoadEveryEnrolledDriveWithoutAWarning`, `UnusableSettingsAreReportedAndNeverSilentlyReplacedByDefaults` (11 cases), `SettingsThatCannotBeReadAreReportedUntilTheyCanBeReadAgain`, `ValidSettingsWithADisconnectedDriveLoadCleanlyAndNameTheDrive`.

The R5 tests hold and release every lookup, probe and write through events with bounded waits, and release everything on disposal.

WPF, in `scripts/tests/DashboardHistoryDriveCases.ps1`, run by `Test-DashboardUi.ps1` (92 new checks): `Invoke-ReassignedDriveLettersKeepPriority` and `Invoke-DriveSettingsFailuresAreVisible`. Gate waits are bounded at 30 s in the harness and 3 minutes in the app, and each case removes its hold files in cleanup.

**Order of work.** The R5 state tests were written and run against the code of `7bb8d69` first (6 failed), then the fix was made. The R5 WPF case uses only fixture features that `7bb8d69` already had, so it was also run against a build of that commit, where it fails at the first gate. The R6 tests need the new loader type, so the defect was reproduced on the old build instead (above). Three further mutations of the finished code were checked:

| Mutation | Result |
|---|---|
| M6: any drive may write at once (no priority) | 10 Dashboard test cases fail, including the earlier R2 tests |
| M7: a load failure is swallowed | 12 fail: all 11 `UnusableSettings…` cases and the locked-file test |
| M8: a profile from the rejected file is kept in the fallback | The same 12 fail |

All 50 pass with the fixes restored. No existing assertion was weakened or removed, and no scenario is skipped.

### Earlier guarantees

The existing cases are unchanged and ran in every Dashboard UI run below: 26 → 27 → 28 with marker identities `m:26` → `m:31` → `m:33` checked against stored rows, identical values in the same second, stale success and stale error, read-only Retry display, recovery under the right attempt, several unresolved outcomes, partial saves, the selected drive shown before a slow drive, one request at a time, focus and scroll position, the hidden and reopened dashboard, table rows readable through UI Automation, duplicate mounts, and no writes from display actions.

### Test results

| Check | Result | Exit code |
|---|---|---|
| `dotnet restore StorageChronicle.slnx` | Up to date; NuGet auditing was enabled and reported nothing | 0 |
| `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror` | 0 warnings, 0 errors | 0 |
| `dotnet test … --filter FullyQualifiedName~Dashboard` | 50 of 50 passed, 0 skipped (25 existing, 25 new) | 0 |
| `dotnet test StorageChronicle.slnx -c Release --no-build` | 383 of 383 passed, 0 skipped (358 before, 25 new) | 0 |
| `git diff --check`, `git diff --cached --check` | Clean | 0 |
| `scripts/tests/Test-DashboardUi.ps1`, six full runs | 448 of 448 (356 existing, 92 new) on five runs; 447 of 448 on one run (below) | 0 five times, 1 once |
| R5 and R6 WPF cases alone, five repeats | 92 of 92 each time | 0 |
| Same-window 26 → 27 → 28 case alone, ten repeats | 100 of 100 each time | 0 |
| `scripts/tests/Test-JanitorLayout.ps1` | 42 of 42 measurements | 0 |
| `scripts/tests/Test-SnapshotManagerUi.ps1` | 74 of 74 | 0 |
| `scripts/tests/Test-EnrolledDriveUi.ps1` | 8 of 8 | 0 |

Both new WPF cases ran in every full run: the log of each run contains their checks and the `R5 evidence` line.

**One failed check, not explained.** In the second full Dashboard run the existing check "Record 27: keyboard focus, the expander and the scroll position are kept" failed with `focus=False` (expander and scroll position were as expected, and every other check of that step passed). It did not recur in the four full runs and ten single-case repeats that followed, 1 failure in 17 executions of that check on this code.

- Keyboard focus is reported only for the foreground window. A direct experiment on a sandboxed app confirmed that: with another window in front the Record button reported `focus=False`, and `focus=True` again when the app's window was back in front.
- The computer was in interactive use during these runs, so the app's window may not have been in the foreground at that moment. The failed run did not record that, so this explanation is likely but not proven.
- The check now reports, when it fails, whether the button had focus before the click and whether the app's window was in the foreground before and after. Its assertion is unchanged.
- The focus logic in the app was not changed by R5 or R6. The same guarantee is also asserted in the R2 case ("keyboard focus is back on Record"), which passed in all six runs.

The scheduling, lifecycle and end-to-end engine harnesses were not rerun: this work changes no engine or scheduling code.

Problems met on the way, none in the product:

- One test's gate name was built from the wrong characters of the volume identity, so four test cases failed for the wrong reason on the first run. Fixed before the before/after comparison was taken.
- A scratch script (not in the repository) declared a string parameter named `$App` and then assigned the started application to `$app`. The app object became a string, the script failed in cleanup and left one sandboxed app process running, which also kept the shell waiting. I stopped that one process by its ID and removed its sandbox folder. The harness itself was not affected.
- The app's item status for the settings state was first put on the drive list, which has no automation peer. It is on the status line now.

### Limits and remaining risks

- **Real volumes.** Lookups, probes and letters are scripted. No physical drive was unplugged, reconnected or given a new letter.
- **Drives that are not on screen can wait for a lookup.** While the selected drive has not been identified, the other drives do not write until every lookup has answered. A lookup that never returns therefore holds their writes, as it already holds the request open. The selected drive is not affected.
- **A selected drive that hangs.** As before, other drives wait for the on-screen drive's outcome unless the selection changes.
- **Fallback scope.** With unusable settings the app shows and records the system drive and D: (when present), the same defaults as with no settings. A Data drive that the user keeps at another letter is not covered until the settings load, and the warning says which drives are covered.
- **Reason text.** The reason comes from the loader. A file-system error is shown in the operating system's language and can include the path of the settings file.
- **Drive cards.** A lookup that throws while the cards are built still replaces all cards with a visible "Drives unavailable" message. That is not silent, and it was not changed here.
- **Unreadable settings** were reproduced with an exclusive file lock and with a folder in place of the file. Access-control failures were not reproduced.
- **Scaling and accessibility.** Only 100% scaling; no high contrast or real screen reader.

## T03 follow-up 3 — review findings R7–R8

| Item | Value |
|---|---|
| Starting commit | `5a4fc0c` on `main` (third review of implementation `6ef1426`, tracker `62ca85f`) |
| Tested commit | The T03 implementation commit that adds this section (SHA on the T03 row of `DEVELOPMENT_TASKS.md`). The checks ran on a working tree identical to it. |
| Environment | Windows 11, .NET SDK 10.0.403, Windows PowerShell 5.1, 100% display scaling |
| Baseline at `5a4fc0c` | Dashboard .NET tests 50, full solution 383, Dashboard UI 448, layout 42, Snapshot manager UI 74, enrolled-drive UI 8 |

The third review confirmed R1–R6 and found two more defects. Both are fixed here. Where this section and the sections above differ, this section describes the current behaviour.

**A correction to the previous section.** It reported a Release build with warnings as errors as clean. That build was incremental: it did not recompile the test project after the last test edit, so it never saw the warning that a fresh compilation turns into an error. Every build reported in this section used `--no-incremental`.

### Resolution matrix

| Finding | Root cause in `6ef1426` | Fix | Evidence |
|---|---|---|---|
| R7 fresh Release build fails | `Snapshot(string folder)` in `DashboardTests.cs` passed `Path.GetFileName` straight to `ToDictionary`. Its return type is `string?`, so the inferred key type was nullable and the compiler reported CS8714; the trailing `!` applied to the dictionary, not to its key type. | The key comes from `FileInfo.Name`, which is never null. Same inventory, comparer and byte comparison. Nullable analysis and warnings as errors unchanged. | Fresh strict build: exit 1 with CS8714 before, exit 0 with 0 warnings after |
| R8 queued writers ignore a later selection | Eligibility was checked under the monitor, but the write slot was a `SemaphoreSlim` taken afterwards. Once a drive passed the check it sat in the semaphore's queue, and a later selection change could not take that place away. | The semaphore is gone. A single write turn is granted under the same lock that holds the selection, at the moment it becomes free, from the state at that moment. | 10 new state tests; WPF case with three scenarios; before/after probe 3/3 G: vs 3/3 Z: |

### R7 — fresh compilation

Commands, run separately on SDK 10.0.403:

```
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror --no-incremental
```

| Code | Result | Exit code |
|---|---|---|
| `5a4fc0c` (`6ef1426` sources) | `DashboardTests.cs(943,9): error CS8714` — `string?` cannot be the `TKey` of `ToDictionary` | 1 |
| Fixed | 0 warnings, 0 errors | 0 |

The fixed `Snapshot` still lists every file of the folder with `DirectoryInfo.GetFiles`, keys them by name with `StringComparer.OrdinalIgnoreCase` and compares their exact bytes, so a file that is added, changed or removed still fails the tests that use it. No other `ToDictionary` over `Path.GetFileName` exists in the solution, and the fresh build reports no other nullable warning.

### R8 — the latest selection decides the next write

**Before (`6ef1426`, sandbox, four drives E:, F:, G:, Z: with one stored reading each, E: selected).** `write-F`, `probe-G`, `write-G`, `probe-Z` and `write-Z` held. After E: was stored and F: was inside its write, `probe-G` was released, Z: was selected, `probe-Z` was released, and then `write-F` was released. The reviewed build cannot report when a drive starts waiting, so this probe allowed 1.5 s after each release for that.

```
reviewed build, run 1-3: next write after F: went to G: | rows F:=2 G:=1 Z:=1 | selected Z:\ | chart drive=Z:\;markers=1;latest=m:4
fixed build,    run 1-3: next write after F: went to Z: | rows F:=2 G:=1 Z:=1 | selected Z:\ | chart drive=Z:\;markers=1;latest=m:4
```

(The rows are counted while the next writer is held at its own write gate, so no new G: or Z: row exists yet in either build.)

At state level, the new tests were first run against the reviewed write path with only tracing added. In five runs, 3, 3, 4, 3 and 3 of the 10 new test cases failed; the review's four-drive sequence failed in 3 of 5 runs and "the last of several selections decides" in 5 of 5. All 10 pass on the fix.

**Change (`StorageChronicle.Core/FreeSpaceHistory.cs`, `FreeSpaceRecording`).**

- The `SemaphoreSlim` write gate is replaced by one write turn, `_writing`, guarded by the same lock (`_turns`) as the selection, the verified mounts and each drive's progress.
- A drive that has its reading marks itself waiting and, under that lock, waits until `MayWrite` says the turn is free and it is the one to take it. It takes the turn in the same step. There is no queue position to hold on to.
- `MayWrite`, evaluated afresh on every wake-up:
  1. If a drive holds the turn, nobody else gets it. A write that has begun always finishes.
  2. If the drive on screen (verified mount equal to the current selection) has no outcome yet, only it may take the turn, and as soon as it is waiting.
  3. If something is selected but no verified mount matches it yet and a lookup is still out, nobody takes the turn: that lookup may yet be the drive on screen.
  4. Otherwise, the waiting drive earliest in drive order takes it.
- The turn is given back in a `finally`, whatever the write did, and every waiting drive is woken.
- Every state change that can alter the answer (a drive starts waiting, a lookup answers, a drive finishes, the turn is returned, the selection changes) happens under the lock and wakes all waiters with `Monitor.PulseAll`, so no wake-up is lost and nobody acts on a stale selection.
- No drive holds the turn while waiting for another drive. A drive waiting for its turn holds nothing.
- Unchanged: identity verification, case-insensitive deduplication, one attempt and one row per distinct connected drive, outcome reporting before anyone else is let through, one final announcement per request, and Record re-enabled in a `finally`.
- New diagnostic `Trace` hook ("ready", "writing", "written"), reported in the order the steps take effect. The installed app does not set it. In the sandbox the fixture writes it to `dashboard-fixture.log`, which is how the WPF case observes that a drive is queued instead of guessing.

**Invariants and why they hold.**

| Invariant | Why it holds |
|---|---|
| SQLite writes are serialised | `_writing` is set and cleared only under the lock, and `MayWrite` refuses while it is set. Every state test counts overlapping writes; the maximum is 1 everywhere. |
| The latest selection decides the next write | The decision is taken when the turn is granted, from `_selected` as it is then, under the same lock that `Prioritize` takes. |
| An in-flight write finishes | Rule 1. |
| No stale priority | Nothing is decided ahead of time; a waiting drive re-evaluates on every wake-up. |
| A selected drive that fails, is unavailable or absent does not block the rest | It gets an outcome (rule 2 ends), or its lookup answers with nothing (rule 3 ends), or nothing ever matches and every lookup has answered (rule 3 ends). |
| No starvation | The waiting set shrinks by one each time the turn is returned; with no preferred drive pending, rule 4 always names a waiting drive. |
| No deadlock | The lock is never held during a probe, lookup or write, and no drive waits while holding the turn. |

### New regression tests

.NET, in `DashboardTests.cs` (10 new test cases, 60 Dashboard tests in total). Each holds and releases lookups, probes and writes through events with bounded waits, observes "ready" (queued) and "writing" (given the turn) through the trace, counts overlapping writes, and releases every hold on disposal:

| Required coverage | Test |
|---|---|
| The review's four-drive sequence; a selection after another drive queued | `ADriveSelectedAfterAnotherWasQueuedStillGetsTheNextWrite` |
| Several already-queued drives; rapid consecutive selections | `TheLastOfSeveralSelectionsDecidesAmongDrivesAlreadyWaiting` |
| Back to a previously selected drive that has already finished | `SelectingADriveThatHasAlreadyFinishedHoldsNobody` |
| To a drive that cannot be measured, whose lookup throws, that is not connected; to nothing | `AWaitingDriveFollowsASelectionThatCannotBeRecorded` (4 cases) |
| The drive holding the turn fails its write | `AFailedWriteStillPassesTheTurnToTheSelectedDrive` |
| Two profiles at the newly selected mount, spelled differently | `DuplicateProfilesAtTheNewlySelectedMountGetTheNextWriteOnce` |
| Every remaining drive completes; no deadlock, starvation, overlap or duplicate | `EveryDriveIsWrittenOnceHoweverTheSelectionMoves`: 150 requests of eight drives with random missing and failing drives and a second thread changing the selection continuously |

WPF, `Invoke-QueuedWritersFollowLatestSelection` in `scripts/tests/DashboardHistoryDriveCases.ps1`, run by `Test-DashboardUi.ps1` (33 checks). It waits for "ready G:\" and "ready Z:\" in the fixture log before releasing F:, so the queue state is established, not assumed. Three scenarios in one window:

1. The review's sequence (above). Before G: is released it checks: F: has committed; the next "writing" entry is Z:; Z: has exactly one new row; Z:'s count, latest label, first table row and rendered marker equal that row; the Z: selection is kept; G: has no new row; the request is still running; a repeated activation is refused. After release: one new row per drive, no duplicate, `4 of 4 drives saved`, one announcement, Record enabled.
2. The selection moves to Z:, which then cannot be measured. G:, already waiting, is not given the turn until Z:'s outcome is known; then everything finishes with `3 of 4 drives saved` and the Z: failure named.
3. The selection moves to Q:, which has history but is not recorded. Nobody waits for it: `4 of 4 drives saved … Q: was not part of this recording.`

**After (each of the three full Dashboard UI runs printed the same evidence line while G: was held):**

```
chart view=5;drive=Z:\;markers=2;latest=m:8      newest stored Z: row m:8      rows E:=2 F:=2 G:=1 Z:=2
turns: E: F: Z: G:
feedback state=Recording;attempt=1;finished=3;saved=3;shown=m:6,m:7,m:8;unshown=;seq=0
```

The rendered last Z: marker is `m:8`, the row SQLite holds for Z:'s new reading. G: still has only its seeded row, the request is still running and nothing has been announced. The write turn went E:, F:, Z:, G:.

### Test results

| Check | Result | Exit code |
|---|---|---|
| `dotnet --version` | 10.0.403 | 0 |
| `dotnet restore StorageChronicle.slnx` | All projects up to date; NuGet auditing enabled | 0 |
| `dotnet build StorageChronicle.slnx -c Release --no-restore -warnaserror --no-incremental` | 0 warnings, 0 errors | 0 |
| `dotnet test … --filter FullyQualifiedName~Dashboard` | One test assembly discovered; 60 of 60 passed, 0 skipped (50 existing, 10 new) | 0 |
| `dotnet test StorageChronicle.slnx -c Release --no-build` | One test assembly discovered; 393 of 393 passed, 0 skipped (383 before, 10 new) | 0 |
| `git diff --check`, `git diff --cached --check` | Clean | 0 |
| `scripts/tests/Test-DashboardUi.ps1`, three full runs | 481 of 481 each (448 existing, 33 new) | 0 |
| R5, R6 and R8 WPF cases alone, five repeats | 125 of 125 each (92 + 33) | 0 |
| R8 before/after probe, three runs per build | Reviewed build: next write to G: 3 of 3. Fixed build: to Z: 3 of 3 | 0 |
| R8 state tests on the reviewed write path, five runs | 3, 3, 4, 3 and 3 of 10 failed | 1 |
| `scripts/tests/Test-JanitorLayout.ps1` | 42 of 42 measurements | 0 |
| `scripts/tests/Test-SnapshotManagerUi.ps1` | 74 of 74 | 0 |
| `scripts/tests/Test-EnrolledDriveUi.ps1` | 8 of 8 | 0 |

The new WPF case ran in every full Dashboard run: each log contains its checks and its evidence line. The R1–R6 cases, the 26 → 27 → 28 case with markers `m:26` → `m:31` → `m:33`, and the focus check with its foreground diagnostics are unchanged and passed in every run. No existing assertion was weakened or removed, and nothing is skipped. The scheduling, lifecycle and end-to-end engine harnesses were not rerun: this work changes no engine or scheduling code.

### Disturbances while verifying

During part of this work the computer was heavily used by other programs: CPU at 100% for minutes at a time from unrelated builds and test runs, and an automation tool that sends real mouse and keyboard input was active. Three runs of the new WPF case at that time gave one pass, one run in which the drive selection changed from Z: to Q: in the middle of a request (8 failed checks, all consequences of that selection change), and one run in which the sandboxed app window never appeared (harness timeout). The Dashboard-filtered .NET run took 3 min 51 s instead of about 45 s. None of these reproduced once the load had gone; the results above were all taken afterwards. The selection change could not have come from the app: Q: is selected only by the case's own third scenario, which had not started. It is consistent with stray input reaching the combo box, and it is the same kind of foreground interference that explains the earlier one-off focus failure.

### Limits and remaining risks

- **Real volumes.** Lookups, probes, letters and write failures are scripted. No physical drive was unplugged, remounted or hung.
- **A selected drive that hangs.** Other drives wait for the on-screen drive's outcome unless the selection changes, as before. A probe or write that never returns keeps the request open and Record disabled.
- **Order among the remaining drives** is drive order, not arrival order. That is deliberate (deterministic and starvation-free) and is visible only in which of two non-selected drives writes first.
- **Trace hook.** It runs under the recording's lock. The sandbox fixture writes to a file there; the installed app sets no trace.
- **Scaling and accessibility.** Only 100% scaling; no high contrast or real screen reader.
