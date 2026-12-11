# StorageChronicle

A local, read-only Windows disk-space **snapshot comparator** built with .NET 10 and WPF.

Windows x64 preview builds are available on the [releases page](https://github.com/Wanderkind/StorageChronicle/releases). Privileged VSS diagnostics require an elevated command shell. StorageChronicle runs without automatic elevation.

## What it does now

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

## DiskJanitor

From non-elevated Windows PowerShell in this repository, install DiskJanitor for the current user:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\diskjanitor\Install-DiskJanitor.ps1

The default location is %LOCALAPPDATA%\DiskJanitor. For a fresh installation, use -InstallDirectory with an absolute path on a local fixed drive to choose another directory. Upgrades use the existing path to preserve settings, cooldowns, and logs. The installer records the location for the app in the current user's registry. Use -Preview to inspect the task definition or -Uninstall to remove the scheduled task. Keep `DiskJanitorLauncher.cs`, `DiskJanitorSchedule.ps1`, and `DataDriveCleanup.ps1` beside the installer and the main engine script.

Open **Automatic checks** on either drive tab to turn its scheduled checks on or off, or enter an interval from 1 to 1,440 minutes. Select **Save schedule** on that drive. The default interval is 30 minutes. Checks are timed from the previous check: saving a schedule restarts the timer, so the next check comes one full interval after you save, and after a new sign-in the first check comes one interval after signing in. Manual preview and cleanup do not affect this timing. The task uses both saved schedules while StorageChronicle is closed. Its launcher skips PowerShell when both schedules are off and starts it without a console when a schedule is enabled. Manual preview and cleanup remain available when automatic checks are off.

Open the **DiskJanitor** tab to save the urgent, preventive, and target thresholds, preview eligible items, confirm manual cleanup, and review the last completed run and the predicted time of the next automatic check. Use **Cleanup priorities** in the tab to reorder or remove built-in cleanup steps. Use **Available steps** to add a removed step back. Save the order before previewing or running cleanup. An empty saved list disables all cleanup steps. Choose **Restore default** to restore the full list and its original order. The engine reads priorities.json from %LOCALAPPDATA%\DiskJanitor. It reads settings.json and writes its logs beside the installed script. It resolves the current Windows profile and application-data folders at runtime. Cleanup remains limited to approved locations within that profile on the Windows system volume. Redirected directories outside that scope are skipped.

To include a disposable folder, open **Cleanup priorities**, choose **Custom folder** in **Available steps**, and select **Preview step…**. Review the listed files and total, then select **Add step** and **Save order**. On the Windows system drive, custom folders must be inside your profile. DiskJanitor keeps folders and checks only `.tmp`, `.log`, `.dmp`, and `.cache` files created and last modified more than 24 hours ago. It skips protected, synced, redirected, project, and built-in managed locations and applies the existing file safety checks. Each run checks what is eligible at that time. If the selected folder is replaced, remove its step and preview it again to approve the replacement.

### Optional D: cleanup

Open **DiskJanitor → D:** for the same settings, schedule, priorities, preview, manual cleanup, and run history controls. Choose an available step to add a file or folder. Save settings and priority changes before previewing the full cleanup. **Reload saved** discards unsaved edits for the current drive.

The per-user plan is stored in `%LOCALAPPDATA%\DiskJanitor\data-drive-cleanup.json`. It applies to a fixed NTFS D: volume. New D: configurations use the standard 8 GiB urgent, 15 GiB preventive, and 20 GiB target thresholds. Preventive cleanup waits for AC power and at least 10 minutes of idle time. Existing D: thresholds continue to be read from the saved plan. The plan can include groups of exact files and a rule for matching monthly Lichess downloads in an explicitly selected `lichess-database` folder. A new or changed file blocks an exact group, and changed volume, folder, or file identities block cleanup. Folders are retained.

To generate a plan, pass `-DescribeDataDrive <sources.json>` to `Invoke-DiskJanitor.ps1`. The input object has a `groups` array with a full D: `path` and a `kind` of `exact` or `lichess` per entry. This command writes the plan to standard output. Review the generated plan before saving it in the per-user location. Use `-PreviewDataDrive` to list current candidates without waiting for the trigger.

Manual cleanup can run during desktop use and retains each drive's file and activity checks. System-drive caches also retain their free-space limits and cooldowns.

## Start on Windows

Requires the .NET 10 SDK and NuGet package restore:

    dotnet restore
    dotnet build
    dotnet test
    dotnet run --project StorageChronicle.App

Take a snapshot of a test directory, change a few files, take another snapshot, and compare them. Scan C:\ only after this smaller test works.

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

For the final integration gate, see [Pre-main audit and release verification](docs/PRE_MAIN_AUDIT_20261114.md) and run `scripts/verify-release-candidate.ps1` on Windows. It generates Git-ignored TRX evidence under `artifacts/qa/`. Do not treat an unassigned volume-space residual as a file-cleanup recommendation.

See [Phase 1A scope and checks](docs/PHASE1A.md), [Phase 1B streaming validation](docs/PHASE1B.md),  [Phase 1C disk-backed comparison](docs/PHASE1C.md), and [Phase 1D folder growth summaries](docs/PHASE1D.md). See also [Phase 1E scan coverage](docs/PHASE1E.md) [Phase 1F reconciliation](docs/PHASE1F.md), and [Phase 1G VSS observations](docs/PHASE1G.md).
