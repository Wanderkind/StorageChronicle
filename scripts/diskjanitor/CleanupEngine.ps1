# Shared DiskJanitor cleanup engine: reviewed plans, verified-handle deletion, stop modes,
# cooperative cancellation and structured run records. Dot-source from a DiskJanitor entry point.
# This file never decides eligibility. Callers recompute eligibility with their own rules and
# pass only the fresh, engine-computed entries here. A plan or request alone never authorizes a path.
# DiskJanitor capability: cleanup-plan-v1
# DiskJanitor engine version: 2.1.0

$cleanupEngineVersion = '2.1.0'
$cleanupSchemaVersion = 1
$cleanupEventPrefix = '@@DJ1 '
$cleanupMaxEntries = 50000
$cleanupMaxSkips = 2000
$cleanupRunId = [guid]::NewGuid().ToString('N')
$cleanupStopHandle = $null
$cleanupOwnerProcess = $null
$cleanupStopReason = $null

function Initialize-CleanupNative {
    if ('DiskJanitorPlan.Native' -as [type]) { return }
    Add-Type -AssemblyName System.Web.Extensions
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskJanitorPlan {
    public sealed class FileFacts {
        public string Identity;
        public long Written;
        public long Created;
        public long Length;
        public long Allocated;
        public uint Attributes;
        public uint Links;
        public bool Directory;
    }

    public static class Native {
        [StructLayout(LayoutKind.Sequential)]
        struct Info {
            public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder name, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte delete, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeInformation(string root, StringBuilder label, uint labelSize, out uint serial,
            out uint maximumComponent, out uint flags, StringBuilder fileSystem, uint fileSystemSize);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetCompressedFileSize(string name, out uint high);

        const uint ReadAttributes = 0x80;
        const uint DeleteAndReadAttributes = 0x10080;
        const uint OpenReparsePointAndDirectory = 0x02200000;
        const uint Unsafe = 0x1405; // read-only, system, reparse point, offline

        static long Combine(uint high, uint low) { return ((long)high << 32) | low; }
        static string Failure() { return new Win32Exception(Marshal.GetLastWin32Error()).Message; }

        static string Identity(Info info) {
            return info.Volume.ToString("x8") + info.IndexHigh.ToString("x8") + info.IndexLow.ToString("x8") +
                info.CreatedHigh.ToString("x8") + info.CreatedLow.ToString("x8");
        }

        static bool MatchesPath(SafeFileHandle handle, string path) {
            var finalPath = new StringBuilder(32768);
            uint count = GetFinalPathNameByHandle(handle, finalPath, (uint)finalPath.Capacity, 0);
            return count != 0 && count < finalPath.Capacity &&
                String.Equals(finalPath.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase);
        }

        // Read-only inspection with full sharing; never changes the file.
        public static FileFacts Inspect(string path) {
            using (var handle = CreateFile(@"\\?\" + path, ReadAttributes, 7, IntPtr.Zero, 3, OpenReparsePointAndDirectory, IntPtr.Zero)) {
                if (handle.IsInvalid) throw new IOException("cannot inspect item: " + Failure());
                if (!MatchesPath(handle, path)) throw new IOException("opened path differs from the candidate");
                Info info;
                if (!GetFileInformationByHandle(handle, out info)) throw new IOException("cannot verify item: " + Failure());
                if (info.IndexHigh == 0 && info.IndexLow == 0) throw new IOException("file system does not provide file identity");
                var facts = new FileFacts();
                facts.Identity = Identity(info);
                facts.Written = Combine(info.WrittenHigh, info.WrittenLow);
                facts.Created = Combine(info.CreatedHigh, info.CreatedLow);
                facts.Length = Combine(info.SizeHigh, info.SizeLow);
                facts.Attributes = info.Attributes;
                facts.Links = info.Links;
                facts.Directory = (info.Attributes & 16) != 0;
                uint high;
                uint low = GetCompressedFileSize(@"\\?\" + path, out high);
                facts.Allocated = (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) ? -1 : Combine(high, low);
                return facts;
            }
        }

        public static string DirectoryIdentity(string path) {
            FileFacts facts = Inspect(path);
            if (!facts.Directory || (facts.Attributes & Unsafe) != 0) throw new IOException("cannot verify regular folder");
            return facts.Identity;
        }

        // Opens the reviewed file exclusively, verifies it is exactly the reviewed file and, when
        // requested, deletes it through the same handle. Returns null on success, otherwise a reason.
        public static string Remove(string path, string identity, long written, long length, long cutoff, bool delete) {
            using (var handle = CreateFile(@"\\?\" + path, DeleteAndReadAttributes, 0, IntPtr.Zero, 3, OpenReparsePointAndDirectory, IntPtr.Zero)) {
                if (handle.IsInvalid) {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2 || error == 3) return "no longer present";
                    if (error == 32 || error == 33) return "in use by another program";
                    return "exclusive access failed: " + new Win32Exception(error).Message;
                }
                if (!MatchesPath(handle, path)) return "opened path differs from the reviewed file";
                Info info;
                if (!GetFileInformationByHandle(handle, out info)) return "cannot verify item: " + Failure();
                if ((info.Attributes & Unsafe) != 0) return "read-only, system, offline or reparse item";
                if ((info.Attributes & 16) != 0) return "item is now a folder";
                if (info.Links != 1) return "file has multiple hard links";
                if (!String.Equals(Identity(info), identity, StringComparison.Ordinal)) return "file replaced since review";
                if (Combine(info.WrittenHigh, info.WrittenLow) != written || Combine(info.SizeHigh, info.SizeLow) != length)
                    return "file changed since review";
                if (written >= cutoff || Combine(info.CreatedHigh, info.CreatedLow) >= cutoff) return "newer than the applicable age limit";
                if (!delete) return null;
                byte mark = 1;
                if (!SetFileInformationByHandle(handle, 4, ref mark, 1)) return "cannot remove item: " + Failure();
                return null;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathNamesForVolumeName(string volume, char[] names, uint size, out uint length);

        // The current drive-letter mount of a volume identity, or null when it is not connected.
        public static string MountFor(string volumeId) {
            string guidPath = volumeId.Split('|')[0];
            var buffer = new char[1024];
            uint length;
            if (!GetVolumePathNamesForVolumeName(guidPath, buffer, (uint)buffer.Length, out length)) return null;
            foreach (string path in new string(buffer, 0, (int)length).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)) {
                if (path.Length == 3 && path[1] == ':' && path[2] == '\\') {
                    try { if (VolumeId(path) == volumeId) return path.ToUpperInvariant(); } catch (IOException) { }
                    return null;
                }
            }
            return null;
        }

        public static string VolumeId(string root) {
            var name = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPoint(root, name, (uint)name.Capacity))
                throw new IOException("cannot resolve volume identity: " + Failure());
            uint serial, maximum, flags;
            var fileSystem = new StringBuilder(64);
            if (!GetVolumeInformation(root, null, 0, out serial, out maximum, out flags, fileSystem, (uint)fileSystem.Capacity))
                throw new IOException("cannot read volume information: " + Failure());
            return name.ToString() + "|" + serial.ToString("x8") + "|" + fileSystem.ToString();
        }
    }
}
'@
}

function New-CleanupSerializer {
    $serializer = [Web.Script.Serialization.JavaScriptSerializer]::new()
    $serializer.MaxJsonLength = [int]::MaxValue
    $serializer.RecursionLimit = 16
    return $serializer
}

function Get-CleanupSha256([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-CleanupUtcText([datetime]$Time) { $Time.ToUniversalTime().ToString('o', [Globalization.CultureInfo]::InvariantCulture) }

# PowerShell wraps pipeline values in PSObjects, which the serializer cannot write. Unwrap
# small event and record graphs before serializing. Plans are built from raw .NET values.
function ConvertTo-CleanupPlain($Value) {
    if ($null -eq $Value) { return $null }
    $Value = $Value.psobject.BaseObject
    if ($Value -is [string] -or $Value -is [ValueType]) { return $Value }
    if ($Value -is [Collections.IDictionary]) {
        $plain = [ordered]@{}
        foreach ($key in @($Value.Keys)) { $plain[[string]$key] = ConvertTo-CleanupPlain $Value[$key] }
        return $plain
    }
    if ($Value -is [Collections.IEnumerable]) {
        $items = [Collections.Generic.List[object]]::new()
        foreach ($item in $Value) { $items.Add((ConvertTo-CleanupPlain $item)) }
        return ,$items.ToArray()
    }
    return [string]$Value
}

function Write-CleanupEvent([hashtable]$Event) {
    $Event['v'] = 1
    $Event['run'] = $script:cleanupRunId
    $line = $cleanupEventPrefix + (New-CleanupSerializer).Serialize((ConvertTo-CleanupPlain $Event))
    [Console]::Out.WriteLine($line)
    [Console]::Out.Flush()
}

function Initialize-CleanupStop([string]$StopEvent, [int]$OwnerPid) {
    if ($StopEvent) {
        if ($StopEvent -cnotmatch '\ALocal\\StorageChronicle-Stop-[0-9a-f]{32}\z') { throw 'Invalid cleanup stop signal name.' }
        $script:cleanupStopHandle = [Threading.EventWaitHandle]::OpenExisting($StopEvent)
    }
    if ($OwnerPid -gt 0) {
        # Holding the process object keeps its handle, so a reused process ID cannot impersonate the owner.
        $script:cleanupOwnerProcess = [Diagnostics.Process]::GetProcessById($OwnerPid)
    }
}

function Test-CleanupStopRequested {
    if ($script:cleanupStopReason) { return $script:cleanupStopReason }
    if ($script:cleanupStopHandle -and $script:cleanupStopHandle.WaitOne(0)) { $script:cleanupStopReason = 'Cancelled by the user.' }
    elseif ($script:cleanupOwnerProcess) {
        $script:cleanupOwnerProcess.Refresh()
        if ($script:cleanupOwnerProcess.HasExited) { $script:cleanupStopReason = 'StorageChronicle closed before the run finished.' }
    }
    return $script:cleanupStopReason
}

# --- Plans -------------------------------------------------------------------------------------

function Confirm-CleanupTransferDirectory([string]$Path) {
    if (-not $Path -or -not [IO.Path]::IsPathRooted($Path)) { throw 'The cleanup transfer folder must be an absolute path.' }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    for ($directory = [IO.DirectoryInfo]::new($full); $directory; $directory = $directory.Parent) {
        if (-not $directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "The cleanup transfer folder is missing or redirected at $($directory.FullName)."
        }
    }
    return $full
}

function New-CleanupPlanEntry([string]$Id, [string]$RuleId, [string]$RuleLabel, [int]$Rank, [string]$Path,
        $Facts, [string]$ParentIdentity, [string]$Reason) {
    $allocated = if ($Facts.Allocated -ge 0) { $Facts.Allocated } else { $null }
    [ordered]@{
        id = $Id; ruleId = $RuleId; ruleLabel = $RuleLabel; rank = $Rank; path = $Path; identity = $Facts.Identity
        parentIdentity = $ParentIdentity; length = $Facts.Length; lastWriteFileTimeUtc = $Facts.Written
        allocatedBytes = $allocated; reason = $Reason
    }
}

function New-CleanupPlan([string]$Drive, [string]$VolumeId, [string]$DisplayRoot, [string]$SettingsRevision,
        [string]$PrioritiesRevision, [bool]$Complete, [string[]]$Warnings, [long]$TargetBytes, [long]$FreeBytes,
        [Collections.IList]$Entries, [Collections.IList]$Skipped) {
    $total = 0L
    foreach ($entry in $Entries) { $total += [long]$entry.length }
    [ordered]@{
        schemaVersion = $cleanupSchemaVersion; engineVersionText = $cleanupEngineVersion
        planId = [guid]::NewGuid().ToString('N'); createdUtc = (Get-CleanupUtcText ([datetime]::UtcNow))
        drive = $Drive; volumeId = $VolumeId; displayRoot = $DisplayRoot
        settingsRevision = $SettingsRevision; prioritiesRevision = $PrioritiesRevision
        complete = $Complete; warnings = @($Warnings); targetBytes = $TargetBytes; freeBytes = $FreeBytes
        entryCount = $Entries.Count; totalBytes = $total; entries = @($Entries); skipped = @($Skipped)
    }
}

function Write-CleanupPlanFile([string]$Directory, $Plan, [string]$StateRoot) {
    $Directory = Confirm-CleanupTransferDirectory $Directory
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes((New-CleanupSerializer).Serialize($Plan))
    $path = Join-Path $Directory 'plan.json'
    $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    $digest = Get-CleanupSha256 $bytes
    Register-IssuedCleanupPlan $StateRoot $Plan.planId $digest $Plan.drive
    Write-CleanupEvent @{ type = 'plan'; planId = $Plan.planId; digest = $digest }
    return $digest
}

function Get-IssuedPlanDirectory([string]$StateRoot) {
    $directory = Join-Path $StateRoot 'plans'
    $item = Get-Item -LiteralPath $directory -Force -ErrorAction SilentlyContinue
    if ($item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw 'The issued-plan folder is not a regular folder.'
    }
    if (-not $item) { $null = [IO.Directory]::CreateDirectory($directory) }
    return $directory
}

function Register-IssuedCleanupPlan([string]$StateRoot, [string]$PlanId, [string]$Digest, [string]$Drive) {
    $directory = Get-IssuedPlanDirectory $StateRoot
    foreach ($old in @(Get-ChildItem -LiteralPath $directory -Filter '*.issued' -File -Force -ErrorAction SilentlyContinue)) {
        if ($old.LastWriteTimeUtc -lt [datetime]::UtcNow.AddDays(-1)) { Remove-Item -LiteralPath $old.FullName -Force -ErrorAction SilentlyContinue }
    }
    [IO.File]::WriteAllText((Join-Path $directory "$PlanId.issued"), "$Digest|$Drive")
}

# A plan is executable once, only if this engine issued it within the last day with this exact digest.
function Use-IssuedCleanupPlan([string]$StateRoot, [string]$PlanId, [string]$Digest, [string]$Drive) {
    if ($PlanId -cnotmatch '\A[0-9a-f]{32}\z') { throw 'Invalid preview ID.' }
    $path = Join-Path (Get-IssuedPlanDirectory $StateRoot) "$PlanId.issued"
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if (-not $item -or $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $item.LastWriteTimeUtc -lt [datetime]::UtcNow.AddDays(-1)) {
        throw 'This preview was not issued by the installed engine, was already used, or has expired. Preview again.'
    }
    $text = [IO.File]::ReadAllText($path)
    Remove-Item -LiteralPath $path -Force
    if ($text -cne "$Digest|$Drive") { throw 'The reviewed preview does not match the one this engine issued. Preview again.' }
}

function Read-CleanupTransfer([string]$Directory, [string]$Digest) {
    $Directory = Confirm-CleanupTransferDirectory $Directory
    if ($Digest -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Invalid preview digest.' }
    $read = {
        param($Name, $Max)
        $path = Join-Path $Directory $Name
        $item = Get-Item -LiteralPath $path -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -gt $Max) {
            throw "Expected a regular $Name of at most $Max bytes."
        }
        ,[IO.File]::ReadAllBytes($path)
    }
    $planBytes = & $read 'plan.json' 67108864
    $requestBytes = & $read 'request.json' 1048576
    if ((Get-CleanupSha256 $planBytes) -cne $Digest) { throw 'The reviewed preview was modified. Preview again.' }
    $serializer = New-CleanupSerializer
    $plan = $serializer.DeserializeObject([Text.UTF8Encoding]::new($false, $true).GetString($planBytes))
    $request = $serializer.DeserializeObject([Text.UTF8Encoding]::new($false, $true).GetString($requestBytes))
    if ($plan -isnot [Collections.Generic.Dictionary[string,object]] -or $request -isnot [Collections.Generic.Dictionary[string,object]]) {
        throw 'The cleanup preview or request is not a JSON object.'
    }
    return @{ Plan = $plan; Request = $request; Digest = $Digest }
}

function Test-CleanupInteger($Value) { $Value -is [int] -or $Value -is [long] }

# Mirrors CleanupPlanValidator.ValidateRequest in StorageChronicle.Core.
function Assert-CleanupRequest($Plan, $Request, [string]$Digest) {
    $fail = { param($Message) throw "Cleanup request rejected: $Message" }
    if ($Plan['schemaVersion'] -ne $cleanupSchemaVersion) { & $fail 'unsupported preview version.' }
    if ($Plan['complete'] -ne $true) { & $fail 'the preview was incomplete.' }
    if ($Request['schemaVersion'] -ne 1) { & $fail 'unsupported request version.' }
    if ([string]$Request['planId'] -cne [string]$Plan['planId']) { & $fail 'the request belongs to another preview.' }
    if ([string]$Request['planDigest'] -cne $Digest) { & $fail 'the digest does not match.' }
    if ([string]$Request['volumeId'] -cne [string]$Plan['volumeId']) { & $fail 'the drive changed.' }
    if (-not (Test-CleanupInteger $Request['targetBytes']) -or [long]$Request['targetBytes'] -ne [long]$Plan['targetBytes']) { & $fail 'the target changed.' }
    $entries = @($Plan['entries'])
    if ($entries.Count -gt $cleanupMaxEntries -or $entries.Count -ne $Plan['entryCount']) { & $fail 'inconsistent entry count.' }
    $known = @{}
    $total = 0L
    foreach ($entry in $entries) {
        $id = [string]$entry['id']
        if (-not $id -or $known.ContainsKey($id)) { & $fail 'duplicate or missing entry ID.' }
        foreach ($field in 'ruleId','path','identity','length','lastWriteFileTimeUtc','rank') {
            if ($null -eq $entry[$field]) { & $fail "an entry is missing $field." }
        }
        if ([string]$entry['identity'] -cnotmatch '\A[0-9a-f]{40}\z') { & $fail 'invalid file identity.' }
        if ([string]$entry['path'] -cnotmatch '\A[A-Za-z]:\\[^\x00-\x1f:*?"<>|/]+\z') { & $fail 'invalid path.' }
        $known[$id] = $entry
        $total += [long]$entry['length']
    }
    if (-not (Test-CleanupInteger $Plan['totalBytes']) -or $total -ne [long]$Plan['totalBytes']) { & $fail 'inconsistent totals.' }
    $selected = @($Request['selected'])
    if ($selected.Count -lt 1) { & $fail 'nothing selected.' }
    $seen = @{}
    foreach ($id in $selected) {
        if ($id -isnot [string] -or $seen.ContainsKey($id)) { & $fail 'duplicate selection.' }
        if (-not $known.ContainsKey($id)) { & $fail 'unknown selection.' }
        $seen[$id] = $true
    }
    $mode = [string]$Request['mode']
    if ($mode -cnotin @('ReachTarget', 'FreeAmount', 'AllSelected')) { & $fail 'unknown mode.' }
    $requested = $Request['requestedBytes']
    if ($mode -ceq 'FreeAmount') {
        if (-not (Test-CleanupInteger $requested) -or [long]$requested -le 0) { & $fail 'enter a positive amount to free.' }
    } elseif ($null -ne $requested) { & $fail 'only FreeAmount takes a requested amount.' }
    return $known
}

function Get-CleanupKey([string]$Path) { $Path.ToUpperInvariant() }

# Returns new eligible files, changed selected files and missing selected files.
function Compare-CleanupPlan($Plan, [hashtable]$Fresh, [string[]]$Selected) {
    $reviewed = @{}
    foreach ($entry in @($Plan['entries'])) { $reviewed[(Get-CleanupKey $entry['path'])] = $entry }
    $selectedSet = @{}
    foreach ($id in $Selected) { $selectedSet[$id] = $true }
    $new = [Collections.Generic.List[string]]::new()
    foreach ($key in $Fresh.Keys) { if (-not $reviewed.ContainsKey($key)) { $new.Add($Fresh[$key].path) } }
    $changed = [Collections.Generic.List[string]]::new()
    $missing = [Collections.Generic.List[string]]::new()
    foreach ($entry in @($Plan['entries'])) {
        if (-not $selectedSet.ContainsKey([string]$entry['id'])) { continue }
        $now = $Fresh[(Get-CleanupKey $entry['path'])]
        if (-not $now) { $missing.Add([string]$entry['path']); continue }
        if ([string]$now.identity -cne [string]$entry['identity'] -or [long]$now.length -ne [long]$entry['length'] -or
            [long]$now.lastWriteFileTimeUtc -ne [long]$entry['lastWriteFileTimeUtc']) { $changed.Add([string]$entry['path']) }
    }
    return @{ New = $new; Changed = $changed; Missing = $missing }
}

# Mirrors CleanupPolicy.Evaluate in StorageChronicle.Core.
function Test-CleanupGoalReached([string]$Mode, [long]$StartFree, [long]$CurrentFree, [long]$Target, $Requested) {
    switch -CaseSensitive ($Mode) {
        'ReachTarget' { return $CurrentFree -ge $Target }
        'FreeAmount' { return $CurrentFree -gt $StartFree -and ($CurrentFree - $StartFree) -ge [long]$Requested }
        default { return $false }
    }
}

# --- Run records -------------------------------------------------------------------------------

function Get-CleanupRunDirectory([string]$StateRoot, [string]$Drive) {
    if ($Drive -cnotmatch '\A[A-Za-z0-9:-]{1,80}\z') { throw 'Invalid drive name for run history.' }
    $runs = Join-Path $StateRoot 'runs'
    $directory = Join-Path $runs ($Drive.Replace(':', '-'))
    foreach ($part in @($StateRoot, $runs, $directory)) {
        $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
            throw 'The run history folder is redirected.'
        }
    }
    $null = [IO.Directory]::CreateDirectory($directory)
    return $directory
}

function Write-CleanupRunRecord([string]$Path, $Result) {
    $Result['lastUpdateUtc'] = Get-CleanupUtcText ([datetime]::UtcNow)
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes((New-CleanupSerializer).Serialize((ConvertTo-CleanupPlain $Result)))
    $temporary = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $Path) }
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}

# Call only while holding the DiskJanitor mutex: any record still Running belongs to a run that died.
function Update-InterruptedCleanupRuns([string]$Directory) {
    $serializer = New-CleanupSerializer
    foreach ($file in @(Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File -Force -ErrorAction SilentlyContinue)) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint -or $file.Length -gt 262144) { continue }
        try {
            $record = $serializer.DeserializeObject([IO.File]::ReadAllText($file.FullName))
            if ($record['status'] -ceq 'Running') {
                $record['status'] = 'Interrupted'
                $record['stopReason'] = "Interrupted before the run finished. Last confirmed progress: $($record['removedCount']) file(s) removed. Deletion is never resumed automatically."
                $record['finishedUtc'] = $record['lastUpdateUtc']
                Write-CleanupRunRecord $file.FullName $record
            }
        } catch { continue }
    }
    $old = @(Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File -Force -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 100)
    foreach ($file in $old) { Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue }
}

function New-CleanupResult([string]$Drive, [string]$Source, [string]$Status, [string]$Reason) {
    $process = [Diagnostics.Process]::GetCurrentProcess()
    [ordered]@{
        schemaVersion = 1; runId = $script:cleanupRunId; planId = $null; drive = $Drive; volumeId = $null; source = $Source
        mode = $null; status = $Status; stopReason = $Reason; selectedCount = 0; selectedBytes = 0L; removedCount = 0
        removedBytes = 0L; skippedCount = 0; freeBeforeBytes = $null; freeAfterBytes = $null
        startedUtc = (Get-CleanupUtcText ([datetime]::UtcNow)); finishedUtc = $null; skippedReasons = @{}; errors = @()
        ownerProcessId = $process.Id; ownerStartUtc = (Get-CleanupUtcText $process.StartTime); lastUpdateUtc = $null
        reviewRequired = $false; offendingEntry = $null; unattemptedCount = $null
        lastObservedFreeBytes = $null; measurementWarning = $null
    }
}

function Complete-CleanupResult($Result, [string]$Status, [string]$Reason, [string]$RecordPath) {
    $Result['status'] = $Status
    if ($Reason) { $Result['stopReason'] = $Reason }
    if ($Status -ceq 'ReviewRequired') { $Result['reviewRequired'] = $true }
    $Result['finishedUtc'] = Get-CleanupUtcText ([datetime]::UtcNow)
    if ($RecordPath) { Write-CleanupRunRecord $RecordPath $Result }
    Write-CleanupEvent @{ type = 'result'; result = $Result }
    return $Result
}

# --- Execution ---------------------------------------------------------------------------------

# Test-only pause point. Set only by Invoke-DiskJanitor -FixtureProfile, which confines a run to a
# disposable dj-fixture-* folder. When <fixture>\hooks\pause-after-removals exists, the engine writes
# removed-<n> after each confirmed removal and waits up to 30 seconds for continue-<n>, so a harness
# can change a later reviewed file at a deterministic moment. It never changes any file itself.
$cleanupFixtureHooks = $null
$cleanupFixtureRemovals = 0
function Wait-CleanupFixtureBarrier {
    if (-not $script:cleanupFixtureHooks -or -not [IO.File]::Exists((Join-Path $script:cleanupFixtureHooks 'pause-after-removals'))) { return }
    $script:cleanupFixtureRemovals++
    [IO.File]::WriteAllText((Join-Path $script:cleanupFixtureHooks "removed-$script:cleanupFixtureRemovals"), '')
    $release = Join-Path $script:cleanupFixtureHooks "continue-$script:cleanupFixtureRemovals"
    $deadline = [datetime]::UtcNow.AddSeconds(30)
    while (-not [IO.File]::Exists($release) -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
}

# Reads free space as whole bytes. An empty, non-numeric or negative reading is a failure and never
# becomes zero through a PowerShell conversion; a legitimate zero reading is kept.
function Read-CleanupFree([scriptblock]$GetFree) {
    $value = @(& $GetFree) | Select-Object -Last 1
    if ($null -eq $value) { throw 'the reading was empty' }
    if (-not ($value -is [long] -or $value -is [int] -or $value -is [uint32] -or $value -is [uint64] -or $value -is [double] -or $value -is [decimal])) {
        throw 'the reading was not a number'
    }
    $bytes = [long]$value
    if ($bytes -lt 0) { throw 'the reading was negative' }
    return $bytes
}

<#
Classifies a revalidation or deletion problem into a structured code and action. Only an activity
guard (a program the rule waits for) and a file held open by another program are skipped; those
guards existed before review and keep their meaning. Every other problem - a missing, replaced,
changed or relinked file, a changed folder or volume, lost rule permission or eligibility, a failed
native check or anything unrecognized - stops the whole manual operation and requires a new review.
Callbacks may also return a hashtable @{ Code; Action = 'Skip' or 'Stop'; Message }.
#>
function Get-CleanupProblemAction($Problem) {
    if ($Problem -is [Collections.IDictionary]) {
        $action = if ([string]$Problem['Action'] -ceq 'Skip') { 'Skip' } else { 'Stop' }
        $code = if ($Problem['Code']) { [string]$Problem['Code'] } else { 'validation-failed' }
        return @{ Code = $code; Action = $action; Message = [string]$Problem['Message'] }
    }
    $text = [string](@($Problem) -join '; ')
    $code = switch -Regex ($text) {
        '^skipped while ' { 'activity-guard'; break }
        '^in use by another program$' { 'locked'; break }
        '^no longer present$' { 'missing'; break }
        '^no longer eligible$' { 'not-eligible'; break }
        'replaced since review' { 'identity-changed'; break }
        'changed since review' { 'metadata-changed'; break }
        'path differs|reparse|hard link|now a folder|redirect|junction|link' { 'location-changed'; break }
        'volume' { 'volume-changed'; break }
        'newer than the applicable age limit|requires less than|not an approved|not approved|outside' { 'rule-permission'; break }
        default { 'validation-failed' }
    }
    $action = if ($code -in 'activity-guard', 'locked') { 'Skip' } else { 'Stop' }
    return @{ Code = $code; Action = $action; Message = $text }
}

<#
Deletes only selected, reviewed entries that the caller's fresh recomputation still found
eligible, in reviewed priority order. Before each deletion it checks the stop signal, the
deadline, measured free space and the per-rule gate, then revalidates the file through an
exclusive handle and deletes through that handle. It never substitutes another candidate.
A reviewed file that is missing, changed, relinked or no longer permitted stops the whole
operation: no later entry is attempted, and the result requires a new review (ReviewRequired
before any deletion, Partial with reviewRequired after confirmed work).
#>
function Invoke-CleanupPlanExecution {
    param(
        [Parameter(Mandatory)] $Plan,
        [Parameter(Mandatory)] $Request,
        [Parameter(Mandatory)] [hashtable]$Fresh,
        [Parameter(Mandatory)] [scriptblock]$GetFree,
        [Parameter(Mandatory)] [scriptblock]$Now,
        [Parameter(Mandatory)] [datetime]$Deadline,
        [Parameter(Mandatory)] $Result,
        [scriptblock]$GroupGate = { param($RuleId) $null },
        [scriptblock]$Revalidate = { param($Entry, $FreshEntry) $null },
        [scriptblock]$Delete = { param($Entry, $FreshEntry) [DiskJanitorPlan.Native]::Remove($Entry['path'], $Entry['identity'],
            [long]$Entry['lastWriteFileTimeUtc'], [long]$Entry['length'], [long]$FreshEntry.cutoff, $true) },
        [scriptblock]$OnRemoved = { param($Entry) },
        [string]$RecordPath
    )
    $mode = [string]$Request['mode']
    $target = [long]$Request['targetBytes']
    $requested = $Request['requestedBytes']
    $selected = @{}
    foreach ($id in @($Request['selected'])) { $selected[[string]$id] = $true }
    # Stable order: reviewed priority rank first, then the reviewed order within a rank.
    $byRank = [Collections.Generic.SortedDictionary[int, Collections.Generic.List[object]]]::new()
    $selectedBytes = 0L
    foreach ($entry in @($Plan['entries'])) {
        if (-not $selected.ContainsKey([string]$entry['id'])) { continue }
        $rank = [int]$entry['rank']
        if (-not $byRank.ContainsKey($rank)) { $byRank[$rank] = [Collections.Generic.List[object]]::new() }
        $byRank[$rank].Add($entry)
        $selectedBytes += [long]$entry['length']
    }
    $ordered = [Collections.Generic.List[object]]::new()
    foreach ($group in $byRank.Values) { $ordered.AddRange($group) }
    $Result['planId'] = $Plan['planId']
    $Result['volumeId'] = $Plan['volumeId']
    $Result['mode'] = $mode
    $Result['selectedCount'] = $ordered.Count
    $Result['selectedBytes'] = $selectedBytes
    $skips = @{}
    $errors = [Collections.Generic.List[string]]::new()
    $skip = {
        param($Entry, $Reason)
        $Result['skippedCount']++
        $skips[$Reason] = 1 + [int]$skips[$Reason]
        $Result['skippedReasons'] = $skips
    }
    try { $startFree = Read-CleanupFree $GetFree } catch {
        return Complete-CleanupResult $Result 'Failed' "Could not measure free space before cleanup ($($_.Exception.Message))." $RecordPath
    }
    $Result['freeBeforeBytes'] = $startFree
    # The last observed reading is progress only; freeAfterBytes is set solely by the final measurement.
    $Result['lastObservedFreeBytes'] = $startFree
    $Result['freeAfterBytes'] = $null
    if ($RecordPath) { Write-CleanupRunRecord $RecordPath $Result }
    $status = $null
    $reason = $null
    $currentRule = $null
    $ruleBlocked = $null
    $offending = $null
    $attempted = 0
    $lastRecord = [datetime]::UtcNow
    foreach ($entry in $ordered) {
        $stop = Test-CleanupStopRequested
        if ($stop) { $status = 'Cancelled'; $reason = $stop; break }
        if ((& $Now) -ge $Deadline) { $status = 'Partial'; $reason = 'Stopped at the time limit before every selected file was processed.'; break }
        try { $free = Read-CleanupFree $GetFree } catch { $status = 'Failed'; $reason = "Free-space measurement failed ($($_.Exception.Message)). Stopped safely."; break }
        $Result['lastObservedFreeBytes'] = $free
        if (Test-CleanupGoalReached $mode $startFree $free $target $requested) { $status = 'TargetReached'; break }
        if ([string]$entry['ruleId'] -cne $currentRule) {
            $currentRule = [string]$entry['ruleId']
            $gate = & $GroupGate $currentRule
            $ruleBlocked = $null
            if ($gate -is [hashtable] -and $gate.Stop) { $status = 'Deferred'; $reason = [string]$gate.Reason; break }
            if ($gate) { $ruleBlocked = [string]$gate }
        }
        $attempted++
        if ($ruleBlocked) { & $skip $entry $ruleBlocked; continue }
        $freshEntry = $Fresh[(Get-CleanupKey $entry['path'])]
        $problem = $null
        if (-not $freshEntry) { $problem = 'no longer eligible' }
        else {
            try { $problem = & $Revalidate $entry $freshEntry }
            catch { $problem = @{ Code = 'validation-failed'; Action = 'Stop'; Message = "could not be checked ($($_.Exception.Message))" } }
            if (-not $problem) {
                try { $problem = & $Delete $entry $freshEntry }
                catch { $problem = @{ Code = 'delete-failed'; Action = 'Stop'; Message = "deletion failed ($($_.Exception.Message))" } }
            }
        }
        if ($problem) {
            $class = Get-CleanupProblemAction $problem
            if ($errors.Count -lt 20) { $errors.Add("$($entry['path']) | $($class.Message)") }
            if ($class.Action -ceq 'Skip') { & $skip $entry $class.Message; continue }
            $offending = [ordered]@{ id = [string]$entry['id']; path = [string]$entry['path']; ruleId = [string]$entry['ruleId']
                code = $class.Code; message = $class.Message }
            break
        }
        $Result['removedCount']++
        $Result['removedBytes'] = [long]$Result['removedBytes'] + [long]$entry['length']
        & $OnRemoved $entry
        if ($RecordPath -and ([datetime]::UtcNow - $lastRecord).TotalMilliseconds -ge 500) {
            $Result['errors'] = @($errors)
            Write-CleanupRunRecord $RecordPath $Result
            $lastRecord = [datetime]::UtcNow
        }
        Write-CleanupEvent @{ type = 'progress'; phase = 'execute'; rule = $currentRule; removed = $Result['removedCount']
            removedBytes = $Result['removedBytes']; skipped = $Result['skippedCount'] }
    }
    # The final measurement is separate from every earlier reading. If it fails, the final free space and
    # the measured change are unknown; confirmed removals stay as recorded. Nothing is retried or deleted.
    $finalFree = $null
    try { $finalFree = Read-CleanupFree $GetFree }
    catch {
        $Result['measurementWarning'] = "Final free space unavailable ($($_.Exception.Message)). The measured change is unknown."
        $errors.Add($Result['measurementWarning'])
    }
    $Result['freeAfterBytes'] = $finalFree
    $Result['errors'] = @($errors)
    $Result['unattemptedCount'] = [Math]::Max(0, $ordered.Count - $attempted)
    if ($offending) {
        $Result['reviewRequired'] = $true
        $Result['offendingEntry'] = $offending
        $Result['skippedCount'] = [int]$Result['skippedCount']
        $status = if ([int]$Result['removedCount'] -gt 0) { 'Partial' } else { 'ReviewRequired' }
        $reason = "Stopped at $([IO.Path]::GetFileName($offending.path)): $($offending.message). " +
            "$($Result['removedCount']) file(s) were removed before it; $($Result['unattemptedCount']) selected file(s) were not attempted. " +
            'The reviewed selection is no longer valid. Preview again before cleaning up.'
    }
    if (-not $status) {
        $after = $finalFree
        if ($mode -ceq 'AllSelected') {
            $status = if ($Result['skippedCount'] -gt 0) { 'Partial' } else { 'SelectionCompleted' }
            if ($status -eq 'Partial') { $reason = "$($Result['skippedCount']) selected file(s) were skipped by safety checks." }
        } elseif ($null -eq $after) {
            # Without a final reading the goal is neither verified nor refuted.
            $status = if ($Result['skippedCount'] -gt 0) { 'Partial' } else { 'SelectionCompleted' }
            $reason = 'Every selected file was processed. The final free-space reading failed, so whether the goal was reached is unknown.'
        } elseif (Test-CleanupGoalReached $mode $startFree $after $target $requested) { $status = 'TargetReached' }
        else {
            $status = 'GoalUnmet'
            $reason = 'The reviewed selection was exhausted before the goal was reached. No unselected files were added.'
        }
    }
    return Complete-CleanupResult $Result $status $reason $RecordPath
}
