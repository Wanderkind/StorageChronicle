# Storage Investigator implementation guide

> **For the implementing agent** — Read the whole guide first. Use the executing-plans skill if available. Implement the checkboxes in dependency order. Each milestone must work independently of later milestones. Keep a separate evidence report. Version labels suggest sequencing and do not authorize releases.

**Goal** — Give StorageChronicle a local investigator that explains where storage went, identifies plausible waste, learns what the user values and proposes reviewable ways to recover space. A user should be able to ask “What consumed 8 GiB yesterday?” and “What can I safely recover?” and get two separately supported answers.

**Architecture** — History establishes when space changed. Snapshot comparisons identify observed file changes. Storage Investigator evaluates possible causes, redundancy, consequences and uncertainty. DiskJanitor remains the sole cleanup executor. A language model can interpret questions and explain structured evidence. The application works offline without one.

**Tech stack** — Windows x64, .NET 10, C#, WPF, SQLite, existing Windows PowerShell 5.1 cleanup engine and isolated test harnesses. Keep the first release free of model runtimes, cloud credentials and new background services.

**Spec** — This document preserves the complete proposed design against [baseline 055d5f9](https://github.com/Wanderkind/StorageChronicle/tree/055d5f981aef41f3b95cc630e6016fc772fe3936). Read the [history roadmap](../../FREE_SPACE_HISTORY_ROADMAP.md), [history repair plan](2026-12-15-free-space-history.md) and [retention and retry safety plan](2026-12-12-storagechronicle-v0.2.2-repairs.md). They describe planned work. Inspect the actual checkout before assuming those features exist.

## Delivery sequence

| Proposed release | Scope | User-visible proof |
|---|---|---|
| v0.5.0 | Read-only evidence, quick and standard investigations, disposable categories and review UI | A finding explains the evidence and the downside of removal. No candidate file changes. |
| v0.5.1 | Optional deep mode, duplicates, archive relationships, old installers and forgotten downloads | Identical content and intentional copies can coexist without deletion advice. |
| v0.5.2 | Software ownership, leftovers, multiple versions and development artifacts | Ambiguous ownership stays visible as uncertainty. |
| v0.6.0 | Historical change investigation and recurring accumulation | Selecting a decline shows a defensible breakdown and what remains unknown. |
| v0.6.1 | Per-user decisions, recovery targets and handoff to DiskJanitor | A user can request 15 GiB and receive an honest shortfall or a bounded proposal. |
| v0.7.0 | Optional local and cloud conversational interfaces | The same verified facts support the offline UI and a natural-language answer. |

## Global constraints

1. Investigation is read-only with respect to inspected files. Only private app state, consented preferences and bounded derived caches may be written. No automatic deletion, moving, quarantine, uninstallation, scheduled rule changes, elevation or execution of inspected files. Never change the user's live installation, schedules or Desktop shortcut during development.
2. Explicitly scope each run by verified volume and user-approved roots. Resolve identity at the start and recheck on remount. A drive letter alone cannot transfer authorization. Never follow reparse points or cross an unapproved mount. Avoid network paths, cloud hydration and reading device streams. Report skipped areas. A disconnected drive is unavailable.
3. Exclude sensitive and protected roots before content inspection. Protect Windows-managed files, active app state, the live database and sidecars, recovery copies, backups, credentials, synced or redirected areas, personal archives and source material from cleanup proposals. Keep existing Janitor exclusions. When evidence is missing, conflict exists or an item is unsafe to inspect, fail closed. Permit aggregate explanations where safe.
4. File age, size, name, extension, unchanged metadata, absence from an application list, model confidence and previous deletions never grant deletion permission. Identical content may represent intended redundancy. Never infer a last-opened time from last-write metadata.
5. Keep explicit protections stronger than every detector, preference, target and AI response. Never relax a category because available space is low. Keep all automatic checks and saved priorities unchanged. Starting the app, refreshing a dashboard or typing a question must not start a deep scan or cleanup.
6. Default to local processing. Do not send paths, file contents, account identifiers, file hashes, inventories or decision history outside the machine. Use synthetic fixtures, fake volumes and isolated database/configuration directories. No live cleanup or host task registration. Do not push, publish or deploy without separate authorization.

## Review focus

| Failure mode | Required behavior | Tasks |
|---|---|---|
| A file is known to be duplicated but is an intentional backup | High redundancy confidence, protected from recovery plans | 1, 3, 6 |
| A file appears under more than one detector or hard-linked path | Never count the same allocation twice | 1, 3, 7 |
| Snapshot coverage is incomplete during a large decline | Separate observed changes, missing evidence and unexplained usage | 5 |
| A selected candidate changes or a drive is swapped during handoff | Invalidate the selection and require a new review | 7 |
| A filename, archive comment or model response contains instructions | Treat it as untrusted data. No commands or consent changes | 3, 8 |

## 0. Establish the baseline and interfaces

- [ ] Read repository instructions and README. Record the starting commit and current engine compatibility. Work on a local branch. Preserve unrelated changes and keep commits scoped to one task. Run the commands below from the repository root. Check actual test discovery and exit codes.

```powershell
git status --short --branch
git rev-parse HEAD
dotnet --info
dotnet restore StorageChronicle.slnx
dotnet build StorageChronicle.slnx -c Release --no-restore
dotnet test StorageChronicle.slnx -c Release --no-build
```

- [ ] Inspect these seams. Adapt proposed filenames and method names to the current tree. Keep Core independent of WPF. Use one coordinator that calls deterministic detectors over a shared inventory. Avoid a full rescan per detector.

| Existing code | Responsibility to reuse |
|---|---|
| `StorageChronicle.Core/SnapshotModels.cs`, `SnapshotScanner.cs`, `SnapshotCoverage.cs` | File observations, unknown allocations, scan warnings and identity limitations |
| `SqliteSnapshotRepository.*.cs`, `FolderChange.cs`, `ReconciliationEvidence.cs` in Core | Paged comparison evidence, growth, shadow storage and residuals |
| `DriveProfile.cs`, `CleanupRule.cs`, `CleanupPlan.cs`, `CleanupPlanValidator.cs`, `CleanupReview.cs`, `CleanupPolicy.cs` in Core | Volume binding, supported scope, identity checks, estimates, selection and stop conditions |
| `StorageChronicle.App/MainWindow.xaml`, `DashboardControl.xaml.cs`, `DiskJanitorTab.Cleanup.cs` | Navigation, historical context and existing confirmation workflow |
| `scripts/diskjanitor/CleanupEngine.ps1`, `Invoke-DiskJanitor.ps1`, `DataDriveCleanup.ps1` | Final engine-owned preview and validation. Keep deletion code out of Investigator. |
| `scripts/tests/New-JanitorSandbox.ps1`, `Test-DashboardUi.ps1`, `Test-JanitorEndToEnd.ps1` | Isolated UI and engine patterns. A database override alone does not isolate Janitor. |

- [ ] Add `StorageChronicle.Core/Investigation/`, `StorageChronicle.App/Investigation/` and `StorageChronicle.Tests/Investigation/` as needed. For each task, add a failing regression first, run it, implement, rerun the focused suite, review the diff and commit locally. Keep fixture-only hooks out of production defaults.

## 1. v0.5.0 — Evidence, safety and accounting

**Proposed files** — Core `InvestigationModels.cs`, `InvestigationCoordinator.cs`, `FindingPolicy.cs`, `RecoveryAccounting.cs`. Tests `FindingPolicyTests.cs` and `RecoveryAccountingTests.cs`.

- [ ] Define typed immutable records with these minimum fields. Use opaque IDs for UI and AI references. Keep exact paths in the private local evidence store. Use integer bytes, nullable unknowns, UTC timestamps and localized display.

| Record | Minimum fields |
|---|---|
| InvestigationRequest | Run ID, volume ID, allowed roots, mode, optional interval and snapshot pair, resource budget |
| Observation | Source ID, observed time, canonical path, file and parent identities when available, length, allocation, hard-link count, last-write time, attributes, coverage |
| Evidence | Evidence ID, source, time window, supported claim, contradictory evidence and limitations |
| Finding | Finding ID, detector and rule version, subject IDs, evidence IDs, category, confidence, risk, disposition, reason, consequence, estimate, freshness |
| InvestigationResult | Request, completed/partial/cancelled/failed status, coverage, skipped counts, warnings, findings and totals by disposition |
| RecoveryProposal | Verified volume, run ID, target, policy and preference versions, exact proposed identities, exclusions, estimated bytes, unknowns and shortfall |

- [ ] Implement `IInvestigationDetector.EvaluateAsync(context, cancellationToken)` returning findings with evidence. Implement `InvestigationCoordinator.RunAsync(request, progress, cancellationToken)`. Stream or page large sets. Use bounded concurrency and cancellation checks between files and within long reads. Report elapsed time, files examined, bytes read, incomplete detectors and reason for stopping. Never turn cancellation into a “clean” result.
- [ ] Keep confidence in redundancy and consequence of deletion independent. Use High / Medium / Low / Unknown confidence and Low / Medium / High / Critical risk. Explain the supporting rule and counterevidence. Never display made-up probability percentages.
- [ ] Apply deterministic disposition precedence. Protection wins. Incomplete or conflicting evidence means Investigate further. Review recommended requires a human decision. Disposable requires a known regenerable provider, low risk and support from the existing cleanup policy. Even disposable findings require a fresh preview before any action.
- [ ] Deduplicate across paths and detectors by verified volume plus physical file identity. Track uncertainty where identity is missing. Keep logical size, known allocation, estimated reclaimable space and observed post-run change separate. Exclude unknown allocations, protected items, unsupported actions, multi-link files and ambiguous shared extents from promised totals. Never count a directory and its children twice. Handle sparse and compressed files. For duplicate groups preserve at least one verified independent copy and all protected copies.
- [ ] Test `ProtectedCopyOverridesHighConfidence`, `TwoRulesOneAllocation`, `UnknownIsNotZero`, `VolumeChangedStopsRun`, incomplete access and cancellation. Assert that every finding references existing evidence. Hash and inventory fixture files before and after investigation to verify no content was changed.

## 2. v0.5.0 — First useful offline investigator

**Proposed files** — Core `InventorySource.cs`, `CacheDetector.cs`, `TemporaryFileDetector.cs`. App `InvestigatorControl.xaml`, code-behind and `InvestigatorViewModel.cs`. Tests `InvestigationModeTests.cs` and `scripts/tests/Test-InvestigatorUi.ps1`.

| Mode | Allowed work | User control |
|---|---|---|
| Quick | Existing snapshots, saved comparisons, known category metadata and prior evidence | Default, no new filesystem enumeration. Show observation age and request better evidence when needed. |
| Standard | Explicit fresh metadata inventory of selected scope, installed-app matching and candidate checks | Show roots and expected work before starting. No content hashing. |
| Deep | Explicitly approved content comparison and bounded archive inspection plus Standard capabilities | Show byte, time and concurrency limits. Allow exclusions and cancellation. |

- [ ] Start with recognized application caches, expired temporary files, abandoned partial downloads and obsolete crash dumps or logs. Require provider-specific location and age rules. Check activity, current sessions, locks and recency. A partial download may still be active, a log may be needed for diagnosis and a cache may cause a costly redownload. Surface these consequences.
- [ ] Add a **Storage Investigator** tab with drive and scope picker, mode selector, Start, Cancel and optional history interval. Display evidence freshness, scan coverage, progress and per-category totals. Separate eligible estimates from manually reviewable, protected and unresolved bytes. Never label their sum as space that can be recovered.
- [ ] Show a virtualized, sortable table with category, object count, estimated recovery, confidence, risk, evidence age and recommended action. Expand a finding to see location, first observed date, last modification, change history, related software, evidence, counterevidence, consequences, recovery options and missing checks. First observed is not creation time.
- [ ] Provide **Investigate**, **Open containing folder**, **Always keep**, **Ignore** and **Preview cleanup** as capabilities become available. Opening a location must never launch a candidate. Disable unsupported actions with a reason. Do not offer cleanup handoff before task 7. Scope changes invalidate stale results. Keep keyboard navigation, contrast, screen-reader labels and narrow layouts usable.
- [ ] Test missing engine, empty history, offline disk, access denied, active download, stale result arriving after drive change, long Unicode paths and a large synthetic inventory. Verify Quick performs no deep reads and every mode remains useful without an AI provider.

## 3. v0.5.1 — Verify duplicates, archives and downloads

**Proposed files** — Core `DuplicateDetector.cs`, `ArchiveDetector.cs`, `DownloadDetector.cs`, `ContentReadBudget.cs`. Tests `DuplicateDetectorTests.cs` and `ArchiveDetectorTests.cs`.

- [ ] Group by logical size, then physical identity. Only in Deep mode, narrow possible matches using bounded sample hashes. Confirm equal candidates with a full streaming digest and byte comparison before presenting verified equality. Recheck identities, lengths and timestamps around reads. A changed or unreadable file is inconclusive. A cached result is invalid after relevant metadata or volume changes.
- [ ] Compare independent copies. Do not treat multiple hard links as recoverable duplicates. Keep backup, archival and personal copies protected. Differences in metadata or alternate streams matter even when the main content matches. Do not choose a survivor based only on age. Show which independent copies would remain and require user review.
- [ ] Compare an archive manifest against a candidate extracted tree. Support ZIP first. Verify paths, sizes and content within explicit read budgets. A partial match only suggests a relationship. Even a full match may be an intentional portable archive. Never extract into user folders, execute contents, follow links or use archive paths as commands. Bound expanded bytes, entry count, nesting, time and compression ratio. Skip encrypted, malformed and unsupported archives with an explanation.
- [ ] Identify superseded installers using trusted package metadata and installed product/version evidence. Treat obsolete, duplicate and offline recovery installers separately. Flag old downloads for review only when multiple signals support the finding. Unknown availability of a replacement or installer source is a downside.
- [ ] Test same-size files with different bytes, equal samples with different middles, a changing file, hard links, intentional backups, a paused download, a mismatched archive tree, suspicious paths, resource exhaustion and cancellation. Verify skipped files never increase the recovery estimate.

## 4. v0.5.2 — Establish application ownership and rebuildability

**Proposed files** — Core `ApplicationInventory.cs`, `OwnershipResolver.cs`, `LeftoverDetector.cs`, `BuildArtifactDetector.cs`. Tests `OwnershipTests.cs`.

- [ ] Abstract a read-only, non-elevated installed-application inventory. Collect only the product identifiers, publishers, versions, install roots and timestamps required by detectors. Never invoke uninstall commands or installers. Correlate multiple signals. Allow portable, per-user, shared-component and side-by-side installations. Missing inventory evidence means ownership is unknown.
- [ ] Identify potential leftovers from previously observed installations, obsolete versions of software or datasets, and retained old packages. A similarly named folder is weak evidence. Preserve settings, saves, user-created data, plugins and shared runtimes. Prefer a vendor's maintenance interface for installed software.
- [ ] Detect build outputs, package caches and old environments using project structure, manifests, lockfiles, build metadata and evidence of a reproducible toolchain. Distinguish generated content from source, local configuration, unpublished binaries, private dependencies and irreplaceable environments. A directory name such as build or bin proves nothing by itself. Never run project scripts to test regeneration.
- [ ] Show the expected rebuild/download cost and uncertainty. Test portable software absent from installation records, shared caches, side-by-side SDKs, retained user documents, a custom source folder named build and a virtual environment with unrecorded dependencies. All ambiguous cases must remain outside automatic action.

## 5. v0.6.0 — Investigate a decline and recurring growth

**Proposed files** — Core `IntervalInvestigator.cs`, `GrowthDetector.cs`, `RecurringGrowthDetector.cs`. App `InvestigationTimelineViewModel.cs` and navigation from History or Dashboard. Tests `IntervalInvestigatorTests.cs`.

- [ ] Implement `InvestigateIntervalAsync(volumeId, fromUtc, toUtc, cancellationToken)`. Verify actual volume identity and metric compatibility. Select compatible snapshots for the same root bracketing the interval. Display requested times, actual measurement points, scan boundaries and any unmatched period. A drive letter alone cannot establish identity across remounts. If the future history store is absent, use an adapter for existing records and label limitations.
- [ ] Reuse saved comparisons. Request explicit consent before computing an expensive comparison or starting a new inventory. Show largest growing folders, new files, modified files, deletions, coverage warnings, measured capacity changes, shadow storage and cleanup events when available. A new scan cannot reconstruct a missing earlier inventory.
- [ ] For a stable capacity and comparable metrics, present free-space loss as earlier minus later. Report measured allocation growth net of deletions. Use the existing reconciliation evaluator for the unexplained difference and show its limitations. Do not sum parent/child folders, overlapping scans, shadow observations and raw file totals together. Never call an accounting residual removable waste. Do not equate a coincident event with a proven cause.
- [ ] Detect sustained growth, spikes, repeated drops and rebuilds. Suggested initial recurrence rule is at least two observed growth/recovery cycles for the same verified provider and volume, with readings before and after each event. Use actual elapsed time. Show sample count, gaps, confidence and counterexamples. Do not infer a daily rate across missing data or an exact event time from distant readings.
- [ ] For a cache observed growing about 1.5 GiB/day across repeated cycles, show likely regeneration and offer cache-size settings, an explanation of expected rebuild cost or a separately reviewed Janitor rule. Do not generate or enable a schedule. Prefer addressing recurring causes over repeating low-value cleanup.
- [ ] Add an invented 8 GiB decline fixture. Allocate 3.8 GiB to cache growth, 2.1 GiB to a download, 1.3 GiB to build output and 0.8 GiB to unexplained usage, using integer bytes and a rounding tolerance for display. Verify only eligible cache bytes reach a low-risk estimate. Repeat with deletion offsets, changed capacity, missing sources, overlapping folders, incomplete scans, a long gap and no compatible pair.

## 6. v0.6.1 — Learn preferences locally without learning permission

**Proposed files** — Core `InvestigatorPreferences.cs`, `DecisionStore.cs`. App `InvestigatorPreferencesControl.xaml` and code-behind. Tests `DecisionStoreTests.cs`.

- [ ] Use a private, per-user, versioned store with transactional updates and idempotent migration. Scope rules by stable volume, file or directory identity and explicit path boundaries. Record decision type, created UTC, expiry, scope, detector version and optional private note. Bind protected folders to their descendants. Do not propagate a user's choices through public builds or a shared snapshot database.
- [ ] Provide a manager to inspect, undo, expire, reset or export decisions with explicit confirmation and a privacy preview. If protections are missing after corruption, pause actionable proposals. For moved files, path replacement or ambiguous remounts, require review before dropping a protection. Make clear whether an exclusion affects Investigator only. An existing Janitor rule must never be silently edited. Warn about conflicts and link to the rule editor.

| User choice | Durable effect |
|---|---|
| Always keep this file / folder | Exclude the item or subtree from recovery plans and enforce that exclusion at handoff |
| Intentional backup | Protect the copy despite duplicate evidence |
| Ignore for 30 days | Suppress that suggestion until expiry, without suppressing unrelated evidence |
| Important application | Reduce repetitive suggestions and surface disruption cost |
| Incorrect recommendation | Record a scoped false positive, expose the reason and adjust ranking for similar evidence |
| Disposable cache | Offer a separate rule preview for a supported provider. Never grant permission from a label. |

- [ ] Start with explainable ranking adjustments. Repeated manual removals may change suggestion priority only. Explicit protection always wins over dismissals, frequency and learned preferences. Test folder name prefix collisions, rename, a replacement volume, expired suppressions, conflicting decisions, corruption, restart, undo and two users with the same logical drive letter.

## 7. v0.6.1 — Plan recovery and hand off safely

**Proposed files** — Core `RecoveryPlanner.cs`, `PreviewMatcher.cs`. App `RecoveryPlanControl.xaml`, its code-behind and an explicit handoff method in `DiskJanitorTab.Cleanup.cs`. Tests `RecoveryPlannerTests.cs` and `scripts/tests/Test-InvestigatorHandoff.ps1`.

- [ ] Accept an amount to reclaim or a desired free-space target for one drive. Clearly label which is requested. Validate positive finite inputs and checked byte conversions. For a free-space target, compute the difference from a fresh measurement. If already satisfied, offer no work. If the measurement is unavailable, do not invent a goal.
- [ ] Rank by disposition, downside, evidence strength, reversibility, expected regrowth and known reclaimable allocation. Show exclusions, redownload/rebuild costs, possible last-file overshoot and a shortfall. Never silently include additional files, other drives, protected or unknown-risk items. Distinguish estimates from measured results.

| Alternative | Allowed contents |
|---|---|
| Conservative | Low-risk supported disposable candidates only |
| Balanced | Conservative plus explicitly reviewable candidates with clear recovery options. Added items start unchecked. |
| Extensive | Broader individual review of supported non-protected candidates. High-risk and unsupported findings stay informational and never count toward the executable total. |

- [ ] Example test: a 15 GiB request with only 8.4 GiB of supported low-risk candidates must report a 6.6 GiB conservative shortfall. Balanced and extensive versions may show higher conditional estimates only from genuinely distinct eligible candidates. If a target cannot be reached, say so. Require explicit confirmation before proceeding with a smaller amount.
- [ ] **Preview cleanup** must request a fresh engine-issued `CleanupPlan` for the correct volume using saved settings and priorities. An Investigator proposal is never a valid `CleanupRequest`. Do not send arbitrary paths for deletion, manufacture plan digests, create hidden rules or bypass unsupported candidates. If there is no compatible engine, retain read-only investigation and explain setup.
- [ ] Intersect proposed items with returned entries using verified compatible identity, path, parent, metadata and rule scope. Snapshot identity strings and cleanup identity strings may differ. Use a verified adapter or require a fresh check. Reject missing or ambiguous matches. Start the handoff with no unrelated Janitor entries selected. Explain added, vanished, changed or newly protected items and require another review for discrepancies. Preserve all user exclusions through sorting and filtering.
- [ ] Recheck protections and proposal freshness prior to confirmation. Show exact selected files, drive, count, estimate, mode and permanent deletion warning. Only the normal Janitor confirmation and engine may execute. Preserve its one-use plan, cancellation, mutex, immediate per-file safety checks and stop-on-change behavior. A handoff must never enable a recurring rule. An explicit rule setup uses the ordinary preview, approval and save flow separately.
- [ ] In isolated fixtures, test stale inventory, changed volume, saved priorities changed, new protection after preview, an unrelated eligible file, duplicate groups, inaccessible files and an incomplete engine plan. Confirm cancellation changes nothing. In an authorized disposable test, verify only the exact approved fixture identities were removed. Compare measured free-space change separately from selected byte totals.

## 8. v0.7.0 — Optional conversational investigation

**Proposed files** — Core `InvestigationQuery.cs`, `EvidenceProjection.cs`, `AnswerValidator.cs`. App `IInvestigationAssistant.cs`, provider adapters and `InvestigationChatControl.xaml`. Tests `InvestigationAssistantTests.cs` with deterministic fake providers.

- [ ] Keep offline search, filters, explanations and target planning fully functional. Support a user-configured local model as an optional provider. Keep cloud use disabled unless the user explicitly selects it and approves the redacted payload. No silent fallback from local to cloud. Store secrets using OS-protected credentials. Do not bundle keys or transmit telemetry by default.
- [ ] Implement a small typed query allowlist over existing evidence, such as `SummarizeInterval`, `ListFindings`, `ExplainFinding`, `CompareGrowth` and `ProposeRecovery`. Accept validated IDs, bounded dates, enum filters, pagination and numeric targets only. Reject unknown tools and out-of-scope IDs. No raw SQL, shell, arbitrary filesystem access, rule editing or deletion interfaces.
- [ ] Send only the minimum aggregated evidence with opaque IDs and generic categories. Keep the name mapping local. Treat filenames, notes, metadata and archive contents as untrusted data. Never read document contents for conversational context by default. Model output cannot launch a scan, open a path, set a preference, grant permission or trigger cleanup.
- [ ] Require each factual claim to reference known evidence IDs. Compute numbers and enforce risk classifications in Core. Resolve links locally. Reject invented references, wrong totals, conflicting advice and instructions disguised as findings. Fall back to deterministic results on timeout, invalid answers, refusal or missing provider. Keep uncertainty explicit.

| Example request | Expected response |
|---|---|
| Why did I lose 10 GiB yesterday? | Exact observed interval, compatible evidence, concurrent frees and unexplained residual |
| What can I recover with minimal risk? | Conservative estimate, evidence and shortfall, plus a review link |
| Which folders grow again after cleanup? | Ranked observed cycles, regeneration cost and measurement gaps |
| Which files have stayed unchanged for a year? | Observation dates and coverage, without claiming the files were unused |
| Do I have multiple copies of large archives? | Verified matches distinguished from metadata-only leads |
| What can I remove without disrupting development? | Protected project material, supported rebuildable candidates and rebuild consequences |

- [ ] Test offline mode with network access blocked. Capture fake-provider payloads and assert no paths, raw content, hashes or secrets leave the app. Test a malicious filename, manipulated provider answer, fabricated ID, request for deletion, ambiguous date and provider timeout. Verify zero worker launches and zero preference writes from model responses.

## 9. Final verification and handoff

- [ ] Build an isolated end-to-end fixture with two volumes, a moved drive, a protected backup, overlapping categories, unknown allocation, duplicate copies, a developer project, an active application, a recurring cache and an unexplained historical decline. Exercise Quick, Standard, Deep, user decisions, a shortfall, cancellation and a handoff. Assert exact counts and that investigation never modifies subject files.
- [ ] Measure time to first result, total time, peak memory, bytes read, cancellation latency and UI responsiveness on small and large synthetic inventories. Verify bounded deep reads and virtualized rows. Test minimum and maximized windows, keyboard-only operation, long localized names, high contrast and alternate DPI where available. Label simulated or unavailable environments explicitly.
- [ ] Add the new UI harnesses to the repository verification workflow with the existing isolated environment checks. Run these separately from the repository root. Use the release gate on a clean local commit. Keep existing verification thresholds intact.

```powershell
git diff --check
git diff --cached --check
dotnet build StorageChronicle.slnx -c Release
dotnet test StorageChronicle.slnx -c Release --no-build --filter FullyQualifiedName~Investigation
dotnet test StorageChronicle.slnx -c Release --no-build --logger trx
.\scripts\verify-release-candidate.ps1 -UiTests
```

- [ ] Confirm actual test discovery and suite results. If prerequisites block a check, continue independent safe checks and document the exact gap. Never count a simulation as physical media verification. Review the complete diff for unrelated changes and private data.
- [ ] Update README and write `docs/VERIFICATION_storage-investigator.md`. Describe supported detectors, expected costs, limitations, privacy controls, decision scope, migration and rollback. Map every task to its implementation, tests, exact commit, measured results, false-positive cases and unresolved risks. Include a clean-profile example with no personal candidates.
- [ ] **Acceptance standard** — Every actionable suggestion has inspectable evidence, consequences, an independent risk decision and a safe path to review. The user can decline, protect or investigate further. An honest unknown or a recovery shortfall is a successful outcome when the evidence warrants it.
