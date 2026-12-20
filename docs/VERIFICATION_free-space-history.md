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
