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
    $volume = [pscustomobject]@{ Free = $Free; Fail = $false; Clock = [datetime]::UtcNow; Step = [TimeSpan]::Zero }
    return $volume
}

function Invoke-Fixture($Transfer, $Fresh, $Volume, [datetime]$Deadline = [datetime]::MaxValue, [scriptblock]$Delete, [string]$Record) {
    $parameters = @{
        Plan = $Transfer.Plan; Request = $Transfer.Request; Fresh = $Fresh; Deadline = $Deadline
        GetFree = { if ($Volume.Fail) { throw 'fixture volume unavailable' }; $Volume.Free }.GetNewClosure()
        Now = { $Volume.Clock = $Volume.Clock + $Volume.Step; $Volume.Clock }.GetNewClosure()
        Result = (New-CleanupResult 'System' 'Manual' 'Running' $null)
        OnRemoved = { param($Entry) $Volume.Free += [long]$Entry['length'] }.GetNewClosure()
    }
    if ($Delete) { $parameters.Delete = $Delete }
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

    Check 'Replaced, changed, locked, moved or linked files are never deleted' {
        $folder = Join-Path $root 'races'
        $names = 'replaced.tmp','changed.tmp','locked.tmp','moved.tmp','hardlink.tmp','parent\inner.tmp'
        $paths = foreach ($name in $names) { New-Fixture $folder $name }
        $entries = Get-FixtureEntries $paths
        $fresh = ConvertTo-Fresh $entries
        $reviewed = New-ReviewedPlan $entries
        $transfer = Write-Request $reviewed @($entries | ForEach-Object { $_.id })

        [IO.File]::Delete($paths[0]); $null = New-Fixture $folder 'replaced.tmp'
        [IO.File]::WriteAllBytes($paths[1], [byte[]]::new(101)); [IO.File]::SetLastWriteTimeUtc($paths[1], $old)
        $lock = [IO.File]::Open($paths[2], 'Open', 'Read', 'Read')
        [IO.File]::Move($paths[3], (Join-Path $folder 'moved-away.tmp'))
        $linkOutput = cmd.exe /c mklink /H "$(Join-Path $folder 'second-link.tmp')" "$($paths[4])" 2>&1
        Assert-Equal 0 $LASTEXITCODE "hard link fixture ($linkOutput)"
        $parent = [IO.Path]::GetDirectoryName($paths[5])
        [IO.Directory]::Move($parent, "$parent-original")
        $junctionTarget = Join-Path $folder 'elsewhere'
        $null = New-Fixture $junctionTarget 'inner.tmp'
        $junctionOutput = cmd.exe /c mklink /J "$parent" "$junctionTarget" 2>&1
        Assert-Equal 0 $LASTEXITCODE "junction fixture ($junctionOutput)"
        try {
            $result = Invoke-Fixture $transfer $fresh (New-FakeVolume 0)
        } finally { $lock.Dispose() }
        Assert-Equal 0 $result.removedCount 'no replacement may be deleted'
        Assert-Equal 'Partial' $result.status 'skips are reported as a partial selection'
        foreach ($path in @($paths[0], $paths[1], $paths[2], (Join-Path $folder 'moved-away.tmp'), $paths[4], (Join-Path $junctionTarget 'inner.tmp'), (Join-Path "$parent-original" 'inner.tmp'))) {
            Assert-True ([IO.File]::Exists($path)) "fixture survived: $path"
        }
        $reasons = ($result.skippedReasons.Keys | Sort-Object) -join ' / '
        Assert-True ($reasons -match 'replaced') "replacement reason ($reasons)"
        Assert-True ($reasons -match 'changed') "change reason ($reasons)"
        Assert-True ($reasons -match 'exclusive access') "lock reason ($reasons)"
        Assert-True ($reasons -match 'no longer present') "move reason ($reasons)"
        Assert-True ($reasons -match 'hard links') "hard link reason ($reasons)"
        Assert-True ($reasons -match 'path differs|reparse') "junction reason ($reasons)"
        cmd.exe /c rmdir "$parent" | Out-Null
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
