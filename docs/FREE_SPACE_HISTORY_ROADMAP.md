# Free-space history roadmap

**Status** — Proposed product direction. The version numbers below suggest a sequence, not release commitments. This document grants no permission to deploy software, collect readings, enable automation or remove data.

StorageChronicle should help users answer four questions. How much space is available? When did it change? What evidence explains the change? What can I do about it?

Keep a compact summary on the Dashboard. Give **History** its own workspace for long-term recording, exploration and investigation. Keep history usable without DiskJanitor installed.

## Priorities and dependencies

| Proposed milestone | Deliverable | Acceptance milestone |
|---|---|---|
| v0.2.2 | [Retention and retry safeguards](superpowers/plans/2026-12-12-storagechronicle-v0.2.2-repairs.md) | Invalid settings cannot authorize removal or stale retries. |
| v0.2.3 | [Immediate refresh and chart repairs](superpowers/plans/2026-12-15-free-space-history.md), dedicated History tab | A saved reading appears in the open window without any additional interaction. |
| v0.3.0 | Durable independent measurements and opt-in recorder | Removing snapshot details preserves observations. Recording works while cleanup is disabled. |
| v0.3.1 | Interactive chart, significant events, thresholds and descriptive statistics | A user can identify a measured change, inspect its evidence and see gaps. |
| v0.3.2 | Select a period and investigate | Show the closest compatible snapshots, actual comparison window and unexplained differences. |
| v0.4.0 | Advanced management, portability and optional forecasting | History can be exported and restored. Insufficient evidence suppresses predictions. |

The most important investments after the immediate refresh fix are **preserving measurements independently**, **recording without cleanup** and **investigating a selected interval**. Defer forecasting until reliable sampling and coverage reporting are in place.

## 1. Make recorded history visible immediately

At the [reviewed baseline](https://github.com/Wanderkind/StorageChronicle/tree/25b6858b0355101b77dd64b0903f465ed27930e9), refreshing the dashboard can leave an unchanged drive selection with stale series state. The current chart can also place distinct measurements at the same pixel.

- Rebuild the selected series explicitly after a successful write. Update count, latest value, timestamp, marker and accessible table together. Preserve selection, focus, range and scroll position. Do not depend on selection-change or resize events.
- Report per-drive failures and distinguish a failed write from a successful write followed by a failed reload. A display retry must never insert another reading.
- Preserve the current manual action's scope and label it clearly. Recording, refreshing the display and taking a snapshot are separate actions.
- Retrieve drive choices independently of the existing global 2,000-row limit. Filter by volume and time before paging. Show true visible and total counts.
- Accept a series of unchanged values as real observations. Use smaller units for small differences and let the user inspect every timestamp even when markers overlap.

The linked chart plan contains the detailed WPF reproduction and acceptance tests. Ship that fix independently of the later background recorder.

## 2. Give measurements their own lifecycle

### Why this matters

The current repository combines snapshot start and end readings with explicit rows in a query. Removing a snapshot therefore also removes those observations from the chart. Drive-letter grouping can join unrelated devices or split the history of one device. Snapshot scanning uses total volume free space while dashboard recording uses space available to the current user. Under quotas those numbers can differ.

### Storage contract

Use a lightweight independent series in the existing local SQLite store unless measurements justify another design. Do not require keeping a full file inventory to preserve a reading.

| Field group | Information to retain |
|---|---|
| Observation | Stable ID, capture UTC with original precision, deterministic tie-breaker, source and event ID |
| Volume | Stable volume identity when verified, observed mount and label, capacity at capture, identity confidence |
| Values | Total free bytes and user-available bytes as separate nullable integers, plus metric provenance |
| Quality | Success, failed probe, offline or missing value, coarse reason and recording session where applicable |
| Relationships | Optional snapshot, cleanup, annotation or recording references that can survive deletion of the parent detail |

- Choose and label the displayed metric. Never splice incompatible metrics into a single apparent trend. Keep true zero distinct from unavailable. Derive used space only from compatible capacity and total-free samples.
- Backfill existing snapshot endpoints and dashboard readings transactionally, with a unique source key for each event and phase. Rerunning migration must not duplicate rows. Keep distinct readings even when timestamps or byte counts coincide. Verify counts and values before changing the read path.
- Preserve original source labels and mark legacy drive-letter-only data as unresolved unless identity can be proved. Never silently join a replacement volume to an older timeline. Provide an explicit review path for ambiguous legacy mappings.
- Make future snapshot endpoint capture durable with the successful save. Keep cleanup observations even when detailed logs expire. If their origin is removed, show “Details no longer available.” Avoid foreign-key cascades that delete the series.
- Index by volume and observation time. Test interrupted upgrades, rollback, backup and restore, duplicate events, volume remounts, reused letters, capacity changes and mixed metric availability.

**Acceptance** — With three snapshots and four explicit readings on one volume, migrate all ten valid observations exactly once. Delete one snapshot through the manager and another through authorized retention. Six snapshot observations and four explicit observations must remain queryable. Detailed links should reflect what still exists.

## 3. Record automatically without authorizing cleanup

Offer per-drive **History recording** settings independent of automatic cleanup. The following are proposed defaults for new profiles.

| Setting | Proposal |
|---|---|
| Periodic recording | Off until explicitly enabled |
| Interval | 15 minutes, configurable independently per volume |
| Sign-in and resume samples | On when periodic recording is enabled |
| While the app is closed | Supported with explicit background authorization |
| Snapshot and cleanup observations | Preserve measured before/after values from operations the user already authorized |
| Wake a sleeping computer | Off |
| Automatic history deletion | Off |

- A lightweight probe reads volume counters only. No directory traversal, hashing, snapshot creation, cleanup preview, deletion or elevation. Use a quiet background worker with a narrow recording-only interface. Do not start the cleanup engine to collect a reading.
- Enabling, disabling or rescheduling recording must never touch DiskJanitor permissions, timers, checkpoints or retries. Make the two next-run indicators distinct. Turning recording off cancels future periodic work for that drive.
- Coordinate app and worker to prevent duplicate scheduled samples. Preserve deliberate manual observations. Coalesce coincident resume and scheduled ticks, respect battery preferences and avoid bursts after sleep. Never manufacture missing samples.
- Store bounded diagnostics for missed readings and failures. Distinguish offline, sleeping when known, recording disabled, database busy, failed probe and genuinely unknown gaps. Keep failed writes visible. Use bounded retries and idempotent writes.
- Show last successful observation, next due time, recorder health and an estimated storage budget. At 15 minutes, two continuously monitored drives produce 70,080 scheduled observations in 365 days. At a hypothetical 250–500 bytes per indexed observation that is about 17–33 MiB annually. Benchmark actual storage, CPU, wakeups and battery cost before promising a footprint.
- Test all combinations of recording and cleanup enabled or disabled, app closed, multiple windows, restart, unplug, low battery and a locked database. Prove that recording alone never invokes cleanup.

## 4. Design the History workspace

**Top row** — Drive picker, metric, Record now, recording settings and last successful capture. Hide unrelated snapshot comparison controls on this page.

**Summary** — Current or last observed free space with age, observed 24-hour and seven-day change, and lowest observed value in view. If no nearby baseline exists, show unavailable or display the actual interval. Never present an old reading as live.

**Plot** — Give the timeline most of the window. Include 1 hour, 6 hours, 24 hours, 7 days, 30 days, 90 days, 1 year, All and Custom. Keep the simpler presets from the initial repair available. Offer a fullscreen or expanded view.

- Mouse-wheel zoom around the cursor, drag to pan, explicit interval-selection mode, double-click to reset, crosshair, previous/next sample and keyboard equivalents.
- **Follow latest** advances a rolling window while enabled. Pause it during inspection of older readings. Show a new-readings indicator and one action to return to the latest point. Remember range and display preferences per drive.
- Views for free bytes, used bytes, free percentage, change between readings, estimated rate and observed daily minimum/maximum. Offer GiB, GB and MiB, adjustable grid and points, source filters, zero baseline, automatic scale and locked vertical bounds.
- Use a proportional time axis with local labels and UTC ordering. Retain exact times for repeated local hours. Separate known outages, missing samples and incompatible data. The current median-spacing rule can connect two readings weeks apart. Use expected recording cadence when known and a conservative explicit gap limit for sparse manual series. Never infer continuous coverage from two points.
- Preserve extrema, gaps, endpoints and selected events when reducing rendering density. Use original records for statistics. Support synchronized drive comparison, including percentage view for disks of different capacities.
- Provide an accessible readings table with time, source, value, change, capacity and status. Support high contrast, large text, keyboard navigation and meaningful screen-reader descriptions.

**Below the graph** — Significant events, annotations, selected-period investigation, the readings table and export controls. Keep the Dashboard summary linked to the exact drive and range.

## 5. Detect and explain events

Offer configurable detection rules, initially as suggestions. Users should be able to disable a rule, tune its sensitivity and suppress repeated notifications. Detection never grants deletion permission.

| Event | Example rule |
|---|---|
| Sudden loss or recovery | More than 1 GiB between observations no more than 30 minutes apart |
| Major decline | More than 5 GiB within an observed 24-hour window |
| Sustained consumption | Repeated declines across enough well-spaced samples |
| Low space | A measured crossing of the applicable preventive or urgent threshold |
| New low | Lowest observed value during the chosen period |
| Missing history | Expected capture overdue beyond an appropriate tolerance |

- Group repeated alerts for one incident. Show observed endpoints and elapsed time. A gap of eight hours cannot establish a 30-minute event. Describe the time of a threshold crossing as a window unless measured directly.
- Overlay optional cleanup targets and trigger lines. Distinguish historical thresholds from current reference values. Retain effective settings timestamps if historical overlays are offered.
- Add markers for manual and scheduled cleanup, deferred and interrupted attempts, snapshots, comparisons, reliably captured sleep/resume and user notes. Distinguish point events from operations with duration.
- Selecting a cleanup marker shows start, finish, mode, result, removed count, reported file bytes, measured free space before and after, and a link to details. A coincident increase can include unrelated writes and frees. Keep observed gain distinct from file-size totals.

## 6. Select an interval and investigate

1. Select two readings or drag across an interval. Display the actual start/end observations, net change and coverage. If endpoints are sparse, disclose the unmatched time.
2. Offer compatible snapshot pairs for the same verified volume and scan root. Prefer the closest pair bracketing the interval. Show the selected window and real scan boundaries side by side. Never silently compare different roots or replacement disks.
3. Reuse stored comparisons where possible. Offer an explicit cancellable comparison when needed. Present largest new, grown, modified and deleted files, non-overlapping folder growth, measured shadow storage changes, cleanup events and scan coverage.
4. Separate observed volume change from known file allocation change, unknown allocations and the remaining reconciliation difference. Deduplicate hard links, account for simultaneous growth and recovery, and avoid counting parents plus descendants. Do not assign a residual to an application without evidence.
5. If there are no compatible snapshots, say what can still be established from measurements and events. A scan today cannot recover an earlier inventory. Offer a baseline for future investigation without starting one automatically.

**Acceptance** — Seed a known decline, concurrent recovery, an inaccessible directory and an unrelated cleanup marker. The report must show the evidence window, supported changes and uncertainty. It must not assign the entire decline to the largest folder or the entire recovery to cleanup.

## 7. Statistics, portability and long-term management

- Provide start/end values, net change, observed high and low, largest measured decline and recovery, estimated consumption, time below thresholds, gap count and duration, and coverage. Separate measured facts from estimated durations. Do not count unobserved time as time below a threshold.
- Make forecasting optional. Require sufficient distinct days, regular coverage and a stable trend. Limit the influence of clustered samples and isolated cleanup events. Display the period used, uncertainty and confidence. Suppress dates for sparse, flat, growing-free-space or unstable series. Test predictions on held-out history before shipping.
- Support CSV and JSON export with UTC timestamps, units, source and quality metadata, plus PNG and SVG export of the current chart. Preview the export scope. Exclude sensitive paths and annotations by default.
- Support bookmarks, private annotations and reversible exclusion of erroneous readings. Preserve raw observations and make exclusions visible in statistics and exports.
- Offer storage usage by history category, independent backup and restore, and optional hourly or daily rollups preserving first, last, minimum, maximum, coverage and sample count. Label aggregated data. Keep raw-history pruning off by default, separate from snapshot retention and gated by explicit impact review. Never silently discard details on upgrade.

## 8. Evidence and handoff

Use synthetic fixtures in an isolated Windows environment. Confirm counts and identities before and after migration, compare visible results to raw SQLite values, and test background recording with both cleanup schedules off. Include sparse and dense histories, multiple volumes, missing data and duplicate timestamps. Record performance at 1, 5, 15, 30 and 60-minute cadences over representative long histories.

For each milestone, add regressions to the relevant repository, dashboard, scheduling and UI suites. Run the .NET tests and applicable Windows integration gate. Report the tested commit, actual results, resource measurements, simulated scenarios and remaining hardware or accessibility gaps. Keep private readings, host paths, live databases and user screenshots out of public evidence.
