# D: cleanup uses its own per-user plan of approved files and folders.
# DiskJanitor capability: data-drive-editor-v2
# DiskJanitor capability: drive-controls-v3
# DiskJanitor capability: cleanup-plan-v1
$dataDriveRoot = 'D:\'
$dataDriveClock = [Diagnostics.Stopwatch]::StartNew()
$dataThresholds = $null
$dataDriveBudget = [TimeSpan]::FromMinutes(3)
$dataDrivePlanPath = Join-Path $priorityRoot 'data-drive-cleanup.json'
$lichessName = '\Alichess_db_standard_rated_[0-9]{4}-(?:0[1-9]|1[0-2])\.pgn(?:\.zst)?\z'
$unsafeDataAttributes = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::System -bor [IO.FileAttributes]::Offline

function Confirm-DataDriveItem([string]$Path) {
    if ($Path -notmatch '\AD:\\[^\x00-\x1f:*?"<>|/]+\z' -or
        $Path -cne [IO.Path]::GetFullPath($Path).TrimEnd('\') -or
        $Path.Substring(3) -match '^(?:\$Recycle\.Bin|System Volume Information|Windows|Program Files(?: \(x86\))?|ProgramData)(?:\\|$)' -or
        (Test-UnderPath $Path $installRoot) -or (Test-UnderPath $Path $priorityRoot)) {
        throw "Invalid or protected data-drive path: $Path"
    }
    for ($itemPath = $Path; $itemPath -and $itemPath -ne $dataDriveRoot; $itemPath = [IO.Path]::GetDirectoryName($itemPath)) {
        if ([IO.File]::GetAttributes($itemPath) -band $unsafeDataAttributes) { throw "Protected or redirected path: $itemPath" }
    }
    Get-Item -LiteralPath $Path -Force
}

function Open-DataDrive([ref]$Identity) {
    $drive = [IO.DriveInfo]::new($dataDriveRoot)
    if ($dataDriveRoot -eq $systemRoot -or $drive.DriveType -ne 'Fixed' -or -not $drive.IsReady -or
        $drive.DriveFormat -ne 'NTFS') { throw 'D: must be an available fixed NTFS volume separate from the system drive.' }
    Initialize-DiskJanitorNative
    $data = [DiskJanitor.Native]::HoldDataVolume($dataDriveRoot, $Identity)
    try {
        $systemIdentity = ''
        $system = [DiskJanitor.Native]::HoldDataVolume($systemRoot, [ref]$systemIdentity)
        try {
            if ([DiskJanitor.Native]::VolumeSerial($system) -ceq [DiskJanitor.Native]::VolumeSerial($data)) {
                throw 'D: resolves to the system volume or has a conflicting volume serial.'
            }
        } finally { $system.Dispose() }
        return $data
    } catch { $data.Dispose(); throw }
}

function Get-DataDriveFree([string]$VolumeRoot) {
    return [IO.DriveInfo]::new($VolumeRoot).AvailableFreeSpace
}

# Tests replace this function to simulate the time limit without waiting.
function Get-DataDriveElapsed { $dataDriveClock.Elapsed }

function Get-DataDriveDeferral {
    return Busy $preventiveWorkNames $preventiveWorkCommand '^(dotnet|javaw?|node)$'
}

function Read-DataDriveJson([string]$Path, [switch]$CheckThresholds, [string]$ExpectedRevision) {
    for ($parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($Path)); $parent; $parent = $parent.Parent) {
        if (-not $parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe settings directory: $parent" }
    }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band $unsafeDataAttributes) -or $item.Length -gt 4MB) {
        throw 'Expected a regular data-drive settings file of at most 4 MiB.'
    }
    $payload = [IO.File]::ReadAllBytes($item.FullName)
    if ($payload.Length -gt 4MB) { throw 'The D: cleanup plan exceeds 4 MiB.' }
    if ($ExpectedRevision) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $revision = [BitConverter]::ToString($sha.ComputeHash($payload)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($revision -ne $ExpectedRevision) { throw 'The saved D: settings changed. Preview again before running cleanup.' }
    }
    $reader = [IO.StreamReader]::new([IO.MemoryStream]::new($payload))
    try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $plan = ConvertFrom-Json -InputObject $json
    if ($CheckThresholds) {
        # Windows PowerShell accepts repeated properties and some non-JSON number formats.
        $thresholds = @{}
        $tokens = [regex]::Matches($json, '"(?:\\.|[^"\\])*"(?<property>[ \t\r\n]*:)?')
        $number = [regex]::new('\G[ \t\r\n]*(?<number>[1-9][0-9]*)[ \t\r\n]*(?=[,}])')
        foreach ($token in $tokens) {
            if (-not $token.Groups['property'].Success) { continue }
            $key = $token.Value.Substring(1, $token.Groups['property'].Index - $token.Index - 2)
            if ($key.Contains('\')) { throw 'Escaped property names are unsupported in a D: cleanup plan.' }
            if ($key -in 'version','triggerGiB','targetGiB','preventiveTriggerGiB') {
                $parsed = $plan.PSObject.Properties[$key].Value
                $literal = $number.Match($json, $token.Index + $token.Length).Groups['number'].Value
                if ($thresholds.ContainsKey($key) -or $parsed -isnot [int] -or
                    $literal -cne $parsed.ToString([Globalization.CultureInfo]::InvariantCulture)) {
                    throw 'The D: cleanup plan version and thresholds must each appear once as positive whole numbers.'
                }
                $thresholds.Add($key, $true)
            }
        }
        if (-not $thresholds.ContainsKey('version') -or ($plan.version -eq 2 -and $thresholds.Count -ne 3) -or
            ($plan.version -eq 3 -and $thresholds.Count -ne 4)) {
            throw 'The D: cleanup plan must contain its version and both configured thresholds.'
        }
    }
    return $plan
}

function Get-DataDriveThresholds($Plan) {
    if ($Plan.version -isnot [int] -or $Plan.version -notin 1,2,3 -or $Plan.groups -isnot [array]) {
        throw 'Invalid D: cleanup plan.'
    }
    if ($Plan.groups.Count -and $Plan.volumeIdentity -cnotmatch '\A[0-9a-f]{64}\z') {
        throw 'D: cleanup plan is missing its volume approval.'
    }
    if ($Plan.version -eq 1) { return @{ Urgent = 8GB; Trigger = 8GB; Target = 20GB } }
    $preventive = if ($Plan.version -eq 3) { $Plan.preventiveTriggerGiB } else { $Plan.triggerGiB }
    if ($Plan.triggerGiB -isnot [int] -or $Plan.targetGiB -isnot [int] -or
        $preventive -isnot [int] -or $Plan.triggerGiB -le 0 -or $preventive -lt $Plan.triggerGiB -or $Plan.targetGiB -le $preventive) {
        throw 'D: cleanup needs positive whole GiB thresholds ordered urgent, preventive, and target.'
    }
    return @{ Urgent = [long]$Plan.triggerGiB * 1GB; Trigger = [long]$preventive * 1GB; Target = [long]$Plan.targetGiB * 1GB }
}

function Get-DataDriveFiles([IO.FileSystemInfo]$Root) {
    if ($Root -is [IO.FileInfo]) { return $Root }
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push($Root)
    $count = 0
    while ($pending.Count) {
        foreach ($item in $pending.Pop().EnumerateFileSystemInfos()) {
            if (++$count -gt 10000 -or (Get-DataDriveElapsed) -ge $dataDriveBudget) { throw 'Data-drive inventory budget exhausted.' }
            if ($item.Attributes -band $unsafeDataAttributes) { throw "Protected or redirected item: $($item.FullName)" }
            if ($item -is [IO.DirectoryInfo]) { $pending.Push($item) }
            else { $item }
        }
    }
}

function Read-DataDriveFile([IO.FileInfo]$Item, [datetime]$Cutoff, [string]$ExpectedIdentity, [switch]$Delete) {
    $identity = ''
    $problem = [DiskJanitor.Native]::CheckDataFile($Item.FullName, $Cutoff.ToFileTimeUtc(),
        $Item.LastWriteTimeUtc.ToFileTimeUtc(), $Item.Length, $Delete.IsPresent, $dataVolumeSerial, $ExpectedIdentity, [ref]$identity)
    if ($problem) { throw "$($Item.FullName) | $problem" }
    return $identity
}

function New-DataDrivePlan([string]$SourceFile) {
    $source = Read-DataDriveJson ([IO.Path]::GetFullPath($SourceFile))
    $volumeIdentity = ''
    $volumeHandle = Open-DataDrive ([ref]$volumeIdentity)
    try {
        $dataVolumeSerial = [DiskJanitor.Native]::VolumeSerial($volumeHandle)
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $groups = @(foreach ($group in $source.groups) {
            if ($group.path -isnot [string] -or $group.kind -cnotin @('exact', 'lichess') -or -not $seen.Add($group.path)) {
                throw 'Expected unique explicit path groups of kind exact or lichess.'
            }
            $item = Confirm-DataDriveItem $group.path
            $folderIdentity = $null
            $folderHandle = $null
            if ($item -is [IO.DirectoryInfo]) {
                $folderIdentity = ''
                $folderHandle = [DiskJanitor.Native]::HoldDirectory($item.FullName, [ref]$folderIdentity)
            }
            try {
                if ($group.kind -eq 'lichess' -and (-not $folderHandle -or $item.Name -cne 'lichess-database')) {
                    throw 'Automatic monthly downloads require the selected lichess-database folder.'
                }
                $files = @(if ($group.kind -eq 'exact') {
                    foreach ($file in @(Get-DataDriveFiles $item | Sort-Object FullName)) {
                        if ($file.Name -eq 'lock' -or $file.Name -like '*.lock') { throw "Lock file in approved group: $($file.FullName)" }
                        $fileIdentity = Read-DataDriveFile $file ([datetime]::MaxValue)
                        @{ path=$file.FullName; identity=$fileIdentity; written=$file.LastWriteTimeUtc.ToFileTimeUtc(); length=$file.Length }
                    }
                })
                @{ path=$item.FullName; kind=$group.kind; folderIdentity=$folderIdentity; files=$files }
            } finally { if ($folderHandle) { $folderHandle.Dispose() } }
        })
        if (-not $groups.Count) { throw 'Provide at least one explicit data-drive group.' }
        return ConvertTo-Json -Depth 7 -InputObject @{ version=1; volumeIdentity=$volumeIdentity; groups=$groups }
    } finally { $volumeHandle.Dispose() }
}

function Get-DataDriveGroupFiles($Group, [IO.FileSystemInfo]$Item) {
    if ($Group.kind -ceq 'lichess') {
        if ($Item -isnot [IO.DirectoryInfo] -or $Item.Name -cne 'lichess-database') { throw 'Invalid Lichess rule folder.' }
        $count = 0
        foreach ($file in $Item.EnumerateFiles()) {
            if (++$count -gt 10000 -or (Get-DataDriveElapsed) -ge $dataDriveBudget) { throw 'Data-drive inventory budget exhausted.' }
            if ($file.Name -cmatch $lichessName -and -not ($file.Attributes -band $unsafeDataAttributes)) {
                try {
                    $fileIdentity = Read-DataDriveFile $file $day
                    [pscustomobject]@{ Item=$file; Identity=$fileIdentity }
                } catch { Log 'DATA' "D: skipped | $($_.Exception.Message)" }
            }
        }
        return
    }
    if ($Group.kind -cne 'exact') { throw 'Unknown data-drive group kind.' }
    $approved = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $Group.files) {
        if ($file.path -isnot [string] -or -not (Test-UnderPath $file.path $Item.FullName) -or
            $file.identity -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Invalid saved data-drive approval.' }
        $approved.Add($file.path, $file)
    }
    foreach ($file in @(Get-DataDriveFiles $Item | Sort-Object FullName)) {
        if (-not $approved.ContainsKey($file.FullName)) { throw "New file in approved group: $($file.FullName)" }
        $previous = $approved[$file.FullName]
        if ($previous.length -ne $file.Length -or $previous.written -ne $file.LastWriteTimeUtc.ToFileTimeUtc()) {
            throw "Changed file in approved group: $($file.FullName)"
        }
        $null = Read-DataDriveFile $file $day $previous.identity
        [pscustomobject]@{ Item=$file; Identity=$previous.identity }
    }
}

function Add-DataPlanEntry([IO.FileInfo]$Item, $Group, [int]$Rank) {
    if ($planEntries.Count -ge $cleanupMaxEntries) {
        if (-not $script:planIncomplete) { $script:planIncomplete = "The preview reached the $cleanupMaxEntries-file review limit." }
        return
    }
    $facts = [DiskJanitorPlan.Native]::Inspect($Item.FullName)
    $parent = [DiskJanitorPlan.Native]::DirectoryIdentity($Item.DirectoryName)
    if ($facts.Directory -or $facts.Written -ge $day.ToFileTimeUtc() -or $facts.Created -ge $day.ToFileTimeUtc()) {
        throw "$($Item.FullName) | changed while previewing"
    }
    $key = Get-CleanupKey $Item.FullName
    if ($planKeys.ContainsKey($key)) { return } # The earliest approved group owns a file.
    $rule = 'data:' + (Get-CleanupSha256 ([Text.UTF8Encoding]::new($false).GetBytes(([string]$Group.path).ToUpperInvariant()))).Substring(0, 16)
    $label = if ($Group.kind -ceq 'lichess') { "$($Group.path) (monthly downloads)" } else { [string]$Group.path }
    $reason = if ($Group.kind -ceq 'lichess') { 'matches the approved monthly download name and is older than 24 hours' }
        else { 'approved file, unchanged since approval and older than 24 hours' }
    $planEntries.Add((New-CleanupPlanEntry ('e' + $planEntries.Count) $rule $label $Rank $Item.FullName $facts $parent $reason))
    $planKeys[$key] = $true
    $planCutoffs[$key] = $day.ToFileTimeUtc()
}

function Invoke-DataDriveCleanup([switch]$Preview, [switch]$IgnoreTrigger, [switch]$CollectPlan,
        [string]$ExpectedRevision, [string]$PlanFile = $dataDrivePlanPath) {
    $plan = Read-DataDriveJson ([IO.Path]::GetFullPath($PlanFile)) -CheckThresholds -ExpectedRevision $ExpectedRevision
    $thresholds = Get-DataDriveThresholds $plan
    $script:dataThresholds = $thresholds
    $script:dataVolumeIdentity = $plan.volumeIdentity
    if ($IgnoreTrigger -and -not $plan.groups.Count) {
        Log 'DATA' 'D: preview found 0 candidates totaling 0 bytes (0 MiB).'
        return
    }
    $beforeData = Get-DataDriveFree $dataDriveRoot
    if (-not $IgnoreTrigger -and $beforeData -ge $thresholds.Trigger) {
        Write-DataDriveOutcome 'OK' $beforeData $beforeData
        return
    }
    if (-not $plan.groups.Count) {
        Write-DataDriveOutcome 'No items removed' $beforeData $beforeData 'No cleanup steps are enabled in the saved priorities.'
        return
    }
    $volumeIdentity = ''
    $volumeHandle = Open-DataDrive ([ref]$volumeIdentity)
    try {
        $dataVolumeSerial = [DiskJanitor.Native]::VolumeSerial($volumeHandle)
        if ($volumeIdentity -cne $plan.volumeIdentity) { throw 'D: volume changed since the plan was approved.' }
        if (-not $Preview) {
            $reason = Get-DataDriveDeferral
            if (-not $reason -and $beforeData -ge $thresholds.Urgent) {
                $reason = Get-PreventivePowerDeferral
            }
            if ($reason) { Write-DataDriveOutcome 'Deferred' $beforeData (Get-DataDriveFree $dataDriveRoot) $reason; return }
        }
        $count = 0
        $bytes = 0L
        $firstFailure = $null
        $deadlineHit = $false
        $groupIndex = -1
        :groups foreach ($group in $plan.groups) {
            $groupIndex++
            $folderHandle = $null
            try {
                if ($group.path -isnot [string]) { throw 'Invalid saved D: group path.' }
                $root = Confirm-DataDriveItem $group.path
                if ($root -is [IO.DirectoryInfo]) {
                    $id = ''
                    $folderHandle = [DiskJanitor.Native]::HoldDirectory($root.FullName, [ref]$id)
                    if ($id -cne $group.folderIdentity) { throw 'Folder changed since approval.' }
                } elseif ($group.folderIdentity) { throw 'Approved directory was replaced by a file.' }
                $files = @(Get-DataDriveGroupFiles $group $root)
                foreach ($file in $files) {
                    if ((Get-DataDriveElapsed) -ge $dataDriveBudget) {
                        # A time limit is never a plain success: previews become incomplete and runs partial.
                        if ($Preview) {
                            Log 'DATA' 'D: preview incomplete | The inventory time limit was reached.'
                            if (-not $script:planIncomplete) { $script:planIncomplete = 'The D: inventory reached its 3-minute time limit.' }
                        }
                        $deadlineHit = $true
                        break groups
                    }
                    if (-not $Preview) {
                        $freeNow = Get-DataDriveFree $dataDriveRoot
                        if ($freeNow -ge $thresholds.Target) { break groups }
                        if ($count -eq 0 -and $freeNow -ge $thresholds.Trigger) {
                            Write-DataDriveOutcome 'OK' $beforeData $freeNow
                            return
                        }
                        if ($freeNow -ge $thresholds.Urgent) {
                            $reason = Get-PreventivePowerDeferral
                            if ($reason) {
                                Write-DataDriveOutcome 'Deferred' $beforeData $freeNow $reason
                                return
                            }
                        }
                    }
                    try {
                        $null = Confirm-DataDriveItem $file.Item.FullName
                        $null = Read-DataDriveFile $file.Item $day $file.Identity -Delete:(-not $Preview)
                        if ($CollectPlan) { Add-DataPlanEntry $file.Item $group $groupIndex }
                        $count++
                        $bytes += $file.Item.Length
                        $action = if ($Preview) { 'would remove' } else { 'removed' }
                        Log 'DATA' "D: $action $($file.Item.FullName) | $(Size $file.Item.Length)"
                    } catch {
                        $failure = $_.Exception.GetBaseException()
                        Log 'DATA' "D: skipped | $($failure.Message)"
                        if ($CollectPlan -and $planSkips.Count -lt $cleanupMaxSkips) { $planSkips.Add([ordered]@{ path = $file.Item.FullName; reason = $failure.Message }) }
                        if (-not $firstFailure -and $failure -isnot [IO.FileNotFoundException] -and
                            $failure -isnot [IO.DirectoryNotFoundException]) { $firstFailure = $failure.Message }
                    }
                }
            } catch {
                $failure = $_.Exception.GetBaseException()
                Log 'DATA' "D: skipped group $($group.path) | $($failure.Message)"
                if ($CollectPlan -and $planSkips.Count -lt $cleanupMaxSkips) { $planSkips.Add([ordered]@{ path = [string]$group.path; reason = $failure.Message }) }
                if ($failure.Message -match 'budget exhausted' -and -not $script:planIncomplete) {
                    $script:planIncomplete = 'The D: inventory reached its time or file-count limit.'
                }
                if (-not $firstFailure -and $failure -isnot [IO.FileNotFoundException] -and
                    $failure -isnot [IO.DirectoryNotFoundException]) { $firstFailure = $failure.Message }
            }
            finally { if ($folderHandle) { $folderHandle.Dispose() } }
        }
        $after = Get-DataDriveFree $dataDriveRoot
        if ($Preview) { Log 'DATA' "D: preview found $count candidates totaling $(Size $bytes)." }
        else {
            $outcome = if ($deadlineHit) { 'Partial' } elseif ($firstFailure) { 'Completed with errors' }
                elseif ($count -gt 0) { 'Cleanup complete' } else { 'No items removed' }
            $details = if ($deadlineHit) { "Stopped at the 3-minute time limit before every approved file was checked. $firstFailure".Trim() } else { $firstFailure }
            Log 'DATA' "D: removed $count candidates totaling $(Size $bytes)."
            Write-DataDriveOutcome $outcome $beforeData $after $details
        }
    } finally { $volumeHandle.Dispose() }
}

# Reviewed-plan preview and execution for D:. The read-only inventory above is the engine's own
# eligibility check; execution deletes only selected reviewed files it still finds eligible.
function Invoke-DataDrivePlanProtocol([string]$StateRoot) {
    $planItem = Get-Item -LiteralPath $dataDrivePlanPath -Force -ErrorAction SilentlyContinue
    if ($planItem) {
        if ($planItem.PSIsContainer -or ($planItem.Attributes -band $unsafeDataAttributes)) { throw 'Expected a regular D: cleanup plan.' }
        $savedBytes = [IO.File]::ReadAllBytes($planItem.FullName)
        $revision = Get-CleanupSha256 $savedBytes
        Invoke-DataDriveCleanup -Preview -IgnoreTrigger -CollectPlan -ExpectedRevision $revision.ToUpperInvariant()
        $target = [long]$dataThresholds.Target
    } else {
        $revision = Get-CleanupSha256 ([Text.Encoding]::UTF8.GetBytes('no-data-drive-plan'))
        $target = 20GB
    }
    $volumeId = [DiskJanitorPlan.Native]::VolumeId($dataDriveRoot)
    $free = Get-DataDriveFree $dataDriveRoot
    $protocolResult['volumeId'] = $volumeId
    $protocolResult['freeBeforeBytes'] = $free
    $protocolResult['freeAfterBytes'] = $free
    if ($PlanDirectory) {
        $warnings = @(if ($planIncomplete) { $planIncomplete })
        $plan = New-CleanupPlan 'Data' $volumeId $dataDriveRoot $revision $revision (-not $planIncomplete) $warnings $target $free $planEntries $planSkips
        $null = Write-CleanupPlanFile $PlanDirectory $plan $StateRoot
        $protocolResult['planId'] = $plan.planId
        $protocolResult['selectedCount'] = $plan.entryCount
        $protocolResult['selectedBytes'] = $plan.totalBytes
        $status = if ($planIncomplete) { 'PreviewIncomplete' } else { 'PreviewComplete' }
        return Complete-CleanupResult $protocolResult $status $planIncomplete $null
    }
    if ([string]$transfer.Plan['volumeId'] -cne $volumeId) { throw 'D: changed since the preview. Preview again.' }
    if ([string]$transfer.Plan['settingsRevision'] -cne $revision) { throw 'The saved D: settings changed since the preview. Preview again.' }
    if ([long]$transfer.Plan['targetBytes'] -ne $target) { throw 'The D: target changed since the preview. Preview again.' }
    if ($planIncomplete) {
        return Complete-CleanupResult $protocolResult 'ReviewRequired' "Could not recheck every reviewed location: $planIncomplete" $protocolRecord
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
        return Complete-CleanupResult $protocolResult 'ReviewRequired' $reason $protocolRecord
    }
    $volumeIdentity = ''
    $volumeHandle = Open-DataDrive ([ref]$volumeIdentity)
    try {
        if ($volumeIdentity -cne $dataVolumeIdentity) { throw 'D: volume changed since the plan was approved.' }
        Write-CleanupEvent @{ type = 'phase'; phase = 'execute'; message = 'Removing reviewed files' }
        $gate = {
            param($RuleId)
            $reason = Get-DataDriveDeferral
            if ($reason) { return @{ Stop = $true; Reason = "Manual cleanup paused: $reason." } }
        }
        $revalidate = {
            param($Entry, $FreshEntry)
            try { $null = Confirm-DataDriveItem $Entry['path']; $null } catch { $_.Exception.GetBaseException().Message }
        }
        $onRemoved = { param($Entry) Log 'DATA' "D: removed $($Entry['path']) | $(Size ([long]$Entry['length']))" }
        $result = Invoke-CleanupPlanExecution -Plan $transfer.Plan -Request $transfer.Request -Fresh $fresh `
            -GetFree { Get-DataDriveFree $dataDriveRoot } -Now { [datetime]::UtcNow } -Deadline ([datetime]::UtcNow + $dataDriveBudget) `
            -Result $protocolResult -GroupGate $gate -Revalidate $revalidate -OnRemoved $onRemoved -RecordPath $protocolRecord
    } finally { $volumeHandle.Dispose() }
    Write-DataDriveOutcome ([string]$result.status) $result.freeBeforeBytes $result.freeAfterBytes ([string]$result.stopReason)
    return $result
}
