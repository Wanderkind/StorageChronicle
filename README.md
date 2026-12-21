# StorageChronicle

A local, read-only Windows disk-space **snapshot comparator** built with .NET 10 and WPF.

Windows x64 preview builds are available on the [releases page](https://github.com/Wanderkind/StorageChronicle/releases). Privileged VSS diagnostics require an elevated command shell. StorageChronicle runs without automatic elevation.

## What it does now

StorageChronicle opens on a read-only **Dashboard**. For each DiskJanitor drive it shows free space and capacity (an offline or inaccessible drive shows as unavailable, never as zero), the estimated reclaimable space from the last complete cleanup preview with its age (or **Preview needed**), the last manual or automatic cleanup with its observed free-space change (interrupted or partial runs are marked **Needs attention**), and when the next automatic check is due. **Free-space history** plots real time-stamped readings (from each snapshot's start and end and from **Record free space now**) over time, breaks the line at long gaps, never draws a trend from one reading and lists every reading in a table. **Largest growing folders** uses the latest two snapshots of the same scan root and never lists a folder together with its own subfolders, so the values do not double count; if that pair has not been compared yet it offers **Compare** instead of computing it. Database storage links to the Snapshot manager. Opening the app or the dashboard never scans, previews, cleans, compares or asks for elevation, and every panel loads on its own.

**Record free space now** stores one dated reading for every connected drive, whichever drive is selected; the **Drive** list only chooses which history is shown. The new reading appears at once in the same window: the reading count, the latest reading (with seconds), the chart and the readings table are all rebuilt from the same stored history, with no need to refresh, switch drives or restart. The line beside the button stays visible and says what happened to each drive, for example `C: recorded at 14:32:08 · 18.42 GiB free · 2 of 2 drives saved.`; a drive that is not connected is named as not recorded and is never stored as zero. Each drive is read on its own: the selected drive's reading is shown as soon as it is stored, while the line reports that other drives are still being recorded, so a slow or disconnected drive never delays it. An added drive that cannot be found is listed by its name with the reason, and its old drive letter is never used in its place; if Windows has since given that letter to another drive, the drive that is really there now is the one treated as selected. If the enrolled-drive settings file (`drives.json`) exists but cannot be read or is invalid, the dashboard shows a warning above the drive cards with the reason, shows and records only the system drive and D:, and every recording made meanwhile says that enrolled drives were not covered; the file and its backup are never changed, and the warning clears as soon as the settings load again. If a reading was saved but the history could not be read back, the line says **Saved. History could not reload.** and offers **Retry display**, which only reads and never stores another reading; the saved reading stays listed with its own time and value until it is actually shown, even if a later recording fails. If nothing could be saved, the previous history stays on screen and the line says so. The button is unavailable while a recording runs, so repeated clicks record once. **Refresh**, Retry display, changing the drive, switching tabs and resizing are read-only. History is also reread after a snapshot is saved, after history is removed and whenever the dashboard is opened.

- Scans an existing directory or entire volume root (such as C:\). The **Browse…** button opens the native Windows folder picker; selecting a folder updates the path, but does not start scanning automatically.
- Records file paths, logical size, best-effort NTFS allocated size, file identity, link count, and timestamps.
- Records scan errors, excluded reparse points, volume capacity, and free space both before and after a scan.
- Stores snapshot metadata locally in SQLite in a single transaction. Phase 1B streams scanned records directly to SQLite rather than holding the entire file list in RAM; cancellation and database errors roll back the snapshot.
- Compares two snapshots of the same scan root, grouping hard links by file identity when available. Phase 1C streams identities from SQLite and saves changes in a comparison cache, rather than loading both entire snapshots into managed memory.
- Labels new, removed, grown, shrunk, moved, and changed-link file groups.
- Phase 1D adds a **Folder growth** tab: cumulative known allocation changes across nested directories, including growth/reduction columns and unknown-allocation counts. It pages and sorts folder summaries from SQLite.
- Phase 1E adds **Scan coverage**, allowing inspection of saved scan read failures, missing allocation and identity metadata, exclusion categories, and the complete paginated issue list—without rescanning.
- Phase 1F adds a **Reconciliation** tab: observed free-space loss, constant-capacity used-space change, known file allocation delta, unassigned residual, scan-time free-space drift, and explicit measurement limitations.
- Separates observed free-space loss from the **provisional residual** it cannot explain; missing or changed volume capacity disables used-space reconciliation rather than substituting zero.
- Phase 1G adds an opt-in **Shadow storage** tab with timestamped WMI measurements (may be unavailable on Windows clients) and a separate read-only **Check via vssadmin** fallback showing unparsed localized diagnostic output. Neither retroactively attributes VSS usage to earlier scans nor subtracts it from residuals.
- The Windows client privilege-guidance correction adds **Copy admin commands** for fixed /on and /for checks and reports whether the app has an elevated administrator token. No automatic UAC or elevation is performed.
- Snapshot scans and comparisons never delete or modify scanned files.

## Snapshot history maintenance

Open **Snapshot manager** to see every stored snapshot with its date, scan root, file count, coverage, protection and the number of cached comparison reports that use it.

- **Protect** a snapshot, such as a baseline, so it can never be removed by retention or by mistake. Unprotect it separately before removing it.
- **Remove selected snapshots…** lists the exact snapshots and dependent reports first. Removal affects only StorageChronicle's stored history, never the scanned files. It runs in one transaction that rechecks protection and dependencies under the write lock; a change, cancellation or error rolls everything back. Unrelated snapshots, reports and shadow-storage readings are kept.
- **Cached comparison reports** are derived data. Clear selected reports, or reports older than a number of days, to save space. Comparing the same snapshots again regenerates them.
- **Automatic history retention** is off by default and for existing databases. When you turn it on, it runs only after a successful scan (never from DiskJanitor or a scheduled task) and removes unprotected snapshots older than the age limit while keeping the newest snapshots of every scan root (the suggested setting keeps the newest two plus all protected baselines). **Preview impact** shows exactly what would be removed before you save it. Turning it off takes effect immediately: every save of the retention settings increments a policy revision, and automatic retention re-reads the policy and its revision, recomputes eligibility at the same cutoff (per-root minimums, protection, dependent reports) and removes only the unchanged planned set, all inside one write transaction. If the policy was turned off or changed, or history changed, after it planned, that cycle removes nothing and says why. A removal that had already committed before you turned retention off is reported with its time and is not undone.

**Database storage** shows the database file, its write-ahead log or journal, and the free pages inside the file. Removing rows frees pages for reuse without shrinking the file. **Compact database…** is a separate action: it checks that the database folder is writable and that there is free space for a backup and a full rewrite, writes a backup with SQLite's online backup API, verifies the backup's integrity, foreign keys and snapshot count, and only then runs `VACUUM`. It refuses without enough space (it never deletes anything to make room) and while another StorageChronicle window or a scan holds the database. Scans and comparisons wait while maintenance runs. The report shows sizes before and after and distinguishes a committed removal from a later compaction failure.

Backups are written to a `backups` folder beside the database, for example `D:\StorageChronicleData\backups\snapshots-backup-<UTC time>-<id>.db`. **Compaction never deletes a backup**: it keeps the new verified backup as a full copy, so the database and backups together can use more disk space than before, and the report says so. Every backup the app writes and verifies is recorded in a private catalog inside the database (its location, volume and file identity, verification time and SHA-256 fingerprint). Files are never adopted by name or age, so copies, older backups, look-alikes and other databases' backups in the same folder are never touched.

To remove old backups, enter how many verified backups to keep under **Database storage and backups**, select **Save** (this deletes nothing), then **Review old backups…**. The review lists the exact files, their total size and the newest recovery point that is always kept; **Cancel** is the default. Immediately before deleting, each file is checked again through one handle that does not follow links (catalog, location, identity and fingerprint), and the newest backup must still verify; a moved, replaced, linked or changed file stops the removal. Leave the keep count empty to turn removal off (the default).

To restore, close StorageChronicle, move the damaged database and any `-wal`/`-journal` files beside it to another folder, copy the backup to the database name, and start the app. For example, copy `backups\snapshots-backup-20260101-120000-<id>.db` to `snapshots.db`. Never delete or copy the live database or its sidecar files while the app is running.

## DiskJanitor

From non-elevated Windows PowerShell in this repository, install DiskJanitor for the current user:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\diskjanitor\Install-DiskJanitor.ps1

The default location is %LOCALAPPDATA%\DiskJanitor. For a fresh installation, use -InstallDirectory with an absolute path on a local fixed drive to choose another directory. Upgrades use the existing path to preserve settings, cooldowns, and logs. The installer records the location for the app in the current user's registry. Use -Preview to inspect the task definition or -Uninstall to remove the scheduled task. Keep `DiskJanitorLauncher.cs`, `DiskJanitorSchedule.ps1`, `DataDriveCleanup.ps1` and `CleanupEngine.ps1` beside the installer and the main engine script. The installer never changes schedules, thresholds or priorities that already exist.

Open **Automatic checks** on any drive tab to turn its scheduled checks on or off, or enter an interval from 1 to 1,440 minutes. Select **Save schedule** on that drive; it changes only that drive's schedule and timer. **Automatic checks are off unless you turn them on**: a drive without a saved schedule, including the system drive and D:, is off with a suggested 30-minute interval, and an invalid or unreadable saved value is shown as paused, never replaced silently. A scheduled task on its own grants nothing. To enable a drive deliberately, open its tab, tick **Automatic checks**, set the interval and select **Save schedule**. Checks are timed from the previous check: saving a schedule restarts the timer, so the next check comes one full interval after you save, and after a new sign-in the first check comes one interval after signing in. Manual preview and cleanup do not affect this timing. The task uses every drive's saved schedule while StorageChronicle is closed. Its launcher skips PowerShell when all schedules are off and starts it without a console when any is enabled. Each poll runs every due drive once, in a fixed order, and records only that drive's own values, so a long sleep or a clock change causes one overdue check rather than a burst. Each attempt is recorded before it runs, then its outcome: a completed check (including "nothing to do"), a policy deferral by name, or a failure. Last attempt, last successful check, outcome and next retry are kept separately from the timing anchor that Save schedule writes, and a failure is never shown as a successful check. A clearly transient failure before anything was deleted is retried once after 5 minutes and once more 15 minutes later (or at the regular time if that is sooner), then the normal interval resumes; partial, uncertain, permission and settings failures are never replayed, and no retry exists while a drive is off. Each attempt is logged in one line (without your profile path) in `logs\dispatcher.log` beside the engine. One scheduled task and one per-user lock serve every drive, so old and new engines never run at the same time. Manual preview and cleanup remain available when automatic checks are off.

Open the **DiskJanitor** tab to save the urgent, preventive, and target thresholds, preview eligible files, review and select them, run a manual cleanup, and see the last run and the predicted time of the next automatic check. The drive header shows the volume, its free space, the target and when it was measured. The action bar with **Preview cleanup**, **Delete selected…** and **Cancel** stays visible; settings scroll above the **Review** pane, which you can resize or show on its own.

Use **Cleanup priorities** in the tab to reorder or remove built-in cleanup steps. Use **Available steps** to add a removed step back. Save the order before previewing or running cleanup. An empty saved list disables all cleanup steps. Choose **Restore default** to restore the full list and its original order. The engine reads priorities.json from %LOCALAPPDATA%\DiskJanitor. It reads settings.json and writes its logs beside the installed script. It resolves the current Windows profile and application-data folders at runtime. Cleanup remains limited to approved locations within that profile on the Windows system volume. Redirected directories outside that scope are skipped.

To include a disposable folder, open **Cleanup priorities**, choose **Custom folder** in **Available steps**, and select **Preview step…**. Review the listed files and total, then select **Add step** and **Save order**. On the Windows system drive, custom folders must be inside your profile. DiskJanitor keeps folders and checks only `.tmp`, `.log`, `.dmp`, and `.cache` files created and last modified more than 24 hours ago. It skips protected, synced, redirected, project, and built-in managed locations and applies the existing file safety checks. A custom folder step is a rule that **includes future matches**: scheduled runs check what is eligible at that time. If the selected folder is replaced, remove its step and preview it again to approve the replacement.

#### Manual cleanup is bound to what you reviewed

- **Preview cleanup** is read-only. The engine lists every eligible file with its identity (volume, file ID and creation time), size and modification time, and writes that list to a private per-run folder. Nothing is deleted.
- Every file starts selected. Clear a file's **Include** box to exclude it. Selections are temporary and do not change the saved order. Excluded files stay excluded when you preview again, and files that changed since the last review stay unselected until you decide.
- **Delete selected…** first rechecks eligibility read-only. If any newly eligible file appeared or a selected file changed, nothing is deleted and you are asked to preview again. Otherwise only the selected, reviewed files are deleted, in priority order. Each file is opened exclusively and must still be exactly the reviewed file (same identity, size, time, not a link, still old enough, still inside an approved location, same folder and volume, rule still permitted). **If any selected file is missing, replaced, changed or relinked, or can no longer be checked, the whole run stops there**: nothing later is attempted, the result names the file and why, files already removed stay removed, and you are asked to preview again (the used preview cannot run again). Only a file held open by another program, or a rule waiting for a program to finish, is skipped and the run continues.
- A preview can be used once. Changing thresholds or priorities, reloading, an engine update or a finished attempt requires a new preview.
- Built-in caches are deleted file by file in manual mode. Bulk tool purges (pip, npm, NuGet, opam) run only in scheduled cleanup.

**Stop when** chooses how a manual run ends:

| Mode | Stops when | Example, 20 GiB target |
|---|---|---|
| free space reaches the target (default) | measured free space is at or above the target. Unavailable when the drive already meets it. | 18 GiB free needs about 2 GiB; at 22 GiB nothing runs. |
| a specific amount is freed | measured free space has grown by the amount, or the selection is exhausted | at 22 GiB, freeing 1 GiB aims for 23 GiB |
| all selected files are removed | every selected file was processed | at 22 GiB, two selected files at most |

Free space is measured before every file. The projection shows the expected stopping point and that the last file can overshoot. File sizes are estimates; the run reports the measured free-space change separately. Unselected files are never added to reach a goal; when the selection falls short you can run it as a best effort or return to the review. The confirmation names the drive, mode, selected count, estimated size, current free space and goal, and its default button is **Cancel**. Deleted files do not go to the Recycle Bin.

**Cancel** stops after the current file and records what was deleted. Closing the window during a run offers **Keep window open** or **Cancel and close**; the run stops after the current file before the window closes. If StorageChronicle disappears, the engine stops at its next safe point. A run that ends without a final record (for example after a power loss) is shown as **Interrupted** with its last confirmed progress. Deletion is never resumed automatically. Each run ends in an explicit state: no action, deferred, target reached, selection completed, goal not reached, cancelled, interrupted, partially completed, review required, failed or busy. A run that stopped on a changed file is **review required** (nothing deleted) or **partially completed** with the stop named. If the final free-space reading fails, the result shows "Files removed. Final free space unavailable.": the removed count stays, but the final free space and the measured change are unknown rather than estimated, and a goal is neither confirmed nor refuted. Run records are kept per drive in `%LOCALAPPDATA%\DiskJanitor\runs`.

#### Manual and scheduled authorization are separate

Scheduled checks keep their existing policy: below the preventive trigger they clean up only on AC power after 10 minutes of idle time, below the urgent trigger at once, and they stop at the target, with the existing cooldowns, activity checks and per-run time limits. They evaluate the saved, approved rules at run time. A manual preview, exclusion or selection never changes what scheduled runs may delete.

#### Engine compatibility

The app shows its own version and the engine's version and compatibility in the DiskJanitor tab. This app requires engine 2.x with the `cleanup-plan-v1` capability. With an older engine, snapshot features stay available but cleanup is disabled until you install the matching engine. Engine 2.x refuses the unrestricted manual run used by older apps (preview.7 and earlier) and asks you to update the app. Run the installer from this repository (or from the `DiskJanitor` folder of a package) to upgrade; it keeps the existing folder, settings, schedules, logs and cooldowns, and adds `CleanupEngine.ps1`.

### D: and other drives

Open **DiskJanitor → D:** for the same settings, schedule, priorities, review and history controls. Choose an available step to add a file, a folder or a filename pattern. Save settings and priority changes before previewing the full cleanup. **Reload saved** discards unsaved edits for the current drive only; each drive keeps its own drafts, approvals, schedule, timer and history.

The D: plan is stored in `%LOCALAPPDATA%\DiskJanitor\data-drive-cleanup.json`. It applies to a local NTFS D: volume. New D: configurations use the standard 8 GiB urgent, 15 GiB preventive, and 20 GiB target thresholds. Existing D: thresholds continue to be read from the saved plan, and an older urgent-only plan stays urgent-only. A new or changed file blocks an exact group, and changed volume, folder, or file identities block cleanup. Folders are retained.

**Add drive…** (next to the version number on the DiskJanitor page) adds another local drive, such as E: or an external disk. Only fixed or removable NTFS or ReFS volumes can be added; network, optical, RAM and other file systems are listed with the reason they cannot. DiskJanitor recognizes an added drive by its volume identity, not its letter: a different disk that later uses the same letter is not treated as that drive, and a drive that moves to another letter is found again. When it moves, approved single files are remapped and still identity-checked, while folder and pattern rules pause until you preview them again. An added drive starts with no approved files, standard thresholds and automatic checks off. When it is unplugged its tab shows it as not connected; cleanup and automatic checks pause and its settings and history are kept. Each added drive's rules are stored in `%LOCALAPPDATA%\DiskJanitor\drives\<key>.json` and the list of drives in `drives.json`.

Steps on D: and added drives:

| Step | What it may remove |
|---|---|
| Custom file | only that exact reviewed file, unchanged |
| Custom folder (reviewed files only) | only the files reviewed when it was added; any new or changed file blocks the group |
| Filename pattern (includes future files) | files in one approved folder whose names match `*`/`?` wildcards, optionally in subfolders to an explicit depth, once they are older than a whole number of days. The folder itself is kept. You must confirm that the rule also covers files created later. |

Every step needs **Preview step… → Add step → Save order** before it can run. The older monthly-download rule is no longer offered; existing ones keep working as a restricted legacy rule because no wildcard pattern accepts exactly the same file names.

On the first visit to the DiskJanitor page after upgrading, the app creates `drives.json` once. It does not change any existing setting: the system drive and D: keep reading their existing settings, priorities, plan files and schedule values, which are backed up first to `%LOCALAPPDATA%\DiskJanitor\migration-backup-<time>\`. The app compares the effective settings before and after and keeps the previous state if anything differs. To roll back, delete `drives.json` (added drives are then ignored and their schedules stop). An unreadable `drives.json` is never overwritten; restore `drives.json.bak` or add the drives again.

## Privacy, upgrade and rollback

Everything stays on this PC. The snapshot database contains file names and paths. DiskJanitor's per-user folder (`%LOCALAPPDATA%\DiskJanitor`) holds settings, plans for D: and added drives, run records (which can name skipped files) and short preview summaries without paths. A cleanup preview's file list is passed to the engine through a new folder under `%LOCALAPPDATA%\StorageChronicle\cleanup-transfer` that only your account can read; it is deleted after each use and leftovers are removed after a day. File paths are never passed on the command line. Logs, run records and backups are never part of a package or the repository.

**Upgrading from preview.7 or earlier:** run the new app, then run the installer from the matching package (`DiskJanitor\Install-DiskJanitor.ps1`) or this repository. Settings, priorities, plans, schedules (including turned-off ones and their intervals), cooldowns and logs are kept; the installer only adds `CleanupEngine.ps1` and recompiles the launcher. Opening the DiskJanitor page once creates `drives.json` without changing any setting. Upgrading the app without the engine keeps snapshot features working and disables cleanup until the engine matches.

**Compatibility:** app 0.2 needs engine 2.x (`cleanup-plan-v1`). Engine 2.x refuses the unrestricted manual run of older apps and asks you to update. Older engines read D: plans of version 1 to 3 only, so a plan that uses a filename pattern (version 4) makes them stop instead of guessing.

**Upgrade the app and DiskJanitor together.** Close older app instances, update StorageChronicle and run the DiskJanitor installer from the same release before editing schedules. App 0.2.1 can reset a legacy schedule's timer without updating the newer retry record. A later legacy save cancels retries from the previous check. Use the matching app to manage upgraded schedules.

**Upgrading to 0.2.1:**
- **Schedules:** a System or D: schedule that was never saved used to mean "on, every 30 minutes"; it now means off. The installer records missing System and D: schedules as off (`0:30`). Saved schedules, on or off, and their intervals are kept. If you relied on the old default, turn the drive on again on its tab and select **Save schedule**.
- **Backups:** older backup files are not recorded in the catalog, so they are never removed by the app; delete them yourself when you no longer need them. New backups are recorded from now on.
- **Run history:** older run records read as before; new records add the review-required details and a final-measurement warning when applicable.
- **Rollback:** reinstall 0.2.0 and its engine. The extra registry values (`<Drive>LastAttempt`, `LastAttemptId`, `LastSuccessfulCheck`, `LastOutcome`, `NextRetry`, `RetryCount`) and the database's `backup_catalog` table and retention revision are ignored by 0.2.0. Explicit `0:30` schedules written by the installer stay off after a rollback.

**Rolling back:** install the previous app, then run the previous package's installer. Delete `drives.json` so added drives stop; D: plans that now contain filename patterns must be re-saved without them (or restored from `migration-backup-*`) for the old engine to read them.

## Start on Windows

Requires the .NET 10 SDK and NuGet package restore:

    dotnet restore
    dotnet build
    dotnet test
    dotnet run --project StorageChronicle.App

Take a snapshot of a test directory, change a few files, take another snapshot, and compare them. Scan C:\ only after this smaller test works.

Windows test harnesses (each uses invented data in a new folder under Temp and refuses to touch the installed engine, your DiskJanitor settings, HKCU schedules or scheduled tasks):

    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\tests\Test-JanitorLifecycle.ps1   # engine: plans, deletion races, stop modes, cancellation, records
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\tests\Test-JanitorEndToEnd.ps1    # full engine against a fixture profile (run outside dotnet test)
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\tests\Test-JanitorScheduling.ps1  # launcher and dispatcher with a fake registry and clock
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\tests\Test-JanitorLayout.ps1      # UI bounds at three window sizes (needs a Release build)

`Test-SnapshotManagerUi.ps1`, `Test-EnrolledDriveUi.ps1` and `Test-DashboardUi.ps1` drive the built app in a sandbox, and `Measure-Performance.ps1` compares startup with a baseline build. `scripts\verify-release-candidate.ps1 -UiTests` runs the unit tests and every harness for the exact commit. The sandbox variable `STORAGECHRONICLE_JANITOR_SANDBOX` isolates DiskJanitor settings for tests; `STORAGECHRONICLE_DB` alone does not.

The database is saved to D:\StorageChronicleData\snapshots.db if D:\ exists; otherwise to %LOCALAPPDATA%\StorageChronicle\snapshots.db. Override with the STORAGECHRONICLE_DB environment variable (absolute path to a .db file). **Keep the database off the monitored volume whenever practical**, or it will contribute to the volume's own usage changes.

The app icon (`StorageChronicle.App/Assets/StorageChronicle.ico`, 16–256 px) is built into the executable and the main window. To change it, edit and run `python scripts/make-icon.py` (requires Pillow), then rebuild.

## Limitations

This is a file-inventory comparator, not yet a full Windows disk accounting engine.

- Scans are not atomic. Live files can change between observations.
- NTFS file identity is used where obtainable; fallback path matching cannot prove renames.
- Reparse points (junctions, symlinks, mount points) are deliberately not followed.
- Inaccessible paths are reported, not silently assumed empty. **Zero recorded scan errors is not proof of complete disk coverage**; no coverage percentage is inferred.
- Some filesystems do not provide the Windows metadata this tool expects.
- Shadow copy storage, filesystem metadata, security journals, deleted-but-open files, alternate data streams, and system-managed space are not individually attributed.
- Allocated size from GetCompressedFileSizeW is not a complete measurement of all physical volume consumption.
- A hard link outside a scanned scope can complicate attribution to that directory.
- Windows APIs may require privileges for comprehensive inspection. This app does not elevate or bypass access controls.
- Comparison detail and folder summaries are paged (100 rows at a time). Folder totals include descendants and are non-additive across ancestors; file moves can shift folder allocation without consuming volume space. Hardlinks have one canonical attributed path.
- Comparison detail is paged (100 changes at a time). SQLite may use temporary disk files for large sorts, and stored comparison results can increase the database size. The original in-memory comparison engine remains for compatibility and unit testing; the WPF app uses the disk-backed path.
- The SQLite database contains filenames and paths: treat it as **private local data**, never commit it.
- On platforms other than Windows, the scanner records allocated size as unknown; the desktop app requires Windows.

For what each repair task changed and how it was verified, see [Verification map for v0.2.0](docs/VERIFICATION_v0.2.0.md). For the final integration gate, see [Pre-main audit and release verification](docs/PRE_MAIN_AUDIT_20261114.md) and run `scripts/verify-release-candidate.ps1` on Windows. It generates Git-ignored TRX evidence under `artifacts/qa/`. Do not treat an unassigned volume-space residual as a file-cleanup recommendation.

See [Phase 1A scope and checks](docs/PHASE1A.md), [Phase 1B streaming validation](docs/PHASE1B.md),  [Phase 1C disk-backed comparison](docs/PHASE1C.md), and [Phase 1D folder growth summaries](docs/PHASE1D.md). See also [Phase 1E scan coverage](docs/PHASE1E.md) [Phase 1F reconciliation](docs/PHASE1F.md), and [Phase 1G VSS observations](docs/PHASE1G.md).
