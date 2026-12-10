# D: emergency cleanup uses a per-user plan and never uses the system-drive cleanup allowlist.
$dataDriveRoot = 'D:\'
$dataDriveTrigger = 8GB
$dataDriveTarget = 20GB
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

function Read-DataDriveJson([string]$Path) {
    for ($parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($Path)); $parent; $parent = $parent.Parent) {
        if (-not $parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe settings directory: $parent" }
    }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band $unsafeDataAttributes) -or $item.Length -gt 4MB) {
        throw 'Expected a regular data-drive settings file of at most 4 MiB.'
    }
    return ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($item.FullName))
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

function Invoke-DataDriveCleanup([switch]$Preview, [switch]$IgnoreTrigger) {
    $beforeData = Get-DataDriveFree $dataDriveRoot
    if (-not $IgnoreTrigger -and $beforeData -ge $dataDriveTrigger) {
        Log 'DATA' "D: has $(Size $beforeData) free, above the 8 GiB emergency trigger."
        return
    }
    $plan = Read-DataDriveJson $dataDrivePlanPath
    if ($plan.version -ne 1 -or $plan.volumeIdentity -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Invalid D: cleanup plan.' }
    $volumeIdentity = ''
    $volumeHandle = Open-DataDrive ([ref]$volumeIdentity)
    try {
        $dataVolumeSerial = [DiskJanitor.Native]::VolumeSerial($volumeHandle)
        if ($volumeIdentity -cne $plan.volumeIdentity) { throw 'D: volume changed since the plan was approved.' }
        if (-not $Preview) {
            $reason = Get-DataDriveDeferral
            if ($reason) { Log 'DATA' "D: deferred | $reason"; return }
        }
        $count = 0
        $bytes = 0L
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
                    if ($dataDriveClock.Elapsed -ge $dataDriveBudget -or (-not $Preview -and (Get-DataDriveFree $dataDriveRoot) -ge $dataDriveTarget)) {
                        break groups
                    }
                    if (-not $Preview -and $count -eq 0 -and (Get-DataDriveFree $dataDriveRoot) -ge $dataDriveTrigger) {
                        Log 'DATA' 'D: recovered above the emergency trigger before cleanup.'
                        break groups
                    }
                    try {
                        $null = Confirm-DataDriveItem $file.Item.FullName
                        $null = Read-DataDriveFile $file.Item $day $file.Identity -Delete:(-not $Preview)
                        $count++
                        $bytes += $file.Item.Length
                        $action = if ($Preview) { 'would remove' } else { 'removed' }
                        Log 'DATA' "D: $action $($file.Item.FullName) | $(Size $file.Item.Length)"
                    } catch { Log 'DATA' "D: skipped | $($_.Exception.Message)" }
                }
            } catch { Log 'DATA' "D: skipped group $($group.path) | $($_.Exception.Message)" }
            finally { if ($folderHandle) { $folderHandle.Dispose() } }
        }
        $after = Get-DataDriveFree $dataDriveRoot
        if ($Preview) { Log 'DATA' "D: preview found $count candidates totaling $(Size $bytes)." }
        else { Log 'DATA' "D: removed $count candidates totaling $(Size $bytes). Free after: $(Size $after)." }
    } finally { $volumeHandle.Dispose() }
}
