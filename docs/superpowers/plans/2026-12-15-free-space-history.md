# StorageChronicle free-space history repair plan

> **For the implementing agent** — Read the entire plan. Use the executing-plans skill if available. Fix same-window recording first, then improve chart readability. Keep these changes independently reviewable from the [retention and retry repairs](2026-12-12-storagechronicle-v0.2.2-repairs.md).

**Goal** — When someone clicks **Record free space now**, they can immediately tell whether the selected drive was recorded, when it was measured and how its free space changed. They never need to restart, resize, switch tabs, change drives or press Refresh to see a committed sample.

**Architecture** — Keep SQLite as the source of stored observations. Build one immutable view of the selected drive and time range. Derive the plot, visible count, latest reading, change and accessible table from that view. Keep separate drive-card probes and unrelated dashboard work off the path to showing the new sample.

**Tech stack** — Windows x64, .NET 10, WPF, SQLite and the existing Windows PowerShell UI automation harness.

**Spec** — This is the standalone implementation brief for the reported v0.2.1 Dashboard issue. Source reviewed at [24e1c31](https://github.com/Wanderkind/StorageChronicle/tree/24e1c3166538f05d34164691975b4cb7af818400). Later branches may move these code paths. The reported symptom is confirmed by the user. The suspected cause below requires a failing regression or runtime trace before claiming a diagnosis.

## Global constraints

- Preserve all measured values, precision, sources, existing snapshots, database locations, selected drive, schedules, approvals and cleanup settings. Do not edit historical readings to improve the picture.
- Keep the existing recording scope. One click attempts each distinct connected drive already covered by the app. The drive selector filters the view. Clarify this in the UI. Do not silently introduce automatic sampling, filesystem scans, cleanup, elevation or a new task.
- Refresh, navigation, resizing, filtering and inspecting points are read-only. They must never insert a measurement. Keep the dashboard usable without DiskJanitor.
- Use invented fixture data and the existing isolated dashboard sandbox. Never record against the live database or change the host registry, task, engine or display settings for tests. Keep real screenshots, paths and measurements out of commits.
- Make focused local commits. Do not publish, push or replace installed software without separate authorization.

## Review focus

| Scenario | Expected visible outcome |
|---|---|
| Drive and available drive list stay identical | The latest point, count, summary and table update together |
| Two samples have identical free bytes or share a pixel | Both timestamps remain inspectable and the latest is identified |
| A slow earlier refresh finishes after a record | It cannot overwrite newer data, feedback or drive selection |
| A write commits but a later read fails | The app reports the saved reading and offers a read-only retry |
| A month of sparse history contains a dense recent cluster | The user can inspect recent changes without misrepresenting elapsed time |

## 0. Establish the baseline

- [ ] Inspect `StorageChronicle.App/DashboardControl.xaml` and code-behind, `DashboardViewModel.cs`, `MainWindow.xaml` and code-behind, `StorageChronicle.Core/DashboardSummary.cs`, `SqliteSnapshotRepository.Dashboard.cs`, `StorageChronicle.Tests/DashboardTests.cs` and `scripts/tests/Test-DashboardUi.ps1`.
- [ ] Read the sandbox setup in `scripts/tests/New-JanitorSandbox.ps1`. Inject a deterministic drive reader and UTC clock through testable code if needed. The harness must refuse live configuration. Capture the starting commit, test counts and observed behavior before changing production code.
- [ ] Trace a single click through `Record_Click`, `RecordVolumeMeasurement`, `RefreshAsync`, `ListVolumeMeasurements`, `SeriesChoice_SelectionChanged`, `ShowSeries` and `DrawChart`. Capture the selected root, operation version, inserted timestamp, database row count, loaded count, displayed count and final rendered sample ID. Use fixture-only instrumentation.
- [ ] In the reviewed source the nonempty refresh path replaces the combo box items and restores the selection. Series construction relies on SelectionChanged. WPF may preserve an equal selection without raising that event. Separately, the success text is overwritten during refresh, and nearby readings can map to the same pixel. Distinguish failed persistence, stale view state and visually overlapping points. Do not assume every symptom has one cause.

## 1. P0 — Show the committed reading in the same window

**Start with the regression** — Add `RecordSameDriveUpdatesHistoryWithoutRestart` to the WPF harness. Add pure state tests to `DashboardTests.cs`. A repository-only test cannot establish that the plot changed.

- [ ] Open a sandbox database with 26 valid C: readings and several D: readings. Keep C: selected and the same drive list. Inject a new C: value sufficiently different to move the last marker, at a known later time. Click Record once. Do not touch the window again before assertions.
- [ ] In the same process and window, wait on observable completion with a bounded timeout. Verify one new row per successful drive, C: still selected, 27 valid C: readings in the unfiltered fixture, the new timestamp and bytes in the table, updated latest label, and a rendered final marker bound to the new sample. Check actual canvas geometry or an automation peer exposing the rendered marker. A changed status string alone is insufficient.
- [ ] Repeat without switching drives. Record 28 must appear. Repeat with D: selected, an initially empty history, one available drive, a second reading identical in value and two readings within one second. Restart once **after** the same-window assertions to verify persistence and no duplicate inserts.

**Repair**

- [ ] Extract one method such as `ApplyHistory(measurements, selectedRoot, range)` in the dashboard. On the UI dispatcher update the observation collection, reconcile the drive options, preserve the current selection, then explicitly build and show the series once even when the selected string is unchanged. Call the same rendering path on deliberate drive or range changes. Suppress transient selection callbacks during rebinding. Handle empty data explicitly.
- [ ] Treat persistence and rendering as separate operations. After commit, refresh the selected history immediately from committed rows or a verified returned sample followed by reconciliation. Do not wait for unrelated folder growth, storage totals, drive cards or a slow secondary drive before showing a successful selected-drive result. Keep database and drive I/O off the UI thread.
- [ ] Use operation IDs and cancellation to reject obsolete reads, including obsolete error callbacks. If the user changes drives while recording, preserve their new selection and update the correct drive's cache. If a refresh supersedes an in-flight write, schedule a post-commit read. Never let a pre-commit result win.
- [ ] Disable repeat activation while a recording request is active. Restore controls in a finally path. Repeated deliberate clicks after completion each create one observation per successful drive. Preserve scroll position, keyboard focus and the readings expander. A zero-sized or hidden canvas must render the newest state when arranged.
- [ ] Keep record feedback beside the button. Show selected drive, measured free space, local timestamp with seconds and any skipped drives. For example, “C: recorded at 14:32:08 · 18.42 GiB free · 2 of 2 drives saved.” Keep feedback visible through unrelated panel refreshes. Announce completion once to assistive technology.
- [ ] Track actual results per drive. If C: fails and D: succeeds, name both outcomes. If the database read fails after commit, say “Saved. History could not reload.” Offer **Retry display** that never inserts another row. If the write fails, leave the prior graph visible with a stale indication. Do not plot a fabricated zero, a speculative success or a duplicate.
- [ ] Refresh history after successful snapshot saves and history removals, and on Dashboard activation. Reuse existing navigation hooks and coalesce redundant requests. A manual Refresh rereads stored evidence only. No new background sampler is required.

## 2. P1 — Make recent changes easy to see

The reported view spans roughly a month. Most of the chart is empty, while recent readings occupy a narrow area. Only the endpoint dates and extreme GiB labels are visible. A new point can be almost indistinguishable from its predecessor.

- [ ] Put the latest observed free space, its local timestamp and signed change from the previous valid reading above the plot. Label elapsed time and use MiB for small deltas. Use an explicit no-previous-reading state. Show a real zero distinctly from unknown. Avoid implying that a difference between samples was caused by cleanup.
- [ ] Offer **24 h**, **7 days**, **30 days** and **All history**, with **7 days** as the proposed opening range. If a drive has only older history, show the last known reading and a visible way to view it. Preserve an explicitly chosen range during recording. A rolling range must advance to include the new reading. Label visible versus total valid counts.
- [ ] Keep a proportional UTC time axis with local labels. Use hour and minute ticks for short windows, dates for longer windows and enough intermediate ticks to judge elapsed time. Replace the current fixed 12-hour padding on either side of short series with range-aware scaling. Use timestamp precision finer than whole seconds. Distinguish repeated local times when necessary.
- [ ] Add subtle horizontal grid lines and readable intermediate GiB ticks. Include units, avoid duplicate rounded labels and keep constant-value series legible. Use measured WPF label sizes rather than estimating width from character count. Pad the plot so endpoint markers and labels stay inside its bounds.
- [ ] Give the newest observation a distinct outline and a nearby value label. Use hover, focus or keyboard selection to inspect exact local time, free space, capacity if available, source and difference from the prior sample. Keep table and marker selection synchronized. For overlapping markers, expose every reading in chronological order with a count or cycling control. Do not jitter timestamps or invent slopes.
- [ ] Keep meaningful gaps disconnected. Do not compress missing time, smooth sparse points or extrapolate to now. A single observation is a dot. Keep unavailable observations out of numeric totals and expose missing-data information. Unit-test widely separated pairs, irregular samples and missing readings between valid records.
- [ ] Preserve the readings table as a keyboard-accessible equivalent. Distinguish manual readings from snapshot start and end. Identical timestamps must have deterministic ordering using source and row identity. Format values consistently across the marker, summary and table.

## 3. P1 — Give history enough room and keep it accurate at scale

- [ ] On Dashboard reclaim unused space from the fixed 175-unit snapshot summary row and inactive comparison controls. Check initial startup as well as tab transitions in `MainWindow.xaml.cs`. Keep Take snapshot and comparison workflows reachable. Restore their controls and prior choices on the correct tabs. Do not change DiskJanitor layout.
- [ ] Replace the fixed 190-unit chart with a responsive plot and an **Expand chart** or equivalent focused view. At 1120 × 760, aim for at least 260 device-independent pixels of plot height when the history section is in view. At 850 × 600 keep drive, range, Record and latest feedback accessible, with usable scrolling or expansion. Avoid nested scroll traps.
- [ ] The repository currently limits the combined results across volumes to 2,000 before selection. Filter by drive and time in SQLite before limiting or paging. Populate drive options independently of that cap. Preserve both snapshot endpoints and explicit readings. Do not label a truncated result “All history.” Keep measurement times in UTC and range boundaries deterministic.
- [ ] For large histories use bounded rendering and a paged or virtualized table. If reducing the plotted point count, preserve endpoints, extrema, newest reading and gap boundaries. Calculate counts and changes from original data. A quieter drive must remain selectable even after another drive has over 2,000 newer readings.
- [ ] Check high contrast, keyboard-only navigation, screen-reader descriptions, long localized dates, narrow windows and 100%, 125%, 150% and 200% scaling where available. The latest point must be identifiable without color. Keep chart interaction responsive and avoid one heavyweight control per historical reading at scale.

## 4. Acceptance and evidence

- [ ] Exercise rapid clicks, delayed out-of-order loads, changing the selected drive mid-record, stale error callbacks, hidden/reopened tabs, DB busy, a partial multi-drive save, offline media, same-value readings, a real zero and an unavailable reading. Verify no unintended writes from any display action.
- [ ] Seed an uneven month with 26 samples, a long gap and a dense recent cluster. Verify the recent range is readable, full history preserves elapsed time, and the new point can be identified even at identical values. Repeat with over 2,000 records on the other drive and a large synthetic history.
- [ ] From the repository root, run the commands below separately. Inspect the dashboard harness parameters before invoking it. Use the sandboxed release gate on a clean local commit. Confirm tests were discovered and the new WPF scenario actually ran.

```powershell
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build --filter FullyQualifiedName~Dashboard
dotnet test StorageChronicle.slnx -c Release --no-build
git diff --check
git diff --cached --check
.\scripts\verify-release-candidate.ps1 -UiTests
```

- [ ] Update README with recording scope, refresh behavior, history windows and gap semantics. Write `docs/VERIFICATION_free-space-history.md` with the tested SHA, actual root cause, old failure, corrected results, visible counts, marker identity, record-to-display latency and test environment. Include before/after evidence from synthetic fixtures only. Report untested UI configurations and blockers explicitly.
- [ ] Do not call the primary defect fixed unless a newly committed observation appears in the existing visible window without any extra user action. Report local commits and remaining risks for review.
