#Requires -Version 5.1
# DiskJanitor capability: ordered-cleanup-v1
# DiskJanitor capability: selected-cleanup-v1
# DiskJanitor capability: custom-folders-v1
# DiskJanitor capability: data-drive-cleanup-v1
# DiskJanitor capability: data-drive-editor-v2
# DiskJanitor capability: drive-controls-v3
# DiskJanitor capability: cleanup-plan-v1
# DiskJanitor capability: enrolled-drives-v1
# DiskJanitor engine version: 2.1.0
[CmdletBinding()]
param([switch]$WhatIf, [switch]$Force, [switch]$Scheduled, [string]$TestRoot, [switch]$Manual,
    [string]$ExpectedThresholds, [string]$ExpectedPriorities, [string]$PreviewFolder,
    [ValidateNotNullOrEmpty()][string]$DescribeDataDrive, [switch]$PreviewDataDrive,
    [ValidateNotNullOrEmpty()][string]$DataDrivePreviewPlan,
    [ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$RunDataDrive,
    [ValidatePattern('\A(System|Data|Both|Volume[0-9a-f]{16})\z')][string]$ScheduledDrive = 'Both',
    [ValidatePattern('\A(System|Data|Volume[0-9a-f]{16})\z')][string]$Drive = 'System',
    [ValidateNotNullOrEmpty()][string]$PlanDirectory,
    [ValidateNotNullOrEmpty()][string]$ExecutePlan,
    [ValidatePattern('\A[0-9a-f]{64}\z')][string]$PlanDigest,
    [ValidatePattern('\ALocal\\StorageChronicle-Stop-[0-9a-f]{32}\z')][string]$StopEvent,
    [ValidateRange(1, 2147483647)][int]$OwnerPid,
    [ValidateNotNullOrEmpty()][string]$FixtureProfile,
    # Filled in by the in-process scheduled dispatcher: outcome, reason and whether anything was deleted.
    [hashtable]$ScheduledResult)

$ErrorActionPreference = 'Stop'
if ($ScheduledResult -and -not $Scheduled) { throw 'ScheduledResult is for a scheduled check only.' }

# Records the terminal outcome of a scheduled check (NoAction, Cleaned, Deferred, Partial or Failed).
function Set-ScheduledOutcome([string]$Outcome, [string]$Reason) {
    if (-not $ScheduledResult) { return }
    $ScheduledResult['outcome'] = $Outcome
    $ScheduledResult['reason'] = $Reason
}
$profileRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
$localRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$roamingRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData)
$windowsRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
if (-not $profileRoot -or -not $localRoot -or -not $roamingRoot -or -not $windowsRoot) {
    throw 'Could not resolve the current Windows user folders or system volume.'
}
if ($Manual -or $DescribeDataDrive -or $PreviewDataDrive -or $RunDataDrive) { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) }
$protocol = [bool]($PlanDirectory -or $ExecutePlan)
$systemRoot = [IO.Path]::GetPathRoot($windowsRoot)
if ($systemRoot -notmatch '^[A-Za-z]:\\$') { throw 'Could not resolve a local Windows system volume.' }
$volumeLabel = $systemRoot.TrimEnd('\')
$tempRoot = Join-Path $localRoot 'Temp'
$claudeTemp = Join-Path $tempRoot 'claude'
$localPrograms = Join-Path $localRoot 'Programs'
$installRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$logRoot = Join-Path $installRoot 'logs'
$threshold = 15GB
$target = 20GB
$urgentThreshold = 8GB
$stepBudget = [TimeSpan]::FromMinutes(5)
$runBudget = [TimeSpan]::FromMinutes(20)
$statePath = Join-Path $installRoot 'state.json'
$settingsPath = Join-Path $installRoot 'settings.json'
$priorityRoot = Join-Path $localRoot 'DiskJanitor'
$priorityPath = Join-Path $priorityRoot 'priorities.json'
if ($FixtureProfile) {
    # Test-only isolation for reviewed-plan runs: every per-user root, setting, log and record moves
    # inside a disposable dj-fixture-* folder directly in this user's Temp. It never widens scope.
    # A scheduled check is allowed here only as a dry run (-Scheduled -WhatIf), so tests can observe its
    # reported outcome without deleting anything.
    $FixtureProfile = [IO.Path]::GetFullPath($FixtureProfile).TrimEnd('\')
    if ((-not $protocol -and -not ($Scheduled -and $WhatIf)) -or ($Scheduled -and -not $WhatIf) -or $Force -or $TestRoot -or
        -not [string]::Equals([IO.Path]::GetDirectoryName($FixtureProfile), $tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($FixtureProfile) -cnotmatch '^dj-fixture-[a-z0-9-]+$' -or -not [IO.Directory]::Exists($FixtureProfile)) {
        throw 'FixtureProfile requires a reviewed-plan run or a scheduled dry run, and an existing direct dj-fixture-* child of this user Temp.'
    }
    $profileRoot = Join-Path $FixtureProfile 'profile'
    $localRoot = Join-Path $profileRoot 'AppData\Local'
    $roamingRoot = Join-Path $profileRoot 'AppData\Roaming'
    $tempRoot = Join-Path $localRoot 'Temp'
    $claudeTemp = Join-Path $tempRoot 'claude'
    $localPrograms = Join-Path $localRoot 'Programs'
    $logRoot = Join-Path $FixtureProfile 'logs'
    $statePath = Join-Path $FixtureProfile 'state.json'
    $priorityRoot = Join-Path $FixtureProfile 'config'
    $settingsPath = Join-Path $priorityRoot 'settings.json'
    $priorityPath = Join-Path $priorityRoot 'priorities.json'
}
$folderApprovalPattern = '\Afolder:(?<identity>[0-9a-f]{64}):(?<path>[A-Za-z0-9+/]+={0,2})\z'
$strictUtf8 = [Text.UTF8Encoding]::new($false, $true)
$hour = [DateTime]::UtcNow.AddHours(-1)
$day = [DateTime]::UtcNow.AddDays(-1)
$installerProcess = '^(setup|vs_installer.*|vs_setup.*|msiexec|devenv|visualstudiosetup.*)$'
$preventiveWorkNames = '^(setup|vs_installer.*|vs_setup.*|visualstudiosetup.*|msiexec|winget|onedrivesetup|zoominstaller.*|msbuild|ninja|nmake|make|cl|rustc|cargo|dune|xcodebuild|javac|mvn|mvnw)$'
$preventiveWorkCommand = 'GradleWrapperMain|org\.gradle\.launcher\.GradleMain|org\.codehaus\.plexus\.classworlds\.launcher\.Launcher|(?:^|[\\/"\s])dotnet(?:\.exe)?["'']?\s+(?:build|publish|restore|test|msbuild|tool\s+(?:install|update))\b|(?:npm-cli\.js|yarn\.js|pnpm\.cjs)["'']?\s+(?:ci|install|add|run\s+build)\b'
$packagePattern = '\.(vsix|msi|cab)$|\.Manifest-|SharedFramework'
$primaryPackagePattern = '\.(vsix|msi|cab)$'
$extraPackagePattern = '\.(nupkg|zip|exe)$'
$installerDenylist = '^(claude|_MEI.*|WinGet|NuGetScratch|node-compile-cache|ccd-ssh-.*|scoped_dir.*|system-commandline-sentinel-files)$'
$protectedNames = '^(Documents|Desktop|Downloads|Pictures|Videos|Music|\.git|\.hg|\.svn|System Volume Information|pagefile\.sys|hiberfil\.sys|swapfile\.sys)$'
$projectNames = '^(\.git|\.hg|\.svn|_opam|\.env|\.gitignore|\.gitmodules|\.idea|\.vscode|Makefile|CMakeLists\.txt|pyproject\.toml|Cargo\.toml|go\.mod|package\.json|build\.gradle(\.kts)?|settings\.gradle(\.kts)?|.+\.(sln|[cvf]sproj|vcxproj|opam))$'
$personalTypes = '\.(vhdx?|vmdk|vdi|iso|qcow2|mp4|mov|avi|mkv|webm|docx?|xlsx?|pptx?|pdf|jpe?g|png|heic|psd|wav|mp3|flac)$'
# Add only independently verified cache folder names or known updater layouts.
$cacheNames = @('dvisvgm', 'matplotlib')
$updaters = @(
    @{ Root = "$roamingRoot\Zoom"; Versioned = $true; Process = '^zoom.*$' },
    @{ Root = "$localRoot\Microsoft\OneDrive\Update"; Versioned = $false; Process = '^onedrive(setup|update|standaloneupdater).*$' }
)
$previewCount = 0
$previewBytes = 0L
$previewFolders = @{}
$previewSteps = [ordered]@{}
$previewItems = [Collections.Generic.List[object]]::new()
$skipTallies = @{}
$removedCount = 0
$stepName = 'Startup'
$showAll = $PSBoundParameters.ContainsKey('Verbose') -and [bool]$PSBoundParameters['Verbose']
$runClock = [Diagnostics.Stopwatch]::StartNew()
$cleanupSteps = @(
    @{ Id = 'installer-temp'; Name = 'Installer Temp'; Run = { Clear-InstallerTemp } },
    @{ Id = 'old-temp'; Name = 'Old Temp'; Run = { Clear-OldTemp } },
    @{ Id = 'pip'; Name = 'pip'; Cache = $true; Run = { Clear-Pip } },
    @{ Id = 'gradle'; Name = 'Gradle'; Cache = $true; Run = { Clear-Gradle } },
    @{ Id = 'opam'; Name = 'opam'; Cache = $true; Run = { Clear-Opam } },
    @{ Id = 'nuget'; Name = 'NuGet'; Cache = $true; Run = { Clear-NuGet } },
    @{ Id = 'app-update-installers'; Name = 'App update installers'; Run = { Clear-AppInstaller } },
    @{ Id = 'other-developer-caches'; Name = 'Other developer caches'; Cache = $true; LowOnly = $true; Run = { Clear-OtherCache } }
)
$defaultPriorityIds = @($cleanupSteps | ForEach-Object { $_.Id })

function Test-UnderPath([string]$Path, [string]$Root) {
    $rootPath = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    $path = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    return $path -eq $rootPath -or $path.StartsWith($rootPath + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Get-PathProblem([string]$Path) {
    $path = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetPathRoot($path) -ne $systemRoot -or
        -not (Test-UnderPath $path $profileRoot) -or
        (Test-UnderPath $path $claudeTemp) -or
        (Test-UnderPath $path $localPrograms) -or
        (Test-UnderPath $path $installRoot) -or
        (Test-UnderPath $path $priorityRoot)) { return 'protected path' }
    $relative = $path.Substring($profileRoot.TrimEnd('\').Length).TrimStart('\')
    if (@($relative.Split('\') -match $protectedNames).Count -gt 0) { return 'protected path' }
    if ($path.Substring(3).Contains(':')) { return 'alternate data stream' }
    for ($ancestor = $path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        try {
            if ([IO.File]::GetAttributes($ancestor) -band [IO.FileAttributes]::ReparsePoint) {
                return "reparse point at $ancestor"
            }
        } catch [IO.FileNotFoundException] {
            continue
        } catch [IO.DirectoryNotFoundException] {
            continue
        } catch { return "cannot verify $ancestor ($($_.Exception.Message))" }
    }
}

function Size([long]$Bytes) { '{0} bytes ({1:N2} MiB)' -f $Bytes, ($Bytes / 1MB) }
function GiB([long]$Bytes) { '{0:G} GiB' -f ($Bytes / 1GB) }
function Free { [IO.DriveInfo]::new($systemRoot).AvailableFreeSpace }
function Log([string]$Level, [string]$Message) {
    $line = '[{0}] {1} {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'), $Level, $Message
    Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    Write-Information $line -InformationAction Continue
}
function Write-DataDriveOutcome([string]$Outcome, [Nullable[long]]$Before, [Nullable[long]]$After, [string]$Details) {
    $label = if ($dataDriveLabel) { $dataDriveLabel } else { 'D:' }
    if ($WhatIf) {
        Log 'DATA' "$label $Outcome | $Details"
        return
    }
    $source = if ($Manual) { 'Manual' } else { 'Scheduled' }
    Log 'DATA' "$label completed run | $source | $Outcome | $Before | $After | $Details"
    if ($source -eq 'Scheduled') {
        $deleted = $ScheduledResult -and $ScheduledResult['deleted'] -eq $true
        switch -CaseSensitive ($Outcome) {
            'OK' { Set-ScheduledOutcome 'NoAction' "$label is at or above its trigger." }
            'No items removed' { Set-ScheduledOutcome 'NoAction' $(if ($Details) { $Details } else { 'Nothing was eligible.' }) }
            'Deferred' { Set-ScheduledOutcome 'Deferred' $Details }
            'Cleanup complete' { Set-ScheduledOutcome 'Cleaned' ("$label cleanup completed." + $(if ($null -eq $After) { ' Final free space unavailable.' } else { '' })) }
            'Partial' { Set-ScheduledOutcome 'Partial' $Details }
            default { Set-ScheduledOutcome $(if ($deleted) { 'Partial' } else { 'Failed' }) $Details }
        }
    }
    if ($source -eq 'Scheduled' -and (Get-Command Write-CleanupRunRecord -ErrorAction SilentlyContinue)) {
        # Scheduled history is kept per drive, separate from manual runs.
        try {
            $status = switch -CaseSensitive ($Outcome) {
                'OK' { 'NoAction' } 'No items removed' { 'NoAction' } 'Deferred' { 'Deferred' } 'Partial' { 'Partial' }
                'Completed with errors' { 'Partial' }
                'Cleanup complete' {
                    if ($null -eq $After) { 'SelectionCompleted' } # unknown final free space: neither reached nor missed
                    elseif ($dataThresholds -and $After -ge $dataThresholds.Target) { 'TargetReached' } else { 'GoalUnmet' }
                }
                default { 'Failed' }
            }
            $record = New-CleanupResult $dataDriveKey 'Scheduled' $status $Details
            $record['freeBeforeBytes'] = $Before
            $record['freeAfterBytes'] = $After
            if ($null -eq $After -and $Outcome -ceq 'Cleanup complete') {
                $record['measurementWarning'] = 'Final free space unavailable. The measured change is unknown.'
            }
            $record['finishedUtc'] = Get-CleanupUtcText ([datetime]::UtcNow)
            Write-CleanupRunRecord (Join-Path (Get-CleanupRunDirectory (Confirm-PriorityRoot) $dataDriveKey) "$cleanupRunId.json") $record
        } catch { Log 'WARN' "Could not record the scheduled $label result. $($_.Exception.Message)" }
    }
}

# Resolves an enrolled drive from drives.json by its stable volume identity. The drive letter is only
# looked up; a different volume on the same letter never matches.
function Resolve-ExtraDrive([string]$Key) {
    $path = Join-Path $priorityRoot 'drives.json'
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if (-not $item -or $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -gt 1MB) {
        throw "Drive $Key is not enrolled."
    }
    $set = (New-CleanupSerializer).DeserializeObject([IO.File]::ReadAllText($item.FullName))
    if ($set['version'] -ne 1) { throw 'Unsupported DiskJanitor drive profiles.' }
    $profile = @($set['profiles']) | Where-Object { $_['key'] -ceq $Key -and $_['role'] -ceq 'Extra' } | Select-Object -First 1
    if (-not $profile -or -not ($profile['volumeId'] -is [string]) -or
        ('Volume' + (Get-CleanupSha256 ([Text.UTF8Encoding]::new($false).GetBytes($profile['volumeId']))).Substring(0, 16)) -cne $Key) {
        throw "Drive $Key is not enrolled or its identity does not match."
    }
    $mount = [DiskJanitorPlan.Native]::MountFor([string]$profile['volumeId'])
    $plans = Join-Path $priorityRoot 'drives'
    return @{ Key = $Key; VolumeId = [string]$profile['volumeId']; Mount = $mount; Name = [string]$profile['displayName']
        PlanPath = Join-Path $plans "$Key.json" }
}

# Selects the drive module's target before DataDriveCleanup.ps1 is dot-sourced.
function Use-DataDriveTarget([string]$Key) {
    $script:dataDriveKey = $Key
    if ($Key -ceq 'Data') { return $true }
    $extra = Resolve-ExtraDrive $Key
    if (-not $extra.Mount) { return $false }
    $script:dataDriveRoot = $extra.Mount
    $script:dataDriveLabel = $extra.Mount.TrimEnd('\')
    $script:dataDrivePlanPath = $extra.PlanPath
    return $true
}
function Skip([string]$Path, [string]$Reason) {
    if ($protocol -and $planSkips.Count -lt $cleanupMaxSkips) { $planSkips.Add([ordered]@{ path = $Path; reason = $Reason }) }
    if ($Reason -match 'budget exhausted|time limit' -and -not $script:planIncomplete) {
        $script:planIncomplete = "Inventory stopped early: $Reason."
    }
    if ($WhatIf) {
        $key = "$stepName | $Reason"
        $script:skipTallies[$key]++
        if (-not $showAll -and $skipTallies[$key] -gt 1) { return }
    }
    Log 'SKIP' "$Path | $Reason"
}

function Test-InventoryBudget([string]$Path) {
    if ($protocol -and (Test-CleanupStopRequested)) {
        if (-not $script:planIncomplete) { $script:planIncomplete = Test-CleanupStopRequested }
        return $false
    }
    if ($runClock.Elapsed -lt $runBudget -and $stepClock.Elapsed -lt $stepBudget) { return $true }
    if (-not $script:reportedBudget) {
        Skip $Path "inventory budget exhausted after $script:inspectedCount items"
        $script:reportedBudget = $true
    }
    return $false
}

function Write-Removed([string]$Path, [long]$Bytes) {
    $script:removedCount++
    if ($ScheduledResult) { $ScheduledResult['deleted'] = $true }
    Log 'REMOVED' "$Path | $(Size $Bytes)"
}

function Busy([string]$Names, [string]$Command = '', [string]$Inspect = '') {
    foreach ($process in @(Get-Process)) {
        if ($process.ProcessName -match $Names) { return "running $($process.ProcessName) [$($process.Id)]" }
        if (-not $Command -or $process.ProcessName -notmatch $Inspect) { continue }
        $info = Get-CimInstance Win32_Process -Filter "ProcessId = $($process.Id)" -OperationTimeoutSec 3
        if ($info -and -not $info.CommandLine) { return "cannot inspect $($process.ProcessName) [$($process.Id)]" }
        if ($info -and $info.CommandLine -match $Command) { return "running tool in $($process.ProcessName) [$($process.Id)]" }
    }
}

function Get-ChildEntry([string]$Path) {
    $problem = Get-PathProblem $Path
    if ($problem) { throw "$Path | $problem" }
    if ([IO.Directory]::Exists($Path)) { Get-ChildItem -LiteralPath $Path -Force }
}

function Get-Inventory([string]$Path, [datetime]$Cutoff, [switch]$KnownCache, [switch]$Installer) {
    $entries = [Collections.Generic.List[IO.FileSystemInfo]]::new()
    $stack = New-Object 'System.Collections.Generic.Stack[System.IO.FileSystemInfo]'
    $problem = Get-PathProblem $Path
    if ($problem) { throw "$Path | $problem" }
    $stack.Push((Get-Item -LiteralPath $Path -Force))
    $complete = $true
    $nativeSafe = $true
    $protected = $false
    $totalBytes = 0L
    $packageBytes = 0L
    $extraBytes = 0L
    $hasPrimaryPackage = $false
    while ($stack.Count) {
        if (-not (Test-InventoryBudget $Path)) { $complete = $false; break }
        $script:inspectedCount++
        $item = $stack.Pop()
        $next = $item.FullName
        $attributes = $item.Attributes
        if ($item.Name -match $protectedNames -or
            ($attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::System -bor [IO.FileAttributes]::Offline))) {
            Skip $next 'protected, redirected, system or offline item'
            $nativeSafe = $false
            $protected = $true
            continue
        }
        if (-not $KnownCache -and ($item.Name -match $projectNames -or $item.Name -match $personalTypes)) {
            Skip $next 'project marker or possible personal file'
            $nativeSafe = $false
            $protected = $true
            continue
        }
        if ($Installer -and $item.Name -match $installerDenylist) {
            Skip $next 'protected Temp folder name'
            $nativeSafe = $false
            $protected = $true
            continue
        }
        if ($item -is [IO.FileInfo]) {
            $totalBytes += $item.Length
            if ($item.Name -match $primaryPackagePattern) { $hasPrimaryPackage = $true }
            if ($item.Name -match $packagePattern) { $packageBytes += $item.Length }
            elseif ($item.Name -match $extraPackagePattern) { $extraBytes += $item.Length }
        }
        if ($item.Name -eq 'lock' -or $item.Name -like '*.lock') {
            Skip $next 'lock file or lock directory'
            $nativeSafe = $false
            continue
        }
        if ($item.LastWriteTimeUtc -ge $Cutoff -or $item.CreationTimeUtc -ge $Cutoff) {
            Skip $next 'newer than the applicable age limit'
            $nativeSafe = $false
        } else {
            $entries.Add($item)
        }
        if ($item -is [IO.DirectoryInfo]) {
            $problem = Get-PathProblem $next
            if ($problem) { Skip $next $problem; $nativeSafe = $false; $protected = $true; continue }
            try {
                foreach ($child in $item.EnumerateFileSystemInfos()) {
                    if (-not (Test-InventoryBudget $Path)) { $complete = $false; break }
                    $stack.Push($child)
                }
            } catch {
                Skip $next "cannot enumerate folder ($($_.Exception.Message))"
                $nativeSafe = $false
                $protected = $true
            }
            if (-not $complete) { break }
        }
    }
    if ($hasPrimaryPackage) { $packageBytes += $extraBytes }
    return [pscustomobject]@{
        Entries = $entries; Complete = $complete; NativeSafe = $nativeSafe
        Protected = $protected; TotalBytes = $totalBytes; PackageBytes = $packageBytes
    }
}

function Test-EntryHandle([IO.FileSystemInfo]$Item, [datetime]$Cutoff, [switch]$Delete,
    [switch]$Inventoried, [switch]$UpdatedDirectory) {
    if (-not $Inventoried) {
        $problem = Get-PathProblem $Item.FullName
        if ($problem) { return $problem }
    }
    $length = if ($Item -is [IO.FileInfo]) { $Item.Length } else { -1L }
    [DiskJanitor.Native]::Check($Item.FullName, $Cutoff.ToFileTimeUtc(), $Item.LastWriteTimeUtc.ToFileTimeUtc(),
        $length, $Delete.IsPresent, $UpdatedDirectory.IsPresent)
}

function Add-PlanEntry([IO.FileSystemInfo]$Item, [datetime]$Cutoff, [string]$Reason) {
    if (-not $protocol -or $Item -isnot [IO.FileInfo]) { return }
    if ($planEntries.Count -ge $cleanupMaxEntries) {
        if (-not $script:planIncomplete) { $script:planIncomplete = "The preview reached the $cleanupMaxEntries-file review limit." }
        return
    }
    try {
        $facts = [DiskJanitorPlan.Native]::Inspect($Item.FullName)
        $parent = [DiskJanitorPlan.Native]::DirectoryIdentity($Item.DirectoryName)
    } catch { Skip $Item.FullName "cannot record file identity ($($_.Exception.Message))"; return }
    if ($facts.Directory -or $facts.Written -ge $Cutoff.ToFileTimeUtc() -or $facts.Created -ge $Cutoff.ToFileTimeUtc()) {
        Skip $Item.FullName 'changed while previewing'
        return
    }
    $key = Get-CleanupKey $Item.FullName
    if ($planKeys.ContainsKey($key)) { return } # The earliest approved priority owns a file.
    $entry = New-CleanupPlanEntry ('e' + $planEntries.Count) $currentRuleId $stepName $currentRank $Item.FullName $facts $parent $Reason
    $planCutoffs[$key] = $Cutoff.ToFileTimeUtc()
    $planKeys[$key] = $true
    $planEntries.Add($entry)
}

function Preview([IO.FileSystemInfo]$Item, [string]$Root, [datetime]$Cutoff = [datetime]::UtcNow) {
    Add-PlanEntry $Item $Cutoff "eligible in $Root"
    $length = if ($Item -is [IO.FileInfo]) { $Item.Length } else { 0L }
    $script:previewCount++
    $script:previewBytes += $length
    $key = "$stepName | $Root"
    if (-not $previewFolders.ContainsKey($key)) { $previewFolders[$key] = @{ Count = 0; Bytes = 0L } }
    $previewFolders[$key].Count++
    $previewFolders[$key].Bytes += $length
    $previewSteps[$stepName].Count++
    $previewSteps[$stepName].Bytes += $length
    if ($showAll -or $PreviewFolder) { Log 'WHATIF' "$($Item.FullName) | $(Size $length)" }
    else { $previewItems.Add([pscustomobject]@{ Path = $Item.FullName; Bytes = $length }) }
}

# Raw readings come from Windows; the decision is the tested Get-PowerDeferralReason in DiskJanitorSchedule.ps1.
function Get-PreventivePowerDeferral {
    $powerKnown = $false; $acLine = 0; $idleKnown = $false; [uint32]$idle = 0
    [DiskJanitor.Native]::PowerReadings([ref]$powerKnown, [ref]$acLine, [ref]$idleKnown, [ref]$idle)
    Get-PowerDeferralReason $powerKnown $acLine $idleKnown $idle
}

function Get-CleanupDeferral([switch]$CheckWork) {
    if ($urgent -or ($Force -and ($WhatIf -or $TestRoot))) { return }
    if (-not $Manual) {
        $reason = Get-PreventivePowerDeferral
        if ($reason) { return $reason }
    }
    if ($CheckWork) {
        try {
            Busy $preventiveWorkNames $preventiveWorkCommand '^(dotnet|javaw?|node)$'
        } catch {
            return "could not inspect installer or build processes ($($_.Exception.Message))"
        }
    }
}

function Remove-Entry {
    [CmdletBinding(SupportsShouldProcess)]
    param([IO.FileSystemInfo]$Item, [datetime]$Cutoff, [string]$PreviewRoot, [switch]$UpdatedDirectory)

    if ($runClock.Elapsed -ge $runBudget) { Skip $Item.FullName 'whole-run budget exhausted'; return }
    $deferral = Get-CleanupDeferral
    if ($deferral) { Skip $Item.FullName $deferral; return }
    if (-not $WhatIf -and -not $PSCmdlet.ShouldProcess($Item.FullName, 'Remove verified cache or temporary item')) { return }
    $problem = Test-EntryHandle $Item $Cutoff -Delete:(-not $WhatIf) -UpdatedDirectory:$UpdatedDirectory
    if ($problem) { Skip $Item.FullName $problem; return }
    if ($WhatIf) { Preview $Item $PreviewRoot $Cutoff; return }
    $length = if ($Item -is [IO.FileInfo]) { $Item.Length } else { 0L }
    Write-Removed $Item.FullName $length
}

function Clear-Inventory($Inventory, [datetime]$Cutoff, [string]$Root, [scriptblock]$FileFilter = { $true }) {
    $touched = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in $Inventory.Entries) {
        if ($runClock.Elapsed -ge $runBudget) { Skip $Root 'whole-run budget exhausted'; return }
        if ($item -isnot [IO.FileInfo] -or -not (& $FileFilter $item)) { continue }
        $prior = $removedCount
        Remove-Entry $item $Cutoff $Root
        if ($removedCount -gt $prior) { $null = $touched.Add($item.DirectoryName) }
        if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { return }
    }
    for ($i = $Inventory.Entries.Count - 1; $i -ge 0; $i--) {
        if ($runClock.Elapsed -ge $runBudget) { Skip $Root 'whole-run budget exhausted'; return }
        $item = $Inventory.Entries[$i]
        if ($item -isnot [IO.DirectoryInfo]) { continue }
        $updated = $touched.Contains($item.FullName)
        if ($updated) {
            $created = $item.CreationTimeUtc
            $item.Refresh()
            if (-not $item.Exists -or $item.CreationTimeUtc -ne $created) {
                Skip $item.FullName 'directory changed during cleanup'
                continue
            }
        }
        if (@(Get-ChildEntry $item.FullName).Count) { continue }
        $prior = $removedCount
        Remove-Entry $item $Cutoff $Root -UpdatedDirectory:$updated
        if ($removedCount -gt $prior -and $item.Parent) { $null = $touched.Add($item.Parent.FullName) }
    }
}

function Clear-Tree([string]$Path, [datetime]$Cutoff, [scriptblock]$ToolBusy,
    [switch]$KnownCache, [switch]$Installer) {
    try {
        $problem = Get-PathProblem $Path
        if ($problem) { throw $problem }
        if (-not [IO.Directory]::Exists($Path)) { throw 'folder absent' }
        $tree = Get-Inventory $Path $Cutoff -KnownCache:$KnownCache -Installer:$Installer
        if (-not $KnownCache -and ($tree.Protected -or -not $tree.Complete)) {
            Skip $Path 'cannot validate the entire temporary folder'
            return
        }
        if ($Installer -and ($tree.TotalBytes -lt 100MB -or $tree.PackageBytes -lt ($tree.TotalBytes / 2))) {
            Skip $Path 'installer folder requires at least 100 MiB and at least half its bytes in installer packages'
            return
        }
        if (-not $KnownCache -and -not $tree.NativeSafe) {
            Skip $Path 'temporary folder contains recent or locked items'
            return
        }
        $reason = & $ToolBusy
        if ($reason) { throw $reason }
        if (-not $KnownCache) {
            foreach ($item in $tree.Entries) {
                if (-not (Test-InventoryBudget $Path)) { return }
                $problem = Test-EntryHandle $item $Cutoff -Inventoried
                if ($problem) { Skip $item.FullName $problem; return }
            }
        }
        $deferral = Get-CleanupDeferral -CheckWork
        if ($deferral) { Skip $Path $deferral; return }
        Clear-Inventory $tree $Cutoff $Path
    } catch { Skip $Path $_.Exception.Message }
}

function ConvertFrom-FolderPath([string]$Encoded) {
    $path = $strictUtf8.GetString([Convert]::FromBase64String($Encoded))
    if ([Convert]::ToBase64String($strictUtf8.GetBytes($path)) -cne $Encoded -or
        $path -cnotmatch '\A[A-Za-z]:\\[^\x00-\x1f:*?"<>|/]+\z' -or
        $path -cne [IO.Path]::GetFullPath($path).TrimEnd('\')) {
        throw 'Use a full Windows folder path.'
    }
    return $path
}

function Read-FolderApproval([string]$Id) {
    $match = [regex]::Match($Id, $folderApprovalPattern)
    if (-not $match.Success) { throw 'Invalid DiskJanitor folder approval.' }
    return @{ Path = (ConvertFrom-FolderPath $match.Groups['path'].Value); Identity = $match.Groups['identity'].Value }
}

function Confirm-CustomFolder([string]$Path) {
    $problem = Get-PathProblem $Path
    if ($problem) { throw $problem }
    $appData = [IO.Path]::GetDirectoryName($localRoot)
    if ($Path -in @($profileRoot, $appData, $localRoot, $roamingRoot, $tempRoot)) {
        throw 'Choose a dedicated cleanup subfolder.'
    }
    $personalRoots = @(foreach ($name in @('DesktopDirectory', 'MyDocuments', 'MyPictures', 'MyMusic', 'MyVideos', 'Favorites')) {
        [Environment]::GetFolderPath($name)
    }) + @([DiskJanitor.Native]::DownloadsPath(), $env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial)
    foreach ($root in $personalRoots) {
        if ($root -and [IO.Path]::IsPathRooted($root) -and
            ((Test-UnderPath $Path $root) -or (Test-UnderPath $root $Path))) { throw 'protected personal or synced folder' }
    }
    $managedRoots = @("$profileRoot\.gradle", "$profileRoot\.opam", "$profileRoot\.nuget", "$profileRoot\.cache",
        "$localRoot\pip", "$localRoot\opam", "$localRoot\NuGet", "$localRoot\npm-cache", "$localRoot\Yarn\Cache",
        "$localRoot\SquirrelTemp") + @($updaters | ForEach-Object { $_.Root })
    foreach ($root in $managedRoots) {
        if ((Test-UnderPath $Path $root) -or (Test-UnderPath $root $Path)) { throw 'folder is managed by a built-in cleanup step' }
    }
    if (-not [IO.Directory]::Exists($Path)) { throw 'folder absent' }
    for ($part = [IO.DirectoryInfo]::new($Path); $part -and $part.FullName -ne $profileRoot; $part = $part.Parent) {
        if ($part.Name -match $projectNames -or $part.Name -match $installerDenylist) { throw 'protected folder name' }
        if ($part.Parent.FullName -eq $tempRoot -and $part.Name -match '^(Diagnostics|DiagOutputDir|codex-[\w.-]+|tdsi-[\w.-]+)$') {
            throw 'folder is managed by a built-in Temp cleanup step'
        }
        if ($part.FullName -eq $Path) { continue } # The inventory validates the selected folder and its contents.
        foreach ($entry in $part.EnumerateFileSystemInfos()) {
            if (-not (Test-InventoryBudget $Path)) { throw 'folder validation exceeded the time limit' }
            if ($entry.Name -match $projectNames) { throw "project marker in $($part.FullName)" }
        }
    }
}

function Invoke-CustomFolder([string]$Path, [string]$ExpectedIdentity) {
    Confirm-CustomFolder $Path
    $folderIdentity = ''
    $handle = [DiskJanitor.Native]::HoldDirectory($Path, [ref]$folderIdentity)
    try {
        if ($ExpectedIdentity -and $folderIdentity -cne $ExpectedIdentity) { throw 'folder replaced since approval; preview and add it again' }
        $tree = Get-Inventory $Path $day -Installer
        if (-not $tree.Complete -or $tree.Protected) { throw 'folder could not be fully verified or contains protected items' }
        $underTemp = Test-UnderPath $Path $tempRoot
        if ($underTemp) {
            $reason = Busy $installerProcess
            if ($reason) { throw $reason }
        }
        foreach ($item in $tree.Entries) {
            if (-not (Test-InventoryBudget $Path)) { throw 'folder cleanup exceeded the time limit' }
            if ($item -isnot [IO.FileInfo] -or $item.Extension -notin @('.tmp', '.log', '.dmp', '.cache')) { continue }
            if ($underTemp -and $item.Name -match '^(dd_|wct)') {
                $reason = Busy $installerProcess
                if ($reason) { Skip $item.FullName $reason; continue }
            }
            $deferral = Get-CleanupDeferral
            if ($deferral) { throw $deferral }
            Remove-Entry $item $day $Path
            if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { break }
        }
        if ($PreviewFolder) { return $folderIdentity }
    } finally { $handle.Dispose() }
}

function Find-Tool([string]$Name) {
    $cmd = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd -or $cmd.Source -match '\\WindowsApps\\') { throw "$Name unavailable" }
    $cmd.Source
}

function Tool([string]$Exe, [string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    $lines = @(& $Exe @Arguments 2>&1 | ForEach-Object { [string]$_ })
    if ($LASTEXITCODE -ne 0) { throw "$Exe exited with code $LASTEXITCODE ($($lines -join ' '))" }
    $lines
}

function Confirm-CachePath([string]$Reported, [string]$Expected) {
    if ([IO.Path]::GetFullPath($Reported.Trim()).TrimEnd('\') -ne $Expected.TrimEnd('\')) {
        throw "configured cache path differs from the expected path ($Reported)"
    }
    $problem = Get-PathProblem $Expected
    if ($problem) { throw "$Expected | $problem" }
}

function Clear-WithTool([string]$Name, [string]$Exe, [string[]]$Arguments, [string[]]$Paths,
    [scriptblock]$ToolBusy, [switch]$CheckProjects, [scriptblock]$FileFilter = { $true }) {
    $reason = & $ToolBusy
    if ($reason) { Skip $Name $reason; return }
    $inventories = [Collections.Generic.List[object]]::new()
    $nativeSafe = $true
    foreach ($path in $Paths) {
        if (-not (Test-InventoryBudget $Name)) { $nativeSafe = $false; break }
        try {
            $problem = Get-PathProblem $path
            if ($problem) { throw $problem }
            if (-not ([IO.Directory]::Exists($path) -or [IO.File]::Exists($path))) {
                Skip $path 'cache location absent'
                continue
            }
            $tree = Get-Inventory $path $hour -KnownCache:(-not $CheckProjects)
            if (-not $tree.NativeSafe -or -not $tree.Complete) { $nativeSafe = $false }
            if ($CheckProjects -and ($tree.Protected -or -not $tree.Complete)) {
                Skip $path 'cannot clear a build tree without a complete project-marker check'
                continue
            }
            $inventories.Add([pscustomobject]@{ Path = $path; Tree = $tree })
        } catch {
            Skip $path $_.Exception.Message
            $nativeSafe = $false
        }
    }
    $files = @(
        foreach ($entry in $inventories) {
            $entry.Tree.Entries | Where-Object { $_ -is [IO.FileInfo] -and (& $FileFilter $_) }
        }
    )
    if (-not $files.Count) { Skip $Name 'no eligible cache files found'; return }
    if ($nativeSafe -and -not $Manual) {
        foreach ($entry in $inventories) {
            foreach ($item in $entry.Tree.Entries) {
                if (-not (Test-InventoryBudget $Name)) { $nativeSafe = $false; break }
                $problem = Test-EntryHandle $item $hour -Inventoried
                if ($problem) { Skip $item.FullName $problem; $nativeSafe = $false; break }
            }
            if (-not $nativeSafe) { break }
        }
    }
    $reason = & $ToolBusy
    if ($reason) { Skip $Name $reason; return }
    $deferral = Get-CleanupDeferral -CheckWork
    if ($deferral) { Skip $Name $deferral; return }
    if ($Manual -or -not $nativeSafe) {
        $method = if ($Manual) { 'manual mode rechecks each item by exclusive handle' }
        else { 'using exclusive-handle cleanup because the native purge scope could not be cleared in full' }
        Log 'TOOL' "$Name | $method"
        foreach ($entry in $inventories) {
            Clear-Inventory $entry.Tree $hour $entry.Path $FileFilter
            if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { break }
        }
        return
    }
    if ($WhatIf) {
        Log 'WHATIF' "$Name would run $Exe $($Arguments -join ' ')"
        foreach ($entry in $inventories) {
            foreach ($item in $entry.Tree.Entries) {
                if ($item -is [IO.FileInfo] -and (& $FileFilter $item)) { Preview $item $entry.Path $hour }
            }
        }
        return
    }
    if (-not (Test-InventoryBudget $Name)) { return }
    Log 'TOOL' "$Name | running native cleanup"
    try {
        foreach ($line in @(Tool $Exe $Arguments)) { Log 'TOOL' "$Name | $line" }
    } finally {
        foreach ($item in $files) {
            try {
                $null = [IO.File]::GetAttributes($item.FullName)
                Skip $item.FullName "$Name left the item present"
            } catch [IO.FileNotFoundException] {
                Write-Removed $item.FullName $item.Length
            } catch [IO.DirectoryNotFoundException] {
                Write-Removed $item.FullName $item.Length
            } catch { Skip $item.FullName "cannot verify removal ($($_.Exception.Message))" }
        }
    }
}

function Clear-InstallerTemp {
    $guard = { Busy $installerProcess }
    $reason = & $guard
    if ($reason) { Skip 'installer Temp folders' $reason; return }
    $scanRoot = if ($TestRoot) { $TestRoot } else { $tempRoot }
    foreach ($dir in @(Get-ChildEntry $scanRoot | Where-Object PSIsContainer)) {
        if (-not (Test-InventoryBudget $scanRoot)) { return }
        if ($dir.Name -match $installerDenylist -or (-not $TestRoot -and $dir.Name -like 'dj-test-*')) {
            Skip $dir.FullName 'protected Temp folder name'
            continue
        }
        if ($dir.LastWriteTimeUtc -ge $hour -or $dir.CreationTimeUtc -ge $hour) {
            Skip $dir.FullName 'installer folder is newer than the applicable age limit'
            continue
        }
        Clear-Tree $dir.FullName $hour $guard -Installer
        if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { return }
    }
}

function Clear-OldTemp {
    foreach ($item in @(Get-ChildEntry $tempRoot)) {
        if (-not (Test-InventoryBudget $tempRoot)) { return }
        $problem = Get-PathProblem $item.FullName
        if ($problem) { Skip $item.FullName $problem; continue }
        if ($item.LastWriteTimeUtc -ge $day -or $item.CreationTimeUtc -ge $day) {
            Skip $item.FullName 'less than 24 hours old'
            continue
        }
        if ($item.PSIsContainer -and $item.Name -like '_MEI*') {
            Skip $item.FullName 'PyInstaller extraction folder may still have files mapped by a running app'
        } elseif ($item.PSIsContainer -and $item.Name -match $installerDenylist) {
            Skip $item.FullName 'protected Temp folder name'
        } elseif ($item.PSIsContainer -and $item.Name -match '^(Diagnostics|DiagOutputDir|codex-[\w.-]+|tdsi-[\w.-]+)$') {
            $guard = { Busy $installerProcess }
            if ($item.Name -like 'codex-*') { $guard = { Busy "($installerProcess)|(^codex.*$)" } }
            Clear-Tree $item.FullName $day $guard
        } elseif (-not $item.PSIsContainer -and $item.Name -match '\.(tmp|log|dmp)$') {
            if ($item.Name -match '^(dd_|wct)') {
                $reason = Busy $installerProcess
                if ($reason) { Skip $item.FullName $reason; continue }
            }
            Remove-Entry $item $day $tempRoot
        } else { Skip $item.FullName 'Temp item is not confidently identifiable as disposable' }
        if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { return }
    }
}

function Clear-Pip {
    $guard = { Busy '^pip(\d+(\.\d+)?)?$' '(?:^|\s)-m\s*["'']?pip(?:\s|["'']|$)|[\\/]pip(?:[\\/]__main__\.py|\.exe)' '^(python.*|py)$' }
    $reason = & $guard
    if ($reason) { Skip 'pip cache' $reason; return }
    $exe = Find-Tool 'python.exe'
    $base = @('-I', '-B', '-m', 'pip', '--disable-pip-version-check', 'cache')
    $path = "$localRoot\pip\cache"
    $reported = @(Tool $exe ($base + 'dir'))
    if ($reported.Count -ne 1) { throw 'cannot resolve pip cache path' }
    Confirm-CachePath $reported[0] $path
    $pipWheelRoot = "$path\wheels"
    Clear-WithTool 'pip cache' $exe ($base + 'purge') @("$path\http", "$path\http-v2", $pipWheelRoot) $guard -FileFilter {
        param($file)
        -not (Test-UnderPath $file.FullName $pipWheelRoot) -or $file.Name -like '*-*.whl'
    }
}

function Clear-Gradle {
    $guard = { Busy '^(studio64|idea64)$' 'GradleDaemon' '^javaw?$' }
    $reason = & $guard
    if ($reason) { Skip 'Gradle caches' $reason; return }
    Clear-Tree "$profileRoot\.gradle\caches" $hour $guard -KnownCache
}

function Clear-Opam {
    $guard = { Busy '^(opam.*|dune.*|ocaml.*)$' }
    $reason = & $guard
    if ($reason) { Skip 'opam switch cleanup' $reason; return }
    $exe = Find-Tool 'opam.exe'
    Push-Location -LiteralPath $profileRoot
    try {
        $root = @(Tool $exe @('var', 'root'))
        $prefix = @(Tool $exe @('var', 'prefix'))
        if ($root.Count -ne 1 -or $prefix.Count -ne 1 -or
            $root[0] -notin @("$localRoot\opam", "$profileRoot\.opam") -or
            [IO.Path]::GetDirectoryName($prefix[0]) -ne $root[0]) { throw 'could not verify a global opam switch' }
        $data = Join-Path $prefix[0] '.opam-switch'
        $argsBase = @('clean', '--switch-cleanup', '--color=never')
        $paths = @(
            foreach ($line in @(Tool $exe ($argsBase + '--dry-run'))) {
                if ($line -match '^Cleaning up switch ') { continue }
                if ($line -notmatch '^rm -rf "([^"]+)"(?:/\*)?$') { throw "unrecognized opam preview ($line)" }
                $path = [IO.Path]::GetFullPath($Matches[1])
                if ($path -eq $data -or -not (Test-UnderPath $path $data) -or
                    $path.Substring($data.Length + 1) -notmatch '^(backup|build|remove|extra-files-cache|sources)(\\|$)') {
                    throw "unexpected opam cleanup location ($path)"
                }
                $path
            }
        )
        Clear-WithTool 'opam switch cleanup' $exe $argsBase $paths $guard -CheckProjects
    } finally { Pop-Location }
}

function Clear-NuGet {
    $guard = { Busy '^(dotnet|nuget|msbuild|devenv|vstest.*|testhost)$' }
    $reason = & $guard
    if ($reason) { Skip 'NuGet caches' $reason; return }
    $exe = Find-Tool 'dotnet.exe'
    $paths = [ordered]@{
        'http-cache' = "$localRoot\NuGet\v3-cache"
        'temp' = "$tempRoot\NuGetScratch"
        'global-packages' = "$profileRoot\.nuget\packages"
    }
    foreach ($kind in $paths.Keys) {
        if ($kind -eq 'global-packages' -and (Free) -ge $urgentThreshold) { Skip "NuGet $kind" "requires less than $(GiB $urgentThreshold) free"; continue }
        if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { Skip "NuGet $kind" "$(GiB $target) target reached"; continue }
        try {
            $base = @('nuget', 'locals', $kind, '--force-english-output')
            $result = @(Tool $exe ($base + '--list'))
            if ($result.Count -ne 1 -or $result[0] -notmatch ('^{0}:\s*(.+)$' -f $kind)) {
                throw "cannot resolve NuGet path ($($result -join ' '))"
            }
            Confirm-CachePath $Matches[1] $paths[$kind]
            Clear-WithTool "NuGet $kind" $exe ($base + '--clear') @($paths[$kind]) $guard
        } catch { Skip "NuGet $kind" $_.Exception.Message }
    }
}

function Clear-AppInstaller {
    foreach ($rule in $updaters) {
        try {
            $reason = Busy "($installerProcess)|($($rule.Process))"
            if ($reason) { throw $reason }
            $dirs = if ($rule.Versioned) {
                @(Get-ChildEntry $rule.Root | Where-Object { $_.PSIsContainer -and $_.Name -match '^v?\d+(\.\d+){1,4}([-._]\w+)?$' } | ForEach-Object FullName)
            } else { $rule.Root }
            if (-not $dirs -or -not [IO.Directory]::Exists($rule.Root)) { throw 'no installer directory' }
            foreach ($dir in $dirs) {
                $items = @(Get-ChildEntry $dir | Where-Object { -not $_.PSIsContainer -and $_.Name -match '(\.msi$|Setup.*\.exe$)' })
                if (-not $items) { Skip $dir 'no matching installer files'; continue }
                foreach ($item in $items) {
                    if (-not (Test-InventoryBudget $rule.Root)) { return }
                    if ($item.Length -le 50MB) { Skip $item.FullName '50 MiB or smaller'; continue }
                    $reason = Busy "($installerProcess)|($($rule.Process))"
                    if ($reason) { Skip $item.FullName $reason; continue }
                    Remove-Entry $item $hour $dir
                    if (-not $WhatIf -and -not $ignoreTarget -and (Free) -ge $target) { return }
                }
            }
        } catch { Skip $rule.Root $_.Exception.Message }
    }
}

function Clear-OtherCache {
    $guard = { Busy '^(python.*|pip.*|uv|node|npm|npx|yarn|pnpm|dvisvgm|pre-commit)$' }
    foreach ($item in @(Get-ChildEntry "$profileRoot\.cache")) {
        if (-not $item.PSIsContainer -or $item.Name -notin $cacheNames) {
            Skip $item.FullName 'cache is not on the verified allowlist'
            continue
        }
        Clear-Tree $item.FullName $hour $guard -KnownCache
        if ((Free) -ge $urgentThreshold) { return }
    }
    try {
        $npm = Find-Tool 'npm.cmd'
        $reason = & $guard
        if ($reason) { Skip 'npm cache' $reason } else {
            $path = "$localRoot\npm-cache"
            $quiet = @('--logs-max=0', '--update-notifier=false')
            $reported = @(Tool $npm ($quiet + @('config', 'get', 'cache')))
            if ($reported.Count -ne 1) { throw 'cannot resolve npm cache path' }
            Confirm-CachePath $reported[0] $path
            Clear-WithTool 'npm cache' $npm ($quiet + @('cache', 'clean', '--force')) @("$path\_cacache") $guard
        }
    } catch { Skip 'npm cache' $_.Exception.Message }
    if ((Free) -ge $urgentThreshold) { return }
    try {
        $yarnRoot = "$localRoot\Yarn\Cache"
        $reason = & $guard
        if ($reason) { throw $reason }
        if (-not [IO.Directory]::Exists($yarnRoot)) { throw 'Yarn Classic cache absent' }
        $yarn = Find-Tool 'yarn.cmd'
        $reported = @(Tool $yarn @('--version'))
        if ($reported.Count -ne 1 -or $reported[0] -notmatch '^1\.') { throw 'Yarn Classic is unavailable' }
        $argsBase = @('--non-interactive', '--cache-folder', $yarnRoot, 'cache')
        $reported = @(Tool $yarn ($argsBase + 'dir'))
        if ($reported.Count -ne 1 -or -not (Test-UnderPath $reported[0] $yarnRoot)) { throw 'cannot verify the Yarn cache path' }
        Clear-WithTool 'Yarn Classic cache' $yarn ($argsBase + 'clean') @($reported[0]) $guard
    } catch { Skip 'Yarn Classic cache' $_.Exception.Message }
    if ((Free) -ge $urgentThreshold) { return }
    Clear-Tree "$localRoot\SquirrelTemp" $hour { Busy '^(update|squirrel.*|setup|msiexec)$' }
}

function Write-GrowthReport {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $folders = @{}
    $createdFolders = @{}
    $large = New-Object 'System.Collections.Generic.List[System.IO.FileInfo]'
    $queue = New-Object 'System.Collections.Generic.Queue[string]'
    foreach ($root in @($localRoot, $roamingRoot, $profileRoot)) { $queue.Enqueue($root) }
    while ($queue.Count -and $timer.Elapsed.TotalSeconds -lt 60 -and $runClock.Elapsed -lt $runBudget) {
        $path = $queue.Dequeue()
        $directBytes = 0L
        try {
            if (Get-PathProblem $path) { continue }
            Get-ChildItem -LiteralPath $path -Force -ErrorAction SilentlyContinue | ForEach-Object {
                if ($timer.Elapsed.TotalSeconds -ge 60 -or $runClock.Elapsed -ge $runBudget) {
                    throw [OperationCanceledException]::new()
                }
                if ($_.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline)) { return }
                if ($_.PSIsContainer) {
                    if ($_.FullName -notin @($localRoot, $roamingRoot) -and -not (Get-PathProblem $_.FullName)) {
                        if ($_.CreationTimeUtc -ge $day) { $createdFolders[$_.FullName] = 0L }
                        $queue.Enqueue($_.FullName)
                    }
                } else {
                    $directBytes += $_.Length
                    if ($_.LastWriteTimeUtc -ge $day -or $_.CreationTimeUtc -ge $day) {
                        $folders[$path] += $_.Length
                        if ($_.Length -ge 256MB) { $large.Add($_) }
                    }
                }
            }
        } catch [OperationCanceledException] {
            Write-Verbose 'Keeping the partial folder size in the growth sample.'
        } finally {
            for ($parent = $path; $parent -and (Test-UnderPath $parent $profileRoot); $parent = [IO.Path]::GetDirectoryName($parent)) {
                if ($createdFolders.ContainsKey($parent)) { $createdFolders[$parent] += $directBytes }
            }
        }
    }
    Log 'INFO' 'Folder activity in the last 24 hours, by bytes of files created or modified (up to 60 seconds of sampling).'
    foreach ($entry in @($folders.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10)) {
        Log 'INFO' "$($entry.Key) | $(Size $entry.Value)"
    }
    Log 'INFO' 'Largest folders created in the last 24 hours, by descendant file bytes observed in the sample.'
    foreach ($entry in @($createdFolders.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10)) {
        Log 'INFO' "$($entry.Key) | $(Size $entry.Value)"
    }
    foreach ($item in @($large | Sort-Object Length -Descending | Select-Object -First 10)) {
        Log 'INFO' "Large recently changed file $($item.FullName) | $(Size $item.Length)"
    }
    Log 'INFO' 'Compare historical pagefile.sys and shadow-storage sizes if available. An administrator can inspect current shadow storage with vssadmin list shadowstorage.'
    Log 'INFO' 'If you use StorageChronicle, compare your latest snapshots in Folder growth.'
}

function Read-CleanupPriority {
    for ($directory = [IO.DirectoryInfo]::new($priorityRoot); $directory; $directory = $directory.Parent) {
        try { $entry = Get-Item -LiteralPath $directory.FullName -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { continue }
        if (-not $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "DiskJanitor priorities directory is missing or redirected at $($directory.FullName)."
        }
    }
    try { $item = Get-Item -LiteralPath $priorityPath -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { return $defaultPriorityIds }
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'DiskJanitor priorities must be a regular file.'
    }
    if ($item.Length -gt 65536) { throw 'DiskJanitor priorities file is too large.' }
    $json = [IO.File]::ReadAllText($item.FullName)
    # Windows PowerShell accepts single quotes in JSON. Enforce standard JSON string syntax.
    $jsonString = '"(?:[^"\\\x00-\x1f]|\\(?:["\\/bfnrt]|u[0-9a-fA-F]{4}))*"'
    $jsonArray = '\A[ \t\r\n]*\[[ \t\r\n]*' + $jsonString +
        '(?:[ \t\r\n]*,[ \t\r\n]*' + $jsonString + ')*[ \t\r\n]*\][ \t\r\n]*\z'
    if ($json -cmatch '\A[ \t\r\n]*\[[ \t\r\n]*\][ \t\r\n]*\z') { return }
    if ($json -cnotmatch $jsonArray) { throw 'DiskJanitor priorities must be a JSON array of strings.' }
    $parsed = ConvertFrom-Json -InputObject $json
    $ids = @($parsed)
    $remaining = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $folders = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($id in $defaultPriorityIds) { $null = $remaining.Add($id) }
    foreach ($id in $ids) {
        if ($id -is [string] -and $id.StartsWith('folder:', [StringComparison]::Ordinal)) {
            $approval = Read-FolderApproval $id
            if (-not $folders.Add($approval.Path)) { throw 'Repeated DiskJanitor cleanup folder.' }
        } elseif ($id -isnot [string] -or -not $remaining.Remove($id)) { throw 'Unknown or repeated DiskJanitor cleanup step.' }
    }
    return $ids
}

function Get-OrderedCleanupStep([string[]]$Ids) {
    foreach ($id in $Ids) {
        if ($id.StartsWith('folder:', [StringComparison]::Ordinal)) {
            $folder = Read-FolderApproval $id
            @{ Id = $id; Name = $folder.Path; Folder = $folder }
        } else {
            $cleanupSteps | Where-Object { [string]::Equals($_.Id, $id, [StringComparison]::Ordinal) }
        }
    }
}

function Get-PriorityToken([string[]]$Ids) {
    if (-not $Ids.Count) { return 'none' }
    $token = $Ids -join ','
    if ($token.IndexOf(':') -lt 0) { return $token }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return 'sha256:' + [BitConverter]::ToString($hash.ComputeHash($strictUtf8.GetBytes($token))).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
}

function Read-ThresholdConfiguration {
    try { $item = Get-Item -LiteralPath $settingsPath -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { return }
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'DiskJanitor settings must be a regular file.'
    }
    $json = [IO.File]::ReadAllText($item.FullName)
    if (-not $json.TrimStart().StartsWith('{', [StringComparison]::Ordinal)) {
        throw 'DiskJanitor settings must be a JSON object.'
    }
    $names = @('urgentGiB', 'preventiveGiB', 'targetGiB')
    # Windows PowerShell is permissive about duplicate keys and integer spellings.
    $shape = '\A\s*\{\s*"[A-Za-z]+"\s*:\s*[1-9][0-9]*(?:\s*,\s*"[A-Za-z]+"\s*:\s*[1-9][0-9]*){2}\s*\}\s*\z'
    if ($json -cnotmatch $shape) {
        throw 'DiskJanitor settings must contain each threshold exactly once as a positive JSON integer.'
    }
    $settings = ConvertFrom-Json -InputObject $json
    if ($settings -isnot [pscustomobject] -or @($settings.PSObject.Properties).Count -ne $names.Count) {
        throw 'DiskJanitor settings must contain urgentGiB, preventiveGiB and targetGiB.'
    }
    foreach ($name in $names) {
        if ($settings.PSObject.Properties.Name -cnotcontains $name) { throw "DiskJanitor setting $name is missing." }
        $value = $settings.$name
        if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 1 -or $value -gt [int]::MaxValue) {
            throw "DiskJanitor setting $name must be a positive whole GiB value."
        }
    }
    if ($settings.urgentGiB -ge $settings.preventiveGiB -or $settings.preventiveGiB -ge $settings.targetGiB) {
        throw 'DiskJanitor thresholds must be ordered urgent < preventive < target.'
    }
    $settings
}

function Get-StateFile {
    $item = Get-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw "Expected a regular state file at $statePath"
    }
    return $item
}

function Write-CooldownState([hashtable]$State) {
    $null = Get-StateFile
    $temporary = Join-Path ([IO.Path]::GetDirectoryName($statePath)) ('state-' + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $json = ConvertTo-Json -InputObject $State -Compress
        [IO.File]::WriteAllText($temporary, $json)
        $existing = Get-StateFile
        if ($existing) { [IO.File]::Replace($temporary, $statePath, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $statePath) }
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Read-CooldownState {
    $item = Get-StateFile
    if (-not $item) {
        if (-not $WhatIf) { Write-CooldownState @{} }
        return @{}
    }
    try {
        $state = @{}
        $json = [IO.File]::ReadAllText($item.FullName)
        $parsed = ConvertFrom-Json -InputObject $json
        if ($parsed -isnot [pscustomobject] -or $json.Trim()[0] -ne '{') { throw 'expected a JSON object' }
        foreach ($entry in $parsed.PSObject.Properties) {
            $time = if ($entry.Value -is [datetime]) { [DateTimeOffset]$entry.Value }
            else { [DateTimeOffset]::Parse([string]$entry.Value, [Globalization.CultureInfo]::InvariantCulture) }
            $state[$entry.Name] = $time.ToUniversalTime().ToString('o')
        }
        return $state
    } catch {
        Log 'WARN' "Cooldown state is corrupt ($($_.Exception.Message))."
        if (-not $WhatIf) {
            Write-CooldownState @{}
            Log 'INFO' 'Recreated cooldown state.'
        }
        return @{}
    }
}

function Get-CooldownDeferral([string]$Name, [hashtable]$State, [long]$Available) {
    if ($Force -or -not $State.ContainsKey($Name)) { return }
    Get-CooldownReason ([string]$State[$Name]) ([DateTimeOffset]::UtcNow) $Available $urgentThreshold
}

function Send-CleanupToast([string]$Message) {
    try {
        if (Get-Module -ListAvailable -Name BurntToast) {
            New-BurntToastNotification -Text @('DiskJanitor', $Message) -ErrorAction Stop
            return
        }
    } catch { Log 'ERROR' "BurntToast failed ($($_.Exception.Message)); trying Windows notifications." }
    try {
        $app = Get-StartApps | Where-Object Name -EQ 'Windows PowerShell' | Select-Object -First 1
        if (-not $app) { throw 'the Windows PowerShell Start app ID is unavailable' }
        $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
        $null = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType=WindowsRuntime]
        $null = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime]
        $xml = [Windows.Data.Xml.Dom.XmlDocument]::new()
        $body = [Security.SecurityElement]::Escape($Message)
        $xml.LoadXml("<toast><visual><binding template='ToastGeneric'><text>DiskJanitor</text><text>$body</text></binding></visual></toast>")
        $toast = [Windows.UI.Notifications.ToastNotification]::new($xml)
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app.AppID).Show($toast)
    } catch { Log 'ERROR' "Windows toast failed ($($_.Exception.Message))." }
}

function Write-PreviewSummary {
    foreach ($key in $previewSteps.Keys) {
        $stats = $previewSteps[$key]
        Log 'WHATIF' "Step total | $key | $($stats.Count) candidates, $(Size $stats.Bytes)"
    }
    foreach ($key in @($previewFolders.Keys | Sort-Object)) {
        $stats = $previewFolders[$key]
        Log 'WHATIF' "$key | $($stats.Count) candidates, $(Size $stats.Bytes)"
    }
    if (-not $showAll -and -not $PreviewFolder) {
        foreach ($item in @($previewItems | Sort-Object Bytes -Descending | Select-Object -First 20)) {
            Log 'WHATIF' "largest item | $($item.Path) | $(Size $item.Bytes)"
        }
    }
    foreach ($key in @($skipTallies.Keys | Sort-Object)) {
        Log 'INFO' "Skip tally | $key | $($skipTallies[$key])"
    }
    Log 'WHATIF' "$previewCount candidates totaling $(Size $previewBytes)."
}

function Get-DataDriveModulePath {
    $item = Get-Item -LiteralPath (Join-Path $installRoot 'DataDriveCleanup.ps1') -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'DataDriveCleanup.ps1 must be a regular script file.'
    }
    return $item.FullName
}

function Initialize-DiskJanitorNative {
    if (-not ('DiskJanitor.Native' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskJanitor {
    public static class Native {
        [StructLayout(LayoutKind.Sequential)]
        struct FileInfo {
            public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PowerStatus {
            public byte Line, Battery, Percent, Flag;
            public uint Lifetime, FullLifetime;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct LastInput { public uint Size, Tick; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder name, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
            ref byte delete, uint size);
        [DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out PowerStatus status);
        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LastInput input);
        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

        static long Combine(uint high, uint low) { return ((long)high << 32) | low; }
        static string Failure() { return new Win32Exception(Marshal.GetLastWin32Error()).Message; }
        const uint openReparsePointAndDirectory = 0x02200000;
        const uint readOnlySystemReparseOffline = 0x00001405;

        public static string DownloadsPath() {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            IntPtr path;
            int result = SHGetKnownFolderPath(ref downloads, 0x4000, IntPtr.Zero, out path);
            try {
                Marshal.ThrowExceptionForHR(result);
                return Marshal.PtrToStringUni(path);
            } finally { Marshal.FreeCoTaskMem(path); }
        }

        static bool MatchesPath(SafeFileHandle handle, string path) {
            var finalPath = new StringBuilder(32768);
            uint count = GetFinalPathNameByHandle(handle, finalPath, (uint)finalPath.Capacity, 0);
            return count != 0 && count < finalPath.Capacity &&
                String.Equals(finalPath.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase);
        }

        public static SafeFileHandle HoldDirectory(string path, out string identity) {
            return HoldDirectoryCore(path, false, out identity);
        }

        public static SafeFileHandle HoldDataVolume(string path, out string identity) {
            if (path.Length != 3 || path[1] != ':' || path[2] != '\\')
                throw new IOException("expected an absolute volume root");
            return HoldDirectoryCore(path, true, out identity);
        }

        public static string VolumeSerial(SafeFileHandle handle) {
            FileInfo info;
            if (!GetFileInformationByHandle(handle, out info)) throw new IOException("cannot verify volume: " + Failure());
            return info.Volume.ToString("x8");
        }

        static SafeFileHandle HoldDirectoryCore(string path, bool volumeRoot, out string identity) {
            // Keep the selected directory open without delete sharing until this step finishes.
            var handle = CreateFile(@"\\?\" + path, 0x81, 3, IntPtr.Zero,
                3, openReparsePointAndDirectory, IntPtr.Zero);
            try {
                if (handle.IsInvalid) throw new IOException("cannot open cleanup folder: " + Failure());
                FileInfo info;
                uint protectedAttributes = volumeRoot ? readOnlySystemReparseOffline & ~4u : readOnlySystemReparseOffline;
                if (!MatchesPath(handle, path) || !GetFileInformationByHandle(handle, out info) ||
                    (info.Attributes & (protectedAttributes | 16)) != 16 ||
                    (info.IndexHigh == 0 && info.IndexLow == 0))
                    throw new IOException("cannot verify regular cleanup folder");

                string key = path.ToUpperInvariant() + "|" + info.Volume.ToString("x8") + "|" +
                    info.IndexHigh.ToString("x8") + info.IndexLow.ToString("x8") + "|" +
                    info.CreatedHigh.ToString("x8") + info.CreatedLow.ToString("x8");
                using (var hash = SHA256.Create()) {
                    identity = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key)))
                        .Replace("-", "").ToLowerInvariant();
                }
                return handle;
            } catch {
                handle.Dispose();
                throw;
            }
        }

        public static string Check(string path, long cutoff, long written, long length, bool delete, bool updatedDirectory) {
            string ignored;
            return CheckCore(path, cutoff, written, length, delete, updatedDirectory, null, null, out ignored);
        }

        public static string CheckDataFile(string path, long cutoff, long written, long length, bool delete,
            string expectedVolume, string expectedIdentity, out string identity) {
            return CheckCore(path, cutoff, written, length, delete, false, expectedVolume, expectedIdentity, out identity);
        }

        static string CheckCore(string path, long cutoff, long written, long length, bool delete, bool updatedDirectory,
            string expectedVolume, string expectedIdentity, out string identity) {
            identity = null;
            const uint deleteAndReadAttributes = 0x10080;
            using (var handle = CreateFile(@"\\?\" + path, deleteAndReadAttributes, 0, IntPtr.Zero,
                    3, openReparsePointAndDirectory, IntPtr.Zero)) {
                if (handle.IsInvalid) return "exclusive access failed: " + Failure();
                if (!MatchesPath(handle, path)) return "opened path differs from the candidate";
                FileInfo info;
                if (!GetFileInformationByHandle(handle, out info)) return "cannot verify item: " + Failure();
                if ((info.Attributes & readOnlySystemReparseOffline) != 0)
                    return "read-only, system, offline or reparse item";
                bool directory = (info.Attributes & 16) != 0;
                if (directory != (length < 0) || (!directory && info.Links != 1))
                    return "item type changed or file has multiple hard links";
                var modified = Combine(info.WrittenHigh, info.WrittenLow);
                if ((modified >= cutoff && !(directory && updatedDirectory)) || Combine(info.CreatedHigh, info.CreatedLow) >= cutoff)
                    return "newer than the applicable age limit";
                if (modified != written || (!directory && Combine(info.SizeHigh, info.SizeLow) != length))
                    return "item changed since inventory";
                if (expectedVolume != null) {
                    if (directory || (info.IndexHigh == 0 && info.IndexLow == 0))
                        return "cannot verify data-drive file identity";
                    if (!String.Equals(info.Volume.ToString("x8"), expectedVolume, StringComparison.Ordinal))
                        return "data-drive volume changed";
                    identity = info.Volume.ToString("x8") + info.IndexHigh.ToString("x8") + info.IndexLow.ToString("x8") +
                        info.CreatedHigh.ToString("x8") + info.CreatedLow.ToString("x8");
                    if (!String.IsNullOrEmpty(expectedIdentity) && !String.Equals(identity, expectedIdentity, StringComparison.Ordinal))
                        return "file replaced since approval";
                }
                byte markForDeletion = 1;
                if (delete && !SetFileInformationByHandle(handle, 4, ref markForDeletion, 1))
                    return "cannot remove item: " + Failure();
                return null;
            }
        }

        // Readings only; the deferral decision is made by Get-PowerDeferralReason.
        public static void PowerReadings(out bool powerKnown, out int acLine, out bool idleKnown, out uint idleMilliseconds) {
            PowerStatus power;
            powerKnown = GetSystemPowerStatus(out power);
            acLine = powerKnown ? power.Line : 255;
            var input = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            idleKnown = GetLastInputInfo(ref input);
            idleMilliseconds = idleKnown ? unchecked((uint)Environment.TickCount - input.Tick) : 0;
        }
    }
}
'@
    }
}

# Activity guards per built-in rule, shared by reviewed manual execution.
$ruleGuards = @{
    'installer-temp' = { Busy $installerProcess }
    'pip' = { Busy '^pip(\d+(\.\d+)?)?$' '(?:^|\s)-m\s*["'']?pip(?:\s|["'']|$)|[\\/]pip(?:[\\/]__main__\.py|\.exe)' '^(python.*|py)$' }
    'gradle' = { Busy '^(studio64|idea64)$' 'GradleDaemon' '^javaw?$' }
    'opam' = { Busy '^(opam.*|dune.*|ocaml.*)$' }
    'nuget' = { Busy '^(dotnet|nuget|msbuild|devenv|vstest.*|testhost)$' }
    'app-update-installers' = { Busy "($installerProcess)|(^zoom.*$)|(^onedrive(setup|update|standaloneupdater).*$)" }
    'other-developer-caches' = { Busy '^(python.*|pip.*|uv|node|npm|npx|yarn|pnpm|dvisvgm|pre-commit|update|squirrel.*|setup|msiexec)$' }
}

function Confirm-PriorityRoot {
    for ($directory = [IO.DirectoryInfo]::new($priorityRoot); $directory; $directory = $directory.Parent) {
        if ($directory.Exists -and ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "DiskJanitor settings directory is redirected at $($directory.FullName)."
        }
    }
    $null = [IO.Directory]::CreateDirectory($priorityRoot)
    return $priorityRoot
}

function Get-SettingsRevision {
    $item = Get-Item -LiteralPath $settingsPath -Force -ErrorAction SilentlyContinue
    $bytes = if ($item -and -not $item.PSIsContainer) { [IO.File]::ReadAllBytes($item.FullName) }
        else { [Text.Encoding]::UTF8.GetBytes('default-thresholds') }
    return Get-CleanupSha256 $bytes
}

# Finishes a reviewed-plan preview or execution on the system drive. The inventory above ran
# read-only with the engine's own rules, so $planEntries is the engine's current eligible set.
function Complete-SystemProtocol {
    $volumeId = [DiskJanitorPlan.Native]::VolumeId($systemRoot)
    $settingsRevision = Get-SettingsRevision
    $prioritiesRevision = Get-CleanupSha256 ([Text.UTF8Encoding]::new($false).GetBytes([string]$priorityToken))
    $freeNow = Free
    $protocolResult['volumeId'] = $volumeId
    $protocolResult['freeBeforeBytes'] = $freeNow
    $protocolResult['lastObservedFreeBytes'] = $freeNow # only the executor's final measurement sets freeAfterBytes
    if ($PlanDirectory) {
        $warnings = @(if ($planIncomplete) { $planIncomplete })
        $plan = New-CleanupPlan 'System' $volumeId $systemRoot $settingsRevision $prioritiesRevision (-not $planIncomplete) $warnings $target $freeNow $planEntries $planSkips
        $null = Write-CleanupPlanFile $PlanDirectory $plan $stateRoot
        $protocolResult['planId'] = $plan.planId
        $protocolResult['selectedCount'] = $plan.entryCount
        $protocolResult['selectedBytes'] = $plan.totalBytes
        $status = if ($planIncomplete) { 'PreviewIncomplete' } else { 'PreviewComplete' }
        $null = Complete-CleanupResult $protocolResult $status $planIncomplete $null
        return
    }
    if ([string]$transfer.Plan['volumeId'] -cne $volumeId) { throw 'The drive changed since the preview. Preview again.' }
    if ([string]$transfer.Plan['settingsRevision'] -cne $settingsRevision -or
        [string]$transfer.Plan['prioritiesRevision'] -cne $prioritiesRevision) {
        throw 'Cleanup settings or priorities changed since the preview. Preview again.'
    }
    if ([long]$transfer.Plan['targetBytes'] -ne $target) { throw 'The target changed since the preview. Preview again.' }
    if ($planIncomplete) {
        $null = Complete-CleanupResult $protocolResult 'ReviewRequired' "Could not recheck every reviewed location: $planIncomplete" $protocolRecord
        return
    }
    $fresh = @{}
    foreach ($entry in $planEntries) {
        $key = Get-CleanupKey $entry.path
        $fresh[$key] = [pscustomobject]@{ path = $entry.path; identity = $entry.identity; length = $entry.length
            lastWriteFileTimeUtc = $entry.lastWriteFileTimeUtc; cutoff = $planCutoffs[$key]; ruleId = $entry.ruleId }
    }
    $difference = Compare-CleanupPlan $transfer.Plan $fresh @($transfer.Request['selected'])
    if ($difference.New.Count -or $difference.Changed.Count) {
        $examples = @(@($difference.New) + @($difference.Changed) | Select-Object -First 20)
        Write-CleanupEvent @{ type = 'difference'; new = $difference.New.Count; changed = $difference.Changed.Count
            missing = $difference.Missing.Count; examples = $examples }
        $reason = "Eligibility changed since the preview: $($difference.New.Count) newly eligible, $($difference.Changed.Count) selected changed. Preview again."
        Log 'INFO' "Manual cleanup needs another review. $reason"
        $null = Complete-CleanupResult $protocolResult 'ReviewRequired' $reason $protocolRecord
        return
    }
    $script:WhatIf = [switch]$false
    Log 'INFO' "Reviewed manual cleanup started. Mode=$($transfer.Request['mode']) Selected=$(@($transfer.Request['selected']).Count)"
    Write-CleanupEvent @{ type = 'phase'; phase = 'execute'; message = 'Removing reviewed files' }
    $removedByRule = @{}
    $gate = {
        param($RuleId)
        $deferral = Get-CleanupDeferral -CheckWork
        if ($deferral) { return @{ Stop = $true; Reason = "Manual cleanup paused: $deferral." } }
        $guard = $ruleGuards[$RuleId]
        if ($RuleId.StartsWith('folder:', [StringComparison]::Ordinal) -and
            (Test-UnderPath (Read-FolderApproval $RuleId).Path $tempRoot)) { $guard = { Busy $installerProcess } }
        if ($guard) {
            $reason = & $guard
            if ($reason) { return "skipped while $reason" }
        }
    }
    $revalidate = {
        param($Entry, $FreshEntry)
        $problem = Get-PathProblem $Entry['path']
        if ($problem) { return $problem }
        $rule = [string]$Entry['ruleId']
        if (($rule -eq 'other-developer-caches' -or ($rule -eq 'nuget' -and (Test-UnderPath $Entry['path'] "$profileRoot\.nuget\packages"))) -and
            (Free) -ge $urgentThreshold) { return "requires less than $(GiB $urgentThreshold) free" }
        if ($rule.StartsWith('folder:', [StringComparison]::Ordinal) -and
            [IO.Path]::GetExtension($Entry['path']) -notin @('.tmp', '.log', '.dmp', '.cache')) { return 'not an approved disposable file type' }
        # Per-item activity guards, as in the Temp cleanup steps.
        if (($rule -eq 'old-temp' -or $rule.StartsWith('folder:', [StringComparison]::Ordinal)) -and (Test-UnderPath $Entry['path'] $tempRoot)) {
            $relative = $Entry['path'].Substring($tempRoot.TrimEnd('\').Length + 1)
            $top = $relative.Split('\')[0]
            $pattern = if ($top -like 'codex-*') { "($installerProcess)|(^codex.*$)" }
                elseif ([IO.Path]::GetFileName($Entry['path']) -match '^(dd_|wct)' -or $top -match '^(Diagnostics|DiagOutputDir|tdsi-[\w.-]+)$') { $installerProcess }
            if ($pattern) {
                $reason = Busy $pattern
                if ($reason) { return "skipped while $reason" }
            }
        }
    }
    $onRemoved = {
        param($Entry)
        Write-Removed $Entry['path'] ([long]$Entry['length'])
        $removedByRule[[string]$Entry['ruleId']] = 1 + [int]$removedByRule[[string]$Entry['ruleId']]
        Wait-CleanupFixtureBarrier
    }
    $deadline = [datetime]::UtcNow + ($runBudget - $runClock.Elapsed)
    $result = Invoke-CleanupPlanExecution -Plan $transfer.Plan -Request $transfer.Request -Fresh $fresh `
        -GetFree { Free } -Now { [datetime]::UtcNow } -Deadline $deadline -Result $protocolResult `
        -GroupGate $gate -Revalidate $revalidate -OnRemoved $onRemoved -RecordPath $protocolRecord
    foreach ($step in $steps) {
        if ($step.Cache -and $removedByRule[[string]$step.Id]) {
            $cacheState[$step.Name] = [DateTimeOffset]::UtcNow.ToString('o')
            Write-CooldownState $cacheState
        }
    }
    Log 'INFO' "$volumeLabel free after run: $(Size (Free))"
    Log 'RESULT' "$($result.status) | $($result.stopReason)"
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run from a non-elevated PowerShell session.'
}
if ($ExpectedThresholds -and (-not $Manual -or $ExpectedThresholds -notmatch '^\d+:\d+:\d+$')) {
    throw 'ExpectedThresholds requires manual mode and three whole GiB values.'
}
if ($ExpectedPriorities -and (-not $Manual -or $ExpectedPriorities -cnotmatch '\A(?:[a-z-]+(?:,[a-z-]+)*|sha256:[0-9a-f]{64})\z')) {
    throw 'ExpectedPriorities requires manual mode and a list of cleanup step IDs.'
}
if ($Manual -and ($Scheduled -or $Force -or $TestRoot)) {
    throw 'Use -Manual by itself or with -WhatIf.'
}
if ($PreviewFolder -and (-not $Manual -or -not $WhatIf -or $ExpectedThresholds -or $ExpectedPriorities)) {
    throw 'PreviewFolder requires an isolated manual dry run.'
}
if (($DescribeDataDrive -or $PreviewDataDrive) -and
    ($Manual -or $Scheduled -or $Force -or $TestRoot -or $PreviewFolder -or ($DescribeDataDrive -and $PreviewDataDrive))) {
    throw 'Use DescribeDataDrive or PreviewDataDrive as a separate read-only operation.'
}
if ($DataDrivePreviewPlan -and -not $PreviewDataDrive) { throw 'DataDrivePreviewPlan is for read-only D: previews.' }
if ($RunDataDrive) {
    throw 'RunDataDrive was replaced by reviewed cleanup plans. Update StorageChronicle to the matching version, then preview D: again.'
}
if ($Manual -and -not $WhatIf -and -not $ExecutePlan) {
    throw 'This DiskJanitor engine runs manual cleanup only from a reviewed plan. Update StorageChronicle to the matching version, then preview and review before running cleanup.'
}
if ($PlanDirectory -and (-not $Manual -or -not $WhatIf -or $ExecutePlan -or $PreviewFolder -or $ExpectedThresholds -or $ExpectedPriorities)) {
    throw 'PlanDirectory is for a manual read-only preview.'
}
if ($ExecutePlan -and (-not $Manual -or $WhatIf -or -not $PlanDigest -or $PreviewFolder -or $ExpectedThresholds -or $ExpectedPriorities)) {
    throw 'ExecutePlan requires -Manual and the reviewed plan digest.'
}
if (-not $protocol -and ($StopEvent -or $OwnerPid -or $PlanDigest -or
        ($PSBoundParameters.ContainsKey('Drive') -and -not ($DescribeDataDrive -or $PreviewDataDrive)))) {
    throw 'Drive, PlanDigest, StopEvent and OwnerPid are for reviewed cleanup plans and drive step previews.'
}
if (($DescribeDataDrive -or $PreviewDataDrive) -and $Drive -eq 'System') {
    if ($PSBoundParameters.ContainsKey('Drive')) { throw 'Step previews are for D: or an enrolled drive.' }
    $Drive = 'Data'
}
if ($protocol) {
    $cleanupEngineItem = Get-Item -LiteralPath (Join-Path $installRoot 'CleanupEngine.ps1') -Force
    if ($cleanupEngineItem.PSIsContainer -or ($cleanupEngineItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'CleanupEngine.ps1 must be a regular script file beside the engine.'
    }
    . $cleanupEngineItem.FullName
    Initialize-CleanupNative
    Initialize-CleanupStop $StopEvent $OwnerPid
    if ($FixtureProfile) { $cleanupFixtureHooks = Join-Path $FixtureProfile 'hooks' }
    $planEntries = [Collections.Generic.List[object]]::new()
    $planSkips = [Collections.Generic.List[object]]::new()
    $planKeys = @{}
    $planCutoffs = @{}
    $planIncomplete = $null
    $currentRuleId = 'unknown'
    $currentRank = 0
    $protocolFinished = $false
    $protocolResult = New-CleanupResult $Drive 'Manual' 'Running' $null
}
if ($PSBoundParameters.ContainsKey('ScheduledDrive') -and (-not $Scheduled -or $TestRoot)) {
    throw 'ScheduledDrive is for a scheduled check only.'
}
if ($TestRoot) {
    $TestRoot = [IO.Path]::GetFullPath($TestRoot).TrimEnd('\')
    if (-not $Force -or $Scheduled -or [IO.Path]::GetDirectoryName($TestRoot) -ne $tempRoot -or
        [IO.Path]::GetFileName($TestRoot) -notmatch '^dj-test-[a-z0-9-]+$' -or
        -not [IO.Directory]::Exists($TestRoot) -or (Get-PathProblem $TestRoot)) {
        throw 'TestRoot requires -Force and an existing direct dj-test-* child of this user Temp.'
    }
}
$mutex = [Threading.Mutex]::new($false, ('Global\DiskJanitor-' + $identity.User.Value))
$entered = $false
$runScheduledDataDrive = $false
try {
    try { $entered = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $entered = $true }
    if (-not $entered) {
        Write-Information 'SKIP Another DiskJanitor session is running.' -InformationAction Continue
        if ($protocol) {
            $null = Complete-CleanupResult $protocolResult 'Busy' 'Another DiskJanitor session is running. Try again after it finishes.' $null
            $protocolFinished = $true
        }
        return
    }
    $installVolume = [IO.Path]::GetPathRoot($installRoot)
    if ($installVolume -notmatch '^[A-Za-z]:\\$' -or [IO.DriveInfo]::new($installVolume).DriveType -ne 'Fixed') {
        throw 'DiskJanitor must be installed on a local fixed drive.'
    }
    for ($ancestor = [IO.DirectoryInfo]::new($installRoot); $ancestor; $ancestor = $ancestor.Parent) {
        if (-not $ancestor.Exists -or ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "DiskJanitor installation path is missing or redirected at $($ancestor.FullName)"
        }
    }
    if ([IO.File]::GetAttributes($PSCommandPath) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The DiskJanitor script must be a regular file.'
    }
    $logDirectory = Get-Item -LiteralPath $logRoot -Force -ErrorAction SilentlyContinue
    if ($logDirectory -and (-not $logDirectory.PSIsContainer -or
            ($logDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw "DiskJanitor log path is not a regular directory: $logRoot"
    }
    if (-not $logDirectory) { $null = [IO.Directory]::CreateDirectory($logRoot) }
    $logPath = Join-Path $logRoot ((Get-Date -Format 'yyyy-MM-dd') + '.log')
    if ([IO.File]::Exists($logPath) -and ([IO.File]::GetAttributes($logPath) -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Log file is a reparse point at $logPath"
    }
    $policyItem = Get-Item -LiteralPath (Join-Path $installRoot 'DiskJanitorSchedule.ps1') -Force
    if ($policyItem.PSIsContainer -or ($policyItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'DiskJanitorSchedule.ps1 must be a regular script file beside the engine.'
    }
    . $policyItem.FullName # functions only: its entry point needs -Dispatch or -Status
    $runScheduledDataDrive = $Scheduled -and -not $TestRoot -and $ScheduledDrive -ne 'System' -and
        ($ScheduledDrive -ne 'Both' -or [IO.File]::Exists((Join-Path $priorityRoot 'data-drive-cleanup.json')))
    if ($Scheduled -and $ScheduledDrive -notin 'System', 'Both') { return }
    if ($DescribeDataDrive -or $PreviewDataDrive) {
        if ($Drive -ne 'Data') {
            $cleanupEngineItem = Get-Item -LiteralPath (Join-Path $installRoot 'CleanupEngine.ps1') -Force
            if ($cleanupEngineItem.PSIsContainer -or ($cleanupEngineItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'CleanupEngine.ps1 must be a regular script file beside the engine.'
            }
            . $cleanupEngineItem.FullName
            Initialize-CleanupNative
            if (-not (Use-DataDriveTarget $Drive)) { throw 'This drive is not connected. Connect it to preview a step.' }
        }
        . (Get-DataDriveModulePath)
        if ($DescribeDataDrive) { New-DataDrivePlan $DescribeDataDrive }
        elseif ($DataDrivePreviewPlan) { Invoke-DataDriveCleanup -Preview -IgnoreTrigger -PlanFile $DataDrivePreviewPlan }
        else { Invoke-DataDriveCleanup -Preview -IgnoreTrigger }
        return
    }
    if ($protocol) {
        $stateRoot = Confirm-PriorityRoot
        $runDirectory = Get-CleanupRunDirectory $stateRoot $Drive
        Update-InterruptedCleanupRuns $runDirectory
        $protocolRecord = if ($ExecutePlan) { Join-Path $runDirectory "$cleanupRunId.json" } else { $null }
        if ($ExecutePlan) {
            $transfer = Read-CleanupTransfer $ExecutePlan $PlanDigest
            if ([string]$transfer.Plan['drive'] -cne $Drive) { throw 'The reviewed preview is for another drive.' }
            Use-IssuedCleanupPlan $stateRoot ([string]$transfer.Plan['planId']) $PlanDigest $Drive
            $null = Assert-CleanupRequest $transfer.Plan $transfer.Request $PlanDigest
            $protocolResult['mode'] = [string]$transfer.Request['mode']
            $protocolResult['planId'] = [string]$transfer.Plan['planId']
        }
        Write-CleanupEvent @{ type = 'phase'; phase = 'inventory'; message = 'Checking eligible files' }
        if ($Drive -ne 'System') {
            if (-not (Use-DataDriveTarget $Drive)) {
                $null = Complete-CleanupResult $protocolResult 'Deferred' 'This drive is not connected. Cleanup is paused and its history is kept.' $protocolRecord
                $protocolFinished = $true
                return
            }
            . (Get-DataDriveModulePath)
            $null = Invoke-DataDrivePlanProtocol $stateRoot
            $protocolFinished = $true
            return
        }
    }
    $before = Free
    Log 'INFO' "$volumeLabel free before: $(Size $before). Force=$Force WhatIf=$WhatIf Scheduled=$Scheduled Manual=$Manual"
    if ($ExecutePlan) { $WhatIf = [switch]$true } # Recompute eligibility read-only before deleting reviewed files.
    $priorityIds = @('installer-temp')
    if (-not $TestRoot -and -not $PreviewFolder) {
        try {
            $priorityIds = @(Read-CleanupPriority)
            $priorityToken = Get-PriorityToken $priorityIds
            if (($ExpectedPriorities -and -not [string]::Equals($ExpectedPriorities, $priorityToken, [StringComparison]::Ordinal)) -or
                ($Manual -and $ExpectedThresholds -and -not $ExpectedPriorities -and -not [string]::Equals($priorityToken, ($defaultPriorityIds -join ','), [StringComparison]::Ordinal))) {
                throw 'Cleanup priorities changed. Preview again from the updated DiskJanitor tab.'
            }
            $settings = Read-ThresholdConfiguration
            if ($settings) {
                $urgentThreshold = [long]$settings.urgentGiB * 1GB
                $threshold = [long]$settings.preventiveGiB * 1GB
                $target = [long]$settings.targetGiB * 1GB
            }
            if ($ExpectedThresholds -and $ExpectedThresholds -ne ('{0}:{1}:{2}' -f
                    ($urgentThreshold / 1GB), ($threshold / 1GB), ($target / 1GB))) {
                throw 'Thresholds changed while starting DiskJanitor. Preview again using the current settings.'
            }
        } catch {
            Log 'ERROR' "Settings rejected. $($_.Exception.Message)"
            Log 'INFO' "$volumeLabel free after run: $(Size (Free))"
            throw
        }
    }
    foreach ($log in @(Get-ChildItem -LiteralPath $logRoot -Filter '*.log' -File -Force)) {
        if ($TestRoot -or $PreviewFolder) { break }
        if ($log.BaseName -notmatch '^\d{4}-\d{2}-\d{2}$' -or
            ($log.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        $logDate = [datetime]::MinValue
        if ([datetime]::TryParseExact($log.BaseName, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::None, [ref]$logDate) -and
            $logDate -lt (Get-Date).Date.AddDays(-29) -and $log.LastWriteTimeUtc -lt $hour) {
            if ($WhatIf) { Log 'WHATIF' "expired log $($log.FullName) | $(Size $log.Length)" }
            else {
                try {
                    $length = $log.Length
                    Remove-Item -LiteralPath $log.FullName
                    Log 'REMOVED' "expired log $($log.FullName) | $(Size $length)"
                } catch { Skip $log.FullName $_.Exception.Message }
            }
        }
    }
    $freeAtGate = Free
    $band = Get-DiskJanitorBand $freeAtGate $urgentThreshold $threshold
    $urgent = $band -ceq 'Urgent'
    # Only forced dry runs and fixture tests ignore the target. Interactive runs use an explicit stop mode.
    $ignoreTarget = $Force -and $freeAtGate -ge $target
    if ($TestRoot) { $ignoreTarget = $true }
    if (-not $Force -and -not $Manual -and $band -ceq 'AboveTrigger') {
        Log 'OK' "$volumeLabel is at or above $(GiB $threshold). Free after: $(Size (Free))."
        Set-ScheduledOutcome 'NoAction' "$volumeLabel is at or above $(GiB $threshold)."
        return
    }
    if (-not $priorityIds.Count -and -not $protocol) {
        Log 'SKIP' 'No cleanup steps are enabled in the saved priorities.'
        if ($WhatIf) { Write-PreviewSummary }
        Log 'INFO' "$volumeLabel free after run: $(Size (Free))"
        Set-ScheduledOutcome 'NoAction' 'No cleanup steps are enabled in the saved priorities.'
        return
    }
    Initialize-DiskJanitorNative
    $deferralLabel = if ($Manual) { 'Manual cleanup' } else { 'Preventive cleanup' }
    $deferral = Get-CleanupDeferral -CheckWork
    if ($deferral) {
        Set-ScheduledOutcome 'Deferred' "$deferralLabel is waiting: $deferral."
        Log 'DEFER' "$deferralLabel | $deferral. Free after check: $(Size (Free))."
        if ($protocol) {
            $null = Complete-CleanupResult $protocolResult 'Deferred' "Manual cleanup is waiting: $deferral." $protocolRecord
            $protocolFinished = $true
        }
        return
    }
    if ($PreviewFolder) {
        $folderPath = ConvertFrom-FolderPath $PreviewFolder
        $stepName = $folderPath
        $stepClock = [Diagnostics.Stopwatch]::StartNew()
        $previewSteps[$stepName] = @{ Count = 0; Bytes = 0L }
        Log 'STEP' $stepName
        try { $approval = Invoke-CustomFolder $folderPath }
        catch { Log 'ERROR' "Folder preview failed. $($_.Exception.Message)"; throw }
        Write-PreviewSummary
        Log 'WHATIF' "Folder approval folder:${approval}:$PreviewFolder"
        return
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    Push-Location -LiteralPath $installRoot
    try {
        if ($TestRoot) { Log 'INFO' "Fixture-only installer test at $TestRoot." }
        elseif ($Manual) { Log 'INFO' "Manual DiskJanitor run started. WhatIf=$WhatIf. Cache cooldowns still apply." }
        elseif ($urgent) { Log 'INFO' "Urgent cleanup started below $(GiB $urgentThreshold)." }
        elseif ($WhatIf -and $Force) { Log 'INFO' 'Forced dry run started. Preventive deferrals are bypassed for preview only.' }
        else { Log 'INFO' 'Preventive cleanup started on AC power after at least 10 minutes of idle time.' }
        $steps = @(Get-OrderedCleanupStep $priorityIds)
        Log 'INFO' ("Cleanup order: {0}" -f (($steps | ForEach-Object { $_.Name }) -join ' > '))
        $cacheState = if ($TestRoot) { @{} } else { Read-CooldownState }
        if ($Force) { Log 'INFO' 'Force ignores cache cooldowns.' }
        $reached = $false
        $budgetHit = $false
        $stepRank = -1
        foreach ($step in $steps) {
            $stepRank++
            $stepName = $step.Name
            if ($protocol) {
                $currentRuleId = $step.Id
                $currentRank = $stepRank
                $stop = Test-CleanupStopRequested
                if ($stop) { if (-not $planIncomplete) { $planIncomplete = $stop }; break }
                Write-CleanupEvent @{ type = 'progress'; phase = 'inventory'; rule = $stepName; eligible = $planEntries.Count; skipped = $planSkips.Count }
            }
            if ($WhatIf) { $previewSteps[$stepName] = @{ Count = 0; Bytes = 0L } }
            # A preview never stops at the target: it lists everything eligible for review.
            if (-not $WhatIf -and $reached -and -not $ignoreTarget) { Skip $stepName "$(GiB $target) target reached"; continue }
            if ($runClock.Elapsed -ge $runBudget) { Skip $stepName 'whole-run budget exhausted'; $budgetHit = $true; break }
            $deferral = Get-CleanupDeferral -CheckWork
            if ($deferral) {
                Log 'DEFER' "$deferralLabel paused before $($step.Name) | $deferral."
                if ($protocol -and -not $planIncomplete) { $planIncomplete = "Paused before $($step.Name): $deferral." }
                break
            }
            $freeNow = Free
            if ($step.LowOnly -and $freeNow -ge $urgentThreshold) { Skip $stepName "requires less than $(GiB $urgentThreshold) free"; continue }
            if ($step.Cache) {
                $cooldown = Get-CooldownDeferral $stepName $cacheState $freeNow
                if ($cooldown) { Skip $stepName $cooldown; continue }
            }
            $stepClock = [Diagnostics.Stopwatch]::StartNew()
            $script:inspectedCount = 0
            $script:reportedBudget = $false
            $prior = $removedCount
            Log 'STEP' $step.Name
            try {
                if ($step.Folder) { Invoke-CustomFolder $step.Folder.Path $step.Folder.Identity }
                else { & $step.Run }
            } catch { Log 'ERROR' "$($step.Name) | $($_.Exception.Message)" }
            finally {
                if ($step.Cache -and -not $WhatIf -and $removedCount -gt $prior) {
                    $cacheState[$stepName] = [DateTimeOffset]::UtcNow.ToString('o')
                    Write-CooldownState $cacheState
                }
            }
            $freeAfter = Free
            Log 'INFO' ("{0} free after {1}: {2}" -f $volumeLabel, $step.Name, (Size $freeAfter))
            $reached = $freeAfter -ge $target
        }
        if ($WhatIf) { Write-PreviewSummary }
        if ($protocol) {
            Complete-SystemProtocol
            $protocolFinished = $true
            return
        }
        # The final reading is separate from earlier ones. If it fails, nothing is claimed about free space,
        # no toast or growth report is based on it, and the check's outcome stays what the run did.
        $after = $null
        try { $after = Free } catch { Log 'WARN' "Final free space unavailable. $($_.Exception.Message)" }
        $finalNote = if ($null -eq $after) { ' Final free space unavailable.' } else { '' }
        if ($null -ne $after) { Log 'INFO' "$volumeLabel free after run: $(Size $after)" }
        if ($deferral) {
            Set-ScheduledOutcome $(if ($removedCount -gt 0) { 'Partial' } else { 'Deferred' }) "$deferralLabel paused: $deferral.$finalNote"
        } elseif ($budgetHit) {
            Set-ScheduledOutcome $(if ($removedCount -gt 0) { 'Partial' } else { 'Failed' }) "The run reached its time limit before every step was checked.$finalNote"
        } elseif ($null -eq $after) {
            Set-ScheduledOutcome $(if ($removedCount -gt 0) { 'Cleaned' } else { 'NoAction' }) "$removedCount item(s) removed.$finalNote"
        } else {
            Set-ScheduledOutcome $(if ($removedCount -gt 0) { 'Cleaned' } else { 'NoAction' }) "$removedCount item(s) removed; $volumeLabel has $(Size $after) free."
        }
        if (-not $TestRoot -and $null -ne $after -and $after -lt $threshold) { Log 'WARN' "$volumeLabel is still below $(GiB $threshold). Investigate the growth manually." }
        if (-not $TestRoot -and -not $WhatIf -and -not $deferral -and $null -ne $after) {
            if ($removedCount -gt 0 -and $after -gt $before) {
                Send-CleanupToast ('DiskJanitor freed {0:N2} GiB; {1} now {2:N2} GiB free' -f (($after - $before) / 1GB), $volumeLabel, ($after / 1GB))
            }
            if ($after -lt $threshold) { Send-CleanupToast "$volumeLabel still low $([char]0x2014) investigate" }
        }
        if (-not $TestRoot -and -not $deferral -and $null -ne $after -and $after -lt $target -and $runClock.Elapsed -lt $runBudget) {
            Write-GrowthReport
        }
    } finally { Pop-Location }
} catch {
    if ($protocol -and -not $protocolFinished) {
        $protocolFinished = $true
        try { $null = Complete-CleanupResult $protocolResult 'Failed' $_.Exception.Message $protocolRecord }
        catch { Write-Error -ErrorAction Continue "Could not record the failed run. $($_.Exception.Message)" }
    }
    throw
} finally {
    try {
        if ($runScheduledDataDrive) {
            $scheduledKey = if ($ScheduledDrive -eq 'Both') { 'Data' } else { $ScheduledDrive }
            try {
                $engineFile = Join-Path $installRoot 'CleanupEngine.ps1'
                if (-not $protocol -and [IO.File]::Exists($engineFile) -and
                    -not ([IO.File]::GetAttributes($engineFile) -band [IO.FileAttributes]::ReparsePoint)) {
                    . $engineFile
                    Initialize-CleanupNative
                }
                if ($scheduledKey -ne 'Data' -and -not (Get-Command Resolve-ExtraDrive -ErrorAction SilentlyContinue)) {
                    throw 'Enrolled drives need CleanupEngine.ps1 beside the engine.'
                }
                if (-not (Use-DataDriveTarget $scheduledKey)) {
                    $dataDriveLabel = $scheduledKey
                    Write-DataDriveOutcome 'Deferred' -Details 'Not connected. Automatic checks are paused and history is kept.'
                } else {
                    . (Get-DataDriveModulePath)
                    if ([IO.File]::Exists($dataDrivePlanPath)) { Invoke-DataDriveCleanup -Preview:$WhatIf }
                    else { Write-DataDriveOutcome 'No items removed' -Details 'No cleanup priorities are configured.' }
                }
            } catch {
                Write-DataDriveOutcome 'Completed with errors' -Details $_.Exception.Message
            }
        }
    } finally {
        if ($entered) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
