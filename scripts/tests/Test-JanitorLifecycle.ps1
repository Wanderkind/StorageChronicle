#Requires -Version 5.1
<#
Isolated lifecycle tests for the shared DiskJanitor cleanup engine (CleanupEngine.ps1).
Creates disposable fixture files in a new folder under the current user's Temp directory,
uses fake free-space and clock providers, and never reads or writes HKCU, the installed
engine, the user's DiskJanitor settings or scheduled tasks. Only fixture files are deleted.
Exit code = number of failed checks.
#>
[CmdletBinding()]
param([string]$EngineDirectory)

$ErrorActionPreference = 'Stop'
if (-not $EngineDirectory) { $EngineDirectory = Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'diskjanitor' }
$EngineDirectory = [IO.Path]::GetFullPath($EngineDirectory).TrimEnd('\')
$localData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$liveConfig = Join-Path $localData 'DiskJanitor'
$registered = $null
try { $registered = [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor', 'InstallDirectory', $null) } catch { }
foreach ($live in @($liveConfig, $registered)) {
    if ($live -and [string]::Equals([IO.Path]::GetFullPath($live).TrimEnd('\'), $EngineDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to test the installed DiskJanitor engine or live configuration. Use the repository copy.'
    }
}

. (Join-Path $EngineDirectory 'CleanupEngine.ps1')
Initialize-CleanupNative

$root = Join-Path ([IO.Path]::GetTempPath()) ('sc-lifecycle-' + [guid]::NewGuid().ToString('N'))
$state = Join-Path $root 'state'
$null = [IO.Directory]::CreateDirectory($state)
$failures = 0
$old = [datetime]::UtcNow.AddDays(-3)
$cutoff = [datetime]::UtcNow.AddDays(-1).ToFileTimeUtc()

function Check([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        Write-Host "PASS $Name"
    } catch {
        $script:failures++
        Write-Host "FAIL $Name :: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)"
    }
}
function Assert-True($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Assert-Equal($Expected, $Actual, [string]$Message) {
    if ($Expected -ne $Actual) { throw "$Message (expected '$Expected', got '$Actual')" }
}

function New-Fixture([string]$Folder, [string]$Name, [int]$Length = 100) {
    $path = Join-Path $Folder $Name
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllBytes($path, [byte[]]::new($Length))
    [IO.File]::SetCreationTimeUtc($path, $old)
    [IO.File]::SetLastWriteTimeUtc($path, $old)
    return $path
}

# Builds the engine's view of eligible files, as a preview or a fresh recomputation would.
function Get-FixtureEntries([string[]]$Paths, [string]$Rule = 'fixture') {
    $entries = [Collections.Generic.List[object]]::new()
    $i = 0
    foreach ($path in $Paths) {
        $facts = [DiskJanitorPlan.Native]::Inspect($path)
        $parent = [DiskJanitorPlan.Native]::DirectoryIdentity([IO.Path]::GetDirectoryName($path))
        $entries.Add((New-CleanupPlanEntry "e$i" $Rule 'Fixture rule' 0 $path $facts $parent 'fixture'))
        $i++
    }
    return ,$entries
}

function ConvertTo-Fresh($Entries) {
    $fresh = @{}
    foreach ($entry in $Entries) {
        $fresh[(Get-CleanupKey $entry.path)] = [pscustomobject]@{ path = $entry.path; identity = $entry.identity
            length = $entry.length; lastWriteFileTimeUtc = $entry.lastWriteFileTimeUtc; cutoff = $cutoff }
    }
    return $fresh
}

# Serializes and reparses a plan the way an execution reads it back.
function New-ReviewedPlan($Entries, [long]$Target = 1000, [string]$Folder) {
    $plan = New-CleanupPlan 'System' 'fixture-volume' 'C:\' ('1' * 64) ('2' * 64) $true @() $Target 0 $Entries @()
    $directory = Join-Path $root ('transfer-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($directory)
    $digest = Write-CleanupPlanFile $directory $plan $state
    return @{ Directory = $directory; Digest = $digest; PlanId = $plan.planId }
}

function Write-Request($Reviewed, [string[]]$Selected, [string]$Mode = 'AllSelected', $Requested = $null, [long]$Target = 1000) {
    $request = [ordered]@{ schemaVersion = 1; planId = $Reviewed.PlanId; planDigest = $Reviewed.Digest; selected = $Selected
        mode = $Mode; requestedBytes = $Requested; targetBytes = $Target; volumeId = 'fixture-volume' }
    [IO.File]::WriteAllText((Join-Path $Reviewed.Directory 'request.json'), (New-CleanupSerializer).Serialize($request))
    $transfer = Read-CleanupTransfer $Reviewed.Directory $Reviewed.Digest
    $null = Assert-CleanupRequest $transfer.Plan $transfer.Request $transfer.Digest
    return $transfer
}

# A fake volume: free space grows by the length of each deleted fixture file.
function New-FakeVolume([long]$Free) {
    # FailCall/FailMode make one specific read fail: throw, return $null, return an invalid value or return 0.
    $volume = [pscustomobject]@{ Free = $Free; Fail = $false; Clock = [datetime]::UtcNow; Step = [TimeSpan]::Zero; Calls = 0
        FailCall = 0; FailMode = 'throw' }
    return $volume
}

function Invoke-Fixture($Transfer, $Fresh, $Volume, [datetime]$Deadline = [datetime]::MaxValue, [scriptblock]$Delete, [string]$Record,
        [scriptblock]$AfterRemoved = { param($Entry) }, [scriptblock]$Revalidate) {
    $parameters = @{
        Plan = $Transfer.Plan; Request = $Transfer.Request; Fresh = $Fresh; Deadline = $Deadline
        GetFree = {
            $Volume.Calls++
            if ($Volume.Fail) { throw 'fixture volume unavailable' }
            if ($Volume.FailCall -and $Volume.Calls -eq $Volume.FailCall) {
                switch ($Volume.FailMode) { 'throw' { throw 'final probe failed (fixture)' } 'null' { return $null } 'invalid' { return 'not a number' } 'zero' { return 0L } }
            }
            $Volume.Free
        }.GetNewClosure()
        Now = { $Volume.Clock = $Volume.Clock + $Volume.Step; $Volume.Clock }.GetNewClosure()
        Result = (New-CleanupResult 'System' 'Manual' 'Running' $null)
        OnRemoved = { param($Entry) $Volume.Free += [long]$Entry['length']; & $AfterRemoved $Entry }.GetNewClosure()
    }
    if ($Delete) { $parameters.Delete = $Delete }
    if ($Revalidate) { $parameters.Revalidate = $Revalidate }
    if ($Record) { $parameters.RecordPath = $Record }
    $script:cleanupStopReason = $null
    return Invoke-CleanupPlanExecution @parameters
}

try {
    Check 'Preview inspection changes no candidate' {
        $folder = Join-Path $root 'preview'
        $paths = @(New-Fixture $folder 'a.tmp'; New-Fixture $folder 'b.tmp')
        $before = $paths | ForEach-Object { '{0}|{1}|{2}' -f $_, [IO.File]::GetLastWriteTimeUtc($_).Ticks, ([IO.FileInfo]$_).Length }
        $null = New-ReviewedPlan (Get-FixtureEntries $paths)
        foreach ($path in $paths) { $null = [DiskJanitorPlan.Native]::Remove($path, ([DiskJanitorPlan.Native]::Inspect($path)).Identity, [IO.File]::GetLastWriteTimeUtc($path).ToFileTimeUtc(), 100, $cutoff, $false) }
        $after = $paths | ForEach-Object { '{0}|{1}|{2}' -f $_, [IO.File]::GetLastWriteTimeUtc($_).Ticks, ([IO.FileInfo]$_).Length }
        Assert-Equal ($before -join ';') ($after -join ';') 'preview and dry validation must not change candidates'
    }

    Check 'Manual cleanup deletes only the reviewed and selected file' {
        $folder = Join-Path $root 'manual'
        $a = New-Fixture $folder 'A.tmp'
        $b = New-Fixture $folder 'B.tmp'
        $entries = Get-FixtureEntries @($a, $b)
        $reviewed = New-ReviewedPlan $entries
        $c = New-Fixture $folder 'C.tmp'
        $transfer = Write-Request $reviewed @('e0')
        $freshEntries = Get-FixtureEntries @($a, $b, $c)
        $difference = Compare-CleanupPlan $transfer.Plan (ConvertTo-Fresh $freshEntries) @('e0')
        Assert-Equal 1 $difference.New.Count 'a newly eligible file must require review'
        Assert-Equal $c $difference.New[0] 'the new file is reported'

        # Preview again, select only A (B excluded, C not selected) and run.
        $again = New-ReviewedPlan $freshEntries
        $transfer = Write-Request $again @('e0')
        $difference = Compare-CleanupPlan $transfer.Plan (ConvertTo-Fresh $freshEntries) @('e0')
        Assert-Equal 0 ($difference.New.Count + $difference.Changed.Count) 'unchanged review runs'
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $freshEntries) (New-FakeVolume 0)
        Assert-Equal 'SelectionCompleted' $result.status 'all selected removed'
        Assert-True (-not [IO.File]::Exists($a)) 'A must disappear'
        Assert-True ([IO.File]::Exists($b) -and [IO.File]::Exists($c)) 'B and C must remain'
    }

    # Each original guard runs as an independent case on the first selected file X, followed by an
    # unchanged sentinel Z. A stop must keep X (or its replacement) and never attempt Z. (v0.2.1 split
    # the former single multi-error fixture, whose skip-and-continue expectation was the defect.)
    function Invoke-GuardCase([string]$Name, [scriptblock]$Mutate, [scriptblock]$Revalidate, [switch]$DropFromFresh) {
        $folder = Join-Path $root "guard-$Name"
        $x = New-Fixture $folder 'x.tmp'
        $z = New-Fixture $folder 'z.tmp'
        $entries = Get-FixtureEntries @($x, $z)
        $fresh = ConvertTo-Fresh $entries
        if ($DropFromFresh) { $fresh.Remove((Get-CleanupKey $x)) }
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0', 'e1')
        $undo = if ($Mutate) { & $Mutate $x $folder }
        try { $result = Invoke-Fixture $transfer $fresh (New-FakeVolume 0) -Revalidate $Revalidate }
        finally { if ($undo -is [IDisposable]) { $undo.Dispose() } }
        [pscustomobject]@{ Result = $result; X = $x; Z = $z; Folder = $folder }
    }
    function Assert-Blocked($Case, [string]$Code, [string]$Label) {
        Assert-Equal 'ReviewRequired' $Case.Result.status "$Label blocks before any deletion"
        Assert-True ($Case.Result.reviewRequired -eq $true) "$Label requires review"
        Assert-Equal 0 $Case.Result.removedCount "$Label removes nothing"
        Assert-Equal 1 $Case.Result.unattemptedCount "$Label leaves the sentinel unattempted"
        Assert-Equal $Code $Case.Result.offendingEntry['code'] "$Label code"
        Assert-True ([IO.File]::Exists($Case.Z)) "$Label keeps the sentinel"
    }
    $noCheck = { param($Entry, $FreshEntry) $null }

    Check 'Guard: a replaced first file stops the run' {
        $case = Invoke-GuardCase 'replaced' { param($X) [IO.File]::Delete($X); $null = New-Fixture ([IO.Path]::GetDirectoryName($X)) 'x.tmp' } $noCheck
        Assert-Blocked $case 'identity-changed' 'replacement'
        Assert-True ([IO.File]::Exists($case.X)) 'the replacement survives'
    }
    Check 'Guard: a changed first file stops the run' {
        $case = Invoke-GuardCase 'changed' { param($X) [IO.File]::WriteAllBytes($X, [byte[]]::new(101)); [IO.File]::SetLastWriteTimeUtc($X, $old) } $noCheck
        Assert-Blocked $case 'metadata-changed' 'change'
        Assert-True ([IO.File]::Exists($case.X)) 'the changed file survives'
    }
    Check 'Guard: a missing (moved) file stops the run' {
        $case = Invoke-GuardCase 'moved' { param($X, $Folder) [IO.File]::Move($X, (Join-Path $Folder 'moved-away.tmp')) } $noCheck
        Assert-Blocked $case 'missing' 'missing file'
        Assert-True ([IO.File]::Exists((Join-Path $case.Folder 'moved-away.tmp'))) 'the moved file survives'
    }
    Check 'Guard: a new hard link stops the run' {
        $case = Invoke-GuardCase 'hardlink' {
            param($X, $Folder)
            $output = cmd.exe /c mklink /H "$(Join-Path $Folder 'second-link.tmp')" "$X" 2>&1
            Assert-Equal 0 $LASTEXITCODE "hard link fixture ($output)"
        } $noCheck
        Assert-Blocked $case 'location-changed' 'hard link'
        Assert-True ([IO.File]::Exists($case.X)) 'the linked file survives'
    }
    Check 'Guard: a parent folder swapped for a junction stops the run' {
        # The reviewed file sits in a subfolder that is replaced by a junction.
        $folder = Join-Path $root 'guard-junction2'
        $inner = New-Fixture $folder 'parent\inner.tmp'
        $z = New-Fixture $folder 'z.tmp'
        $entries = Get-FixtureEntries @($inner, $z)
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0', 'e1')
        $parent = [IO.Path]::GetDirectoryName($inner)
        [IO.Directory]::Move($parent, "$parent-original")
        $target = Join-Path $folder 'elsewhere'
        $null = New-Fixture $target 'inner.tmp'
        $output = cmd.exe /c mklink /J "$parent" "$target" 2>&1
        Assert-Equal 0 $LASTEXITCODE "junction fixture ($output)"
        try { $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -Revalidate $noCheck }
        finally { cmd.exe /c rmdir "$parent" | Out-Null }
        Assert-Equal 'ReviewRequired' $result.status 'changed folder blocks'
        Assert-Equal 'location-changed' $result.offendingEntry['code'] 'changed folder code'
        Assert-True ([IO.File]::Exists((Join-Path $target 'inner.tmp')) -and [IO.File]::Exists((Join-Path "$parent-original" 'inner.tmp')) -and [IO.File]::Exists($z)) 'all files survive'
    }
    Check 'Guard: a file no longer eligible in the fresh recomputation stops the run' {
        $case = Invoke-GuardCase 'ineligible' $null $noCheck -DropFromFresh
        Assert-Blocked $case 'not-eligible' 'ineligible file'
        Assert-True ([IO.File]::Exists($case.X)) 'the ineligible file survives'
    }
    Check 'Guard: lost rule permission stops the run' {
        $case = Invoke-GuardCase 'permission' $null { param($Entry, $FreshEntry) 'requires less than 8 GiB free' }
        Assert-Blocked $case 'rule-permission' 'rule permission'
    }
    Check 'Guard: a lost volume stops the run' {
        $case = Invoke-GuardCase 'volume' $null { param($Entry, $FreshEntry) @{ Code = 'volume-changed'; Action = 'Stop'; Message = 'the volume changed since the plan was approved' } }
        Assert-Blocked $case 'volume-changed' 'lost volume'
    }
    Check 'Guard: a native check failure between preflight and deletion stops the run' {
        $case = Invoke-GuardCase 'native' $null { param($Entry, $FreshEntry) throw 'simulated native failure' }
        Assert-Blocked $case 'validation-failed' 'native failure'
        $case = Invoke-GuardCase 'native-delete' $null $noCheck
        Assert-True (-not [IO.File]::Exists($case.X)) 'control: an unchanged pair is removed normally'
        $case = Invoke-GuardCase 'unknown' $null { param($Entry, $FreshEntry) 'something unexpected' }
        Assert-Blocked $case 'validation-failed' 'an unrecognized problem'
    }
    Check 'Guard: a locked file and an activity guard are skipped, not stopped' {
        $case = Invoke-GuardCase 'locked' { param($X) [IO.File]::Open($X, 'Open', 'Read', 'Read') } $noCheck
        Assert-Equal 'Partial' $case.Result.status 'a lock is a partial selection'
        Assert-True ($case.Result.reviewRequired -ne $true) 'a lock needs no new review'
        Assert-True ([IO.File]::Exists($case.X)) 'the locked file survives'
        Assert-True (-not [IO.File]::Exists($case.Z)) 'the next file is still removed'
        Assert-True ((($case.Result.skippedReasons.Keys) -join ' ') -match 'in use') 'lock reason'
        $case = Invoke-GuardCase 'activity' $null { param($Entry, $FreshEntry) if ($Entry['id'] -eq 'e0') { 'skipped while setup is running' } }
        Assert-Equal 'Partial' $case.Result.status 'an activity guard is a partial selection'
        Assert-True ([IO.File]::Exists($case.X) -and -not [IO.File]::Exists($case.Z)) 'only the guarded file is kept'
    }

    # v0.2.1 task 2: a reviewed file that changes during execution stops the whole manual operation.
    Check 'ChangedMiddleEntryStopsRemainingSelection' {
        foreach ($mode in 'AllSelected', 'ReachTarget', 'FreeAmount') {
            foreach ($laterGroup in $false, $true) {
                $folder = Join-Path $root "middle-$mode-$laterGroup"
                $paths = @(foreach ($name in 'A.tmp', 'B.tmp', 'C.tmp') { New-Fixture $folder $name })
                $entries = Get-FixtureEntries $paths
                if ($laterGroup) { $entries[2]['rank'] = 1; $entries[2]['ruleId'] = 'fixture-later' }
                $requested = if ($mode -eq 'FreeAmount') { 1000000 } else { $null }
                $transfer = Write-Request (New-ReviewedPlan $entries 1000000) @('e0', 'e1', 'e2') $mode $requested -Target 1000000
                $attempts = [Collections.Generic.List[string]]::new()
                $delete = {
                    param($Entry, $FreshEntry)
                    $attempts.Add($Entry['path'])
                    [DiskJanitorPlan.Native]::Remove($Entry['path'], $Entry['identity'], [long]$Entry['lastWriteFileTimeUtc'], [long]$Entry['length'], [long]$FreshEntry.cutoff, $true)
                }.GetNewClosure()
                $stamp = $old
                $replaceB = {
                    param($Entry)
                    if ($Entry['path'] -ceq $paths[0]) {
                        [IO.File]::Delete($paths[1])
                        [IO.File]::WriteAllBytes($paths[1], [byte[]]::new(100))
                        [IO.File]::SetCreationTimeUtc($paths[1], $stamp)
                        [IO.File]::SetLastWriteTimeUtc($paths[1], $stamp)
                    }
                }.GetNewClosure()
                $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -Delete $delete -AfterRemoved $replaceB
                $label = "$mode, C in a later group: $laterGroup"
                Assert-True (-not [IO.File]::Exists($paths[0])) "A removed ($label)"
                Assert-True ([IO.File]::Exists($paths[1])) "replacement B survives ($label)"
                Assert-True ([IO.File]::Exists($paths[2])) "unchanged C survives ($label)"
                Assert-True (-not $attempts.Contains($paths[2])) "no deletion attempt reaches C ($label)"
                Assert-Equal 'Partial' $result.status "partial after confirmed work ($label)"
                Assert-True ($result.reviewRequired -eq $true) "review required ($label)"
                Assert-Equal 1 $result.removedCount "confirmed removals ($label)"
                Assert-Equal 1 $result.unattemptedCount "C counted as unattempted ($label)"
                Assert-Equal 'e1' $result.offendingEntry['id'] "offending entry ($label)"
                Assert-Equal 'identity-changed' $result.offendingEntry['code'] "structured code ($label)"
            }
        }
    }

    Check 'ChangedMiddleEntryStopsRemainingSelection on the D: data path checks' {
        # The data path uses the same executor with its own per-item check. Point the data root at the
        # fixture's volume and run the same mid-run replacement in all three modes.
        $priorityRoot = Join-Path $root 'data-middle-config'
        $installRoot = Join-Path $root 'data-middle-install'
        function Log { }
        $dataDriveRoot = [IO.Path]::GetPathRoot($root)
        function Test-UnderPath([string]$Path, [string]$Root) { # as in Invoke-DiskJanitor.ps1
            $rootPath = [IO.Path]::GetFullPath($Root).TrimEnd('\')
            $path = [IO.Path]::GetFullPath($Path).TrimEnd('\')
            return $path -eq $rootPath -or $path.StartsWith($rootPath + '\', [StringComparison]::OrdinalIgnoreCase)
        }
        . (Join-Path $EngineDirectory 'DataDriveCleanup.ps1')
        $dataCheck = { param($Entry, $FreshEntry) Get-DataDriveEntryProblem $Entry }
        foreach ($mode in 'AllSelected', 'ReachTarget', 'FreeAmount') {
            $folder = Join-Path $root "data-middle-$mode"
            $paths = @(foreach ($name in 'A.bin', 'B.bin', 'C.bin') { New-Fixture $folder $name })
            $entries = Get-FixtureEntries $paths 'data-fixture'
            $requested = if ($mode -eq 'FreeAmount') { 1000000 } else { $null }
            $transfer = Write-Request (New-ReviewedPlan $entries 1000000) @('e0', 'e1', 'e2') $mode $requested -Target 1000000
            $removeB = { param($Entry) if ($Entry['path'] -ceq $paths[0]) { [IO.File]::Move($paths[1], "$($paths[1]).moved") } }.GetNewClosure()
            $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -AfterRemoved $removeB -Revalidate $dataCheck
            Assert-Equal "Partial" $result.status "data path partial ($mode) $($result.offendingEntry.message)"
            Assert-True ($result.reviewRequired -eq $true) "data path review required ($mode)"
            Assert-Equal 'missing' $result.offendingEntry['code'] "data path code ($mode)"
            Assert-True ([IO.File]::Exists("$($paths[1]).moved") -and [IO.File]::Exists($paths[2])) "data path keeps B and C ($mode)"
        }
        $folder = Join-Path $root 'data-protected'
        $paths = @(New-Fixture $folder 'x.bin'; New-Fixture $folder 'z.bin')
        $entries = Get-FixtureEntries $paths 'data-fixture'
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0', 'e1')
        [IO.File]::SetAttributes($folder, [IO.FileAttributes]::Directory -bor [IO.FileAttributes]::System)
        try { $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -Revalidate $dataCheck }
        finally { [IO.File]::SetAttributes($folder, [IO.FileAttributes]::Directory) }
        Assert-Equal 'ReviewRequired' $result.status 'a folder that became protected blocks'
        Assert-Equal 'location-changed' $result.offendingEntry['code'] 'protected folder code'
        Assert-True ([IO.File]::Exists($paths[0]) -and [IO.File]::Exists($paths[1])) 'nothing deleted'
    }

    # v0.2.1 task 6: a failed final probe never reuses the last pre-deletion reading.
    Check 'FailedFinalProbeDoesNotReusePreviousSample' {
        foreach ($mode in 'throw', 'null', 'invalid', 'zero') {
            $folder = Join-Path $root "final-$mode"
            $paths = @(New-Fixture $folder 'f1.tmp'; New-Fixture $folder 'f2.tmp')
            $entries = Get-FixtureEntries $paths
            $transfer = Write-Request (New-ReviewedPlan $entries) @('e0', 'e1')
            $volume = New-FakeVolume 5000
            $volume.FailCall = 4 # initial, before f1, before f2, final
            $volume.FailMode = $mode
            $record = Join-Path $root "final-$mode.json"
            $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume -Record $record
            Assert-Equal 2 $result.removedCount "confirmed removals kept ($mode)"
            Assert-Equal 200 ([long]$result.removedBytes) "logical bytes kept ($mode)"
            Assert-Equal 5000 ([long]$result.freeBeforeBytes) "initial reading kept ($mode)"
            $saved = [IO.File]::ReadAllText($record)
            if ($mode -eq 'zero') {
                Assert-True ($null -ne $result.freeAfterBytes -and [long]$result.freeAfterBytes -eq 0) 'a legitimate zero reading is kept'
                Assert-True (-not $result.measurementWarning) 'no warning for a real reading'
                Assert-True ($saved -match '"freeAfterBytes":0') "zero serialized ($saved)"
            } else {
                Assert-True ($null -eq $result.freeAfterBytes) "final free space is unknown, not the stale 5100 ($mode, got $($result.freeAfterBytes))"
                Assert-True ($result.measurementWarning -match 'unavailable') "warning recorded ($mode)"
                Assert-True ($saved -match '"freeAfterBytes":null' -and $saved -match 'measurementWarning') "serialized as null with the warning ($mode)"
                Assert-Equal 'SelectionCompleted' $result.status "the selection result is kept, without a measured claim ($mode)"
            }
        }

        # Goal modes cannot claim the goal from a failed final reading.
        $folder = Join-Path $root 'final-goal'
        $paths = @(New-Fixture $folder 'g1.tmp')
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries 100000) @('e0') 'ReachTarget' -Target 100000
        $volume = New-FakeVolume 99950
        $volume.FailCall = 3
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume
        Assert-True ($result.status -notin 'TargetReached', 'GoalUnmet') "no verified or refuted goal from a failed probe ($($result.status))"
        Assert-True ($null -eq $result.freeAfterBytes -and $result.measurementWarning -match 'unknown') 'the goal is reported as unknown'

        # A final failure after cancellation keeps the cancellation.
        $folder = Join-Path $root 'final-cancel'
        $paths = @(New-Fixture $folder 'h1.tmp'; New-Fixture $folder 'h2.tmp')
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0', 'e1')
        $volume = New-FakeVolume 0
        $volume.FailCall = 3 # initial, before h1, final (h2 is never attempted)
        $delete = {
            param($Entry, $FreshEntry)
            $problem = [DiskJanitorPlan.Native]::Remove($Entry['path'], $Entry['identity'], [long]$Entry['lastWriteFileTimeUtc'], [long]$Entry['length'], [long]$FreshEntry.cutoff, $true)
            $script:cleanupStopReason = 'Cancelled by the user.'
            $problem
        }
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume -Delete $delete
        Assert-Equal 'Cancelled' $result.status 'cancellation kept'
        Assert-True ($null -eq $result.freeAfterBytes -and $result.measurementWarning) 'final unknown after cancellation'

        # A null or invalid initial reading is a failure, never zero.
        foreach ($mode in 'null', 'invalid') {
            $folder = Join-Path $root "initial-$mode"
            $paths = @(New-Fixture $folder 'i1.tmp')
            $entries = Get-FixtureEntries $paths
            $transfer = Write-Request (New-ReviewedPlan $entries) @('e0')
            $volume = New-FakeVolume 0
            $volume.FailCall = 1
            $volume.FailMode = $mode
            $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume
            Assert-Equal 'Failed' $result.status "an invalid first reading fails ($mode)"
            Assert-True ([IO.File]::Exists($paths[0])) "nothing deleted ($mode)"
        }
    }

    Check 'Stop modes and free-space edge cases' {
        $folder = Join-Path $root 'modes'
        $paths = foreach ($i in 1..4) { New-Fixture $folder "f$i.tmp" 100 }
        $entries = Get-FixtureEntries $paths
        $ids = @($entries | ForEach-Object { $_.id })

        # Equality at target: nothing to do, the first check stops.
        $transfer = Write-Request (New-ReviewedPlan $entries) $ids 'ReachTarget' -Target 1000
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 1000)
        Assert-Equal 'TargetReached' $result.status 'equal to target stops'
        Assert-Equal 0 $result.removedCount 'nothing deleted at target'

        # One byte short: exactly one file.
        $transfer = Write-Request (New-ReviewedPlan $entries) $ids 'ReachTarget' -Target 1000
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 999)
        Assert-Equal 1 $result.removedCount 'one byte short removes one file'
        Assert-Equal 'TargetReached' $result.status 'target reached after one file'

        # Free a specified amount above the target.
        $paths = foreach ($i in 1..4) { New-Fixture $folder "g$i.tmp" 100 }
        $entries = Get-FixtureEntries $paths
        $ids = @($entries | ForEach-Object { $_.id })
        $transfer = Write-Request (New-ReviewedPlan $entries) $ids 'FreeAmount' 150 -Target 1000
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 5000)
        Assert-Equal 2 $result.removedCount 'free amount stops once measured gain reaches the request'

        # Selection exhausted before the goal: never adds unselected files.
        $paths = foreach ($i in 1..2) { New-Fixture $folder "h$i.tmp" 100 }
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries 100000) @('e0') 'ReachTarget' -Target 100000
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0)
        Assert-Equal 'GoalUnmet' $result.status 'shortfall is explicit'
        Assert-True ([IO.File]::Exists($paths[1])) 'unselected file kept'

        # Free-space measurement failure stops safely before deleting.
        $paths = foreach ($i in 1..2) { New-Fixture $folder "k$i.tmp" 100 }
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries 100000) @('e0','e1') 'ReachTarget' -Target 100000
        $volume = New-FakeVolume 0
        $volume.Fail = $true
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume
        Assert-Equal 'Failed' $result.status 'measurement failure fails'
        Assert-True ([IO.File]::Exists($paths[0]) -and [IO.File]::Exists($paths[1])) 'nothing deleted without a measurement'
    }

    Check 'Cancellation finishes the current file, records it and stops' {
        $folder = Join-Path $root 'cancel'
        $paths = foreach ($i in 1..3) { New-Fixture $folder "c$i.tmp" }
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0','e1','e2')
        $record = Join-Path $root 'cancel-record.json'
        $delete = {
            param($Entry, $FreshEntry)
            $problem = [DiskJanitorPlan.Native]::Remove($Entry['path'], $Entry['identity'], [long]$Entry['lastWriteFileTimeUtc'], [long]$Entry['length'], [long]$FreshEntry.cutoff, $true)
            $script:cleanupStopReason = 'Cancelled by the user.' # the stop arrives while this file is being deleted
            $problem
        }
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -Delete $delete -Record $record
        Assert-Equal 'Cancelled' $result.status 'cancelled'
        Assert-Equal 1 $result.removedCount 'the confirmed deletion is recorded'
        Assert-True (-not [IO.File]::Exists($paths[0]) -and [IO.File]::Exists($paths[1]) -and [IO.File]::Exists($paths[2])) 'stopped before the next file'
        $saved = (New-CleanupSerializer).DeserializeObject([IO.File]::ReadAllText($record))
        Assert-Equal 'Cancelled' $saved['status'] 'the final record agrees'
        Assert-Equal 1 $saved['removedCount'] 'record count agrees'
    }

    Check 'Deadlines after zero and several deletions are partial, never success' {
        $folder = Join-Path $root 'deadline'
        $paths = foreach ($i in 1..4) { New-Fixture $folder "d$i.tmp" }
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0','e1','e2','e3')
        $volume = New-FakeVolume 0
        $volume.Step = [TimeSpan]::FromMinutes(1)
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume -Deadline $volume.Clock.AddMinutes(2.5)
        Assert-Equal 'Partial' $result.status 'deadline is partial'
        Assert-Equal 2 $result.removedCount 'two files before the deadline'
        Assert-True ($result.stopReason -match 'time limit') 'reason names the time limit'

        $transfer = Write-Request (New-ReviewedPlan $entries) @('e2','e3')
        $volume = New-FakeVolume 0
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) $volume -Deadline $volume.Clock.AddMinutes(-1)
        Assert-Equal 'Partial' $result.status 'expired deadline is partial'
        Assert-Equal 0 $result.removedCount 'nothing removed after the deadline'
    }

    Check 'Run records persist before deletion and stale runs become interrupted' {
        $folder = Join-Path $root 'record'
        $paths = @(New-Fixture $folder 'r1.tmp')
        $entries = Get-FixtureEntries $paths
        $transfer = Write-Request (New-ReviewedPlan $entries) @('e0')
        $runs = Get-CleanupRunDirectory $state 'System'
        $record = Join-Path $runs 'fixture.json'
        $seen = @{}
        $delete = {
            param($Entry, $FreshEntry)
            $seen.Status = ((New-CleanupSerializer).DeserializeObject([IO.File]::ReadAllText($record)))['status']
            [DiskJanitorPlan.Native]::Remove($Entry['path'], $Entry['identity'], [long]$Entry['lastWriteFileTimeUtc'], [long]$Entry['length'], [long]$FreshEntry.cutoff, $true)
        }.GetNewClosure()
        $result = Invoke-Fixture $transfer (ConvertTo-Fresh $entries) (New-FakeVolume 0) -Delete $delete -Record $record
        Assert-Equal 'Running' $seen.Status 'in-progress record exists before deletion'
        Assert-Equal 'SelectionCompleted' $result.status 'finished'

        $stale = New-CleanupResult 'System' 'Manual' 'Running' $null
        $stale.removedCount = 3
        Write-CleanupRunRecord (Join-Path $runs 'stale.json') $stale
        Update-InterruptedCleanupRuns $runs
        $saved = (New-CleanupSerializer).DeserializeObject([IO.File]::ReadAllText((Join-Path $runs 'stale.json')))
        Assert-Equal 'Interrupted' $saved['status'] 'stale record is interrupted'
        Assert-True ($saved['stopReason'] -match '3 file') 'last confirmed progress is kept'
    }

    Check 'A manual run stops at the next safe point when StorageChronicle is gone' {
        $owner = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\PING.EXE') -ArgumentList '-n', '3', '127.0.0.1' -WindowStyle Hidden -PassThru
        $script:cleanupStopReason = $null
        $script:cleanupStopHandle = $null
        Initialize-CleanupStop '' $owner.Id
        Assert-True (-not (Test-CleanupStopRequested)) 'no stop while the owner runs'
        $owner.WaitForExit()
        Assert-True ((Test-CleanupStopRequested) -match 'closed') 'the owner is gone'
        $script:cleanupOwnerProcess = $null
        $script:cleanupStopReason = $null
    }

    Check 'Requests and transfers are rejected when unsafe' {
        $folder = Join-Path $root 'requests'
        $paths = @(New-Fixture $folder 'q1.tmp'; New-Fixture $folder 'q2.tmp')
        $entries = Get-FixtureEntries $paths
        $reviewed = New-ReviewedPlan $entries
        foreach ($bad in @(@('e0','e0'), @('e9'), @())) {
            $threw = $false
            try { $null = Write-Request $reviewed $bad } catch { $threw = $true }
            Assert-True $threw "selection $($bad -join ',') is rejected"
        }
        $threw = $false
        try { $null = Write-Request $reviewed @('e0') 'FreeAmount' } catch { $threw = $true }
        Assert-True $threw 'free amount needs a requested amount'

        # Modified plan bytes no longer match the reviewed digest.
        $planPath = Join-Path $reviewed.Directory 'plan.json'
        $text = [IO.File]::ReadAllText($planPath)
        [IO.File]::WriteAllText($planPath, $text.Replace('q1.tmp', 'q3.tmp'))
        $threw = $false
        try { $null = Read-CleanupTransfer $reviewed.Directory $reviewed.Digest } catch { $threw = $_.Exception.Message -match 'modified' }
        Assert-True $threw 'tampered plan is rejected'

        # Issued plans are single use and bound to their digest.
        $fresh = New-ReviewedPlan $entries
        Use-IssuedCleanupPlan $state $fresh.PlanId $fresh.Digest 'System'
        $threw = $false
        try { Use-IssuedCleanupPlan $state $fresh.PlanId $fresh.Digest 'System' } catch { $threw = $true }
        Assert-True $threw 'a used plan cannot run twice'
        $other = New-ReviewedPlan $entries
        $threw = $false
        try { Use-IssuedCleanupPlan $state $other.PlanId ('0' * 64) 'System' } catch { $threw = $true }
        Assert-True $threw 'a different digest is rejected'
        $threw = $false
        try { Use-IssuedCleanupPlan $state ('f' * 32) ('0' * 64) 'System' } catch { $threw = $true }
        Assert-True $threw 'an unknown plan is rejected'
    }

    Check 'Malformed or truncated transfers fail closed' {
        $folder = Join-Path $root 'malformed'
        $entries = Get-FixtureEntries @(New-Fixture $folder 'm1.tmp')
        $reviewed = New-ReviewedPlan $entries
        $planPath = Join-Path $reviewed.Directory 'plan.json'
        $bytes = [IO.File]::ReadAllBytes($planPath)
        [IO.File]::WriteAllBytes($planPath, $bytes[0..($bytes.Length / 2)])
        $threw = $false
        try { $null = Read-CleanupTransfer $reviewed.Directory (Get-CleanupSha256 ([IO.File]::ReadAllBytes($planPath))) } catch { $threw = $true }
        Assert-True $threw 'truncated plan is rejected'
    }
    Check 'Pattern rules match file names only, honor depth and age, and keep the folder' {
        $priorityRoot = Join-Path $root 'pattern-config'
        $installRoot = Join-Path $root 'pattern-install'
        function Log { }
        . (Join-Path $EngineDirectory 'DataDriveCleanup.ps1')
        $folder = Join-Path $root 'pattern'
        $oldFile = New-Fixture $folder 'old.tmp'
        $deep = New-Fixture $folder 'sub\deep.TMP'
        $deeper = New-Fixture $folder 'sub\sub2\deeper.tmp'
        $text = New-Fixture $folder 'keep.txt'
        $recent = Join-Path $folder 'recent.tmp'
        [IO.File]::WriteAllBytes($recent, [byte[]]::new(10))
        $pattern = [pscustomobject]@{ name = '*.tmp'; recurse = $true; maxDepth = 1; olderThanDays = 2 }
        $found = @(Get-DataPatternFiles $pattern ([IO.DirectoryInfo]::new($folder)) | ForEach-Object { $_.Item.FullName } | Sort-Object)
        Assert-Equal (@($deep, $oldFile | Sort-Object) -join '|') ($found -join '|') 'depth, age and name filters'
        Assert-True ([IO.Directory]::Exists($folder)) 'the selected folder is kept'
        $shallow = @(Get-DataPatternFiles ([pscustomobject]@{ name = '*.tmp'; recurse = $false; maxDepth = 0; olderThanDays = 1 }) ([IO.DirectoryInfo]::new($folder)))
        Assert-Equal 1 $shallow.Count 'without subfolders only the top level is searched'
        Assert-True ($shallow[0].Cutoff -lt [datetime]::UtcNow.AddHours(-23)) 'age cutoff is at least one day'
        foreach ($bad in @(
            [pscustomobject]@{ name = 'sub\*.tmp'; recurse = $false; maxDepth = 0; olderThanDays = 2 },
            [pscustomobject]@{ name = '*.[tT]mp'; recurse = $false; maxDepth = 0; olderThanDays = 2 },
            [pscustomobject]@{ name = '*.tmp'; recurse = $true; maxDepth = 0; olderThanDays = 2 },
            [pscustomobject]@{ name = '*.tmp'; recurse = $false; maxDepth = 0; olderThanDays = 0 })) {
            $threw = $false
            try { Test-DataPattern $bad } catch { $threw = $true }
            Assert-True $threw "invalid pattern rejected: $($bad.name) depth $($bad.maxDepth) age $($bad.olderThanDays)"
        }
        Assert-True ([IO.File]::Exists($deeper) -and [IO.File]::Exists($text) -and [IO.File]::Exists($recent)) 'matching never deletes'
    }

    Check 'D: inventory time limit stops inventory instead of completing it' {
        $priorityRoot = Join-Path $root 'deadline-config'
        $installRoot = Join-Path $root 'deadline-install'
        function Log { }
        . (Join-Path $EngineDirectory 'DataDriveCleanup.ps1')
        function Get-DataDriveElapsed { [TimeSpan]::FromMinutes(4) } # past the 3-minute limit
        $folder = Join-Path $root 'deadline-folder'
        $null = New-Fixture $folder 'a.bin'
        $threw = $false
        try { $null = @(Get-DataDriveFiles ([IO.DirectoryInfo]::new($folder))) } catch { $threw = $_.Exception.Message -match 'budget exhausted' }
        Assert-True $threw 'inventory reports the time limit'
        $threw = $false
        try { $null = @(Get-DataPatternFiles ([pscustomobject]@{ name = '*'; recurse = $false; maxDepth = 0; olderThanDays = 1 }) ([IO.DirectoryInfo]::new($folder))) }
        catch { $threw = $_.Exception.Message -match 'budget exhausted' }
        Assert-True $threw 'pattern inventory reports the time limit'
    }
    Check 'A drive that moved letters keeps identity-checked files and pauses folder rules' {
        $priorityRoot = Join-Path $root 'remap-config'
        $installRoot = Join-Path $root 'remap-install'
        $logged = [Collections.Generic.List[string]]::new()
        function Log($Level, $Message) { $logged.Add($Message) }
        $dataDriveRoot = 'F:\'
        . (Join-Path $EngineDirectory 'DataDriveCleanup.ps1')
        $plan = '{"version":4,"root":"E:\\","groups":[' +
            '{"path":"E:\\a.iso","kind":"exact","folderIdentity":null,"files":[{"path":"E:\\a.iso","identity":"' + ('b' * 40) + '","written":1,"length":1}]},' +
            '{"path":"E:\\Logs","kind":"pattern","folderIdentity":"' + ('c' * 64) + '","files":[],"pattern":{"name":"*.log","recurse":false,"maxDepth":0,"olderThanDays":3}},' +
            '{"path":"E:\\Old","kind":"exact","folderIdentity":"' + ('d' * 64) + '","files":[]}]}'
        $parsed = ConvertFrom-Json $plan
        ConvertTo-CurrentDataRoot $parsed
        Assert-Equal 'F:\a.iso' $parsed.groups[0].path 'single file remapped'
        Assert-Equal 'F:\a.iso' $parsed.groups[0].files[0].path 'its approval remapped'
        Assert-Equal ('b' * 40) $parsed.groups[0].files[0].identity 'identity still required'
        Assert-True ($parsed.groups[1].PSObject.Properties['moved'] -and $parsed.groups[2].PSObject.Properties['moved']) 'folder and pattern rules paused'
        Assert-Equal 'E:\Logs' $parsed.groups[1].path 'paused rules keep their reviewed path'
        Assert-True (($logged -join ' ') -match 'moved from E:') 'the move is logged'
    }
} finally {
    if ([IO.Directory]::Exists($root)) {
        Get-ChildItem -LiteralPath $root -Recurse -Force -Attributes ReparsePoint -ErrorAction SilentlyContinue |
            ForEach-Object { cmd.exe /c rmdir "$($_.FullName)" | Out-Null }
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Lifecycle checks failed: $failures"
exit $failures
