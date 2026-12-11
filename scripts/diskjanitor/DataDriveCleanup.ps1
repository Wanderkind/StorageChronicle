# D: cleanup uses its own per-user plan of approved files and folders.
# DiskJanitor capability: data-drive-editor-v2
# DiskJanitor capability: drive-controls-v3
$dataDriveRoot = 'D:\'
$dataDriveClock = [Diagnostics.Stopwatch]::StartNew()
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
            if (++$count -gt 10000 -or $dataDriveClock.Elapsed -ge $dataDriveBudget) { throw 'Data-drive inventory budget exhausted.' }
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
            if (++$count -gt 10000 -or $dataDriveClock.Elapsed -ge $dataDriveBudget) { throw 'Data-drive inventory budget exhausted.' }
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

function Invoke-DataDriveCleanup([switch]$Preview, [switch]$IgnoreTrigger, [switch]$ManualRun,
        [string]$ExpectedRevision, [string]$PlanFile = $dataDrivePlanPath) {
    $plan = Read-DataDriveJson ([IO.Path]::GetFullPath($PlanFile)) -CheckThresholds -ExpectedRevision $ExpectedRevision
    $thresholds = Get-DataDriveThresholds $plan
    if ($IgnoreTrigger -and -not $plan.groups.Count) {
        Log 'DATA' 'D: preview found 0 candidates totaling 0 bytes (0 MiB).'
        return
    }
    $beforeData = Get-DataDriveFree $dataDriveRoot
    if (-not $IgnoreTrigger -and -not $ManualRun -and $beforeData -ge $thresholds.Trigger) {
        Write-DataDriveOutcome 'OK' $beforeData $beforeData
        return
    }
    if (-not $plan.groups.Count) {
        Write-DataDriveOutcome 'No items removed' $beforeData $beforeData 'No cleanup steps are enabled in the saved priorities.'
        return
    }
    $ignoreTarget = $ManualRun -and $beforeData -ge $thresholds.Target
    $volumeIdentity = ''
    $volumeHandle = Open-DataDrive ([ref]$volumeIdentity)
    try {
        $dataVolumeSerial = [DiskJanitor.Native]::VolumeSerial($volumeHandle)
        if ($volumeIdentity -cne $plan.volumeIdentity) { throw 'D: volume changed since the plan was approved.' }
        if (-not $Preview) {
            $reason = Get-DataDriveDeferral
            if (-not $reason -and -not $ManualRun -and $beforeData -ge $thresholds.Urgent) {
                $reason = Get-PreventivePowerDeferral
            }
            if ($reason) { Write-DataDriveOutcome 'Deferred' $beforeData (Get-DataDriveFree $dataDriveRoot) $reason; return }
        }
        $count = 0
        $bytes = 0L
        $firstFailure = $null
        :groups foreach ($group in $plan.groups) {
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
                    if ($dataDriveClock.Elapsed -ge $dataDriveBudget) {
                        if ($Preview) { Log 'DATA' 'D: preview incomplete | The inventory time limit was reached.'; return }
                        break groups
                    }
                    if (-not $Preview) {
                        $freeNow = Get-DataDriveFree $dataDriveRoot
                        if (-not $ignoreTarget -and $freeNow -ge $thresholds.Target) { break groups }
                        if (-not $ManualRun) {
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
                    }
                    try {
                        $null = Confirm-DataDriveItem $file.Item.FullName
                        $null = Read-DataDriveFile $file.Item $day $file.Identity -Delete:(-not $Preview)
                        $count++
                        $bytes += $file.Item.Length
                        $action = if ($Preview) { 'would remove' } else { 'removed' }
                        Log 'DATA' "D: $action $($file.Item.FullName) | $(Size $file.Item.Length)"
                    } catch {
                        $failure = $_.Exception.GetBaseException()
                        Log 'DATA' "D: skipped | $($failure.Message)"
                        if (-not $firstFailure -and $failure -isnot [IO.FileNotFoundException] -and
                            $failure -isnot [IO.DirectoryNotFoundException]) { $firstFailure = $failure.Message }
                    }
                }
            } catch {
                $failure = $_.Exception.GetBaseException()
                Log 'DATA' "D: skipped group $($group.path) | $($failure.Message)"
                if (-not $firstFailure -and $failure -isnot [IO.FileNotFoundException] -and
                    $failure -isnot [IO.DirectoryNotFoundException]) { $firstFailure = $failure.Message }
            }
            finally { if ($folderHandle) { $folderHandle.Dispose() } }
        }
        $after = Get-DataDriveFree $dataDriveRoot
        if ($Preview) { Log 'DATA' "D: preview found $count candidates totaling $(Size $bytes)." }
        else {
            $outcome = if ($firstFailure) { 'Completed with errors' }
                elseif ($count -gt 0) { 'Cleanup complete' } else { 'No items removed' }
            Log 'DATA' "D: removed $count candidates totaling $(Size $bytes)."
            Write-DataDriveOutcome $outcome $beforeData $after $firstFailure
        }
    } finally { $volumeHandle.Dispose() }
}
