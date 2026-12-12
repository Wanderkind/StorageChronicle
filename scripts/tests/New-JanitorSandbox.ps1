#Requires -Version 5.1
<#
Creates an isolated StorageChronicle/DiskJanitor sandbox for UI tests: a stub engine that speaks
the cleanup protocol with invented fixture entries and never deletes anything, a file-backed
registry, a private configuration folder and an empty snapshot database location.
Prints the sandbox path. Refuses to overlap the live configuration or installed engine.
#>
[CmdletBinding()]
param([string]$Root, [int]$Entries = 40, [switch]$LongPaths, [switch]$DisconnectedDrive, [int]$SlowSeconds = 0)

$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = Join-Path ([IO.Path]::GetTempPath()) ('sc-ui-' + [guid]::NewGuid().ToString('N')) }
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$localData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$registered = $null
try { $registered = [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor', 'InstallDirectory', $null) } catch { }
foreach ($live in @((Join-Path $localData 'DiskJanitor'), $registered)) {
    if (-not $live) { continue }
    $full = [IO.Path]::GetFullPath($live).TrimEnd('\')
    if ($Root.StartsWith($full, [StringComparison]::OrdinalIgnoreCase) -or $full.StartsWith($Root, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to create a sandbox that overlaps the live DiskJanitor configuration or installed engine.'
    }
}

$engine = Join-Path $Root 'engine'
$config = Join-Path $Root 'config'
$null = [IO.Directory]::CreateDirectory($engine)
$null = [IO.Directory]::CreateDirectory($config)
$header = @(
    '#Requires -Version 5.1'
    '# DiskJanitor capability: ordered-cleanup-v1'
    '# DiskJanitor capability: selected-cleanup-v1'
    '# DiskJanitor capability: custom-folders-v1'
    '# DiskJanitor capability: data-drive-cleanup-v1'
    '# DiskJanitor capability: data-drive-editor-v2'
    '# DiskJanitor capability: drive-controls-v3'
    '# DiskJanitor capability: cleanup-plan-v1'
    '# DiskJanitor engine version: 2.0.0'
    '# STUB ENGINE FOR UI TESTS: it never deletes or inspects real files.'
)
$stub = $header + @(
    'param([switch]$Manual, [switch]$WhatIf, [string]$Drive = "System", [string]$PlanDirectory, [string]$ExecutePlan,'
    '    [string]$PlanDigest, [string]$StopEvent, [int]$OwnerPid, [string]$PreviewFolder)'
    '$ErrorActionPreference = "Stop"'
    '[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)'
    'Add-Type -AssemblyName System.Web.Extensions'
    '$serializer = [Web.Script.Serialization.JavaScriptSerializer]::new(); $serializer.MaxJsonLength = [int]::MaxValue'
    '$run = [guid]::NewGuid().ToString("N")'
    'function Emit($e) { $e["v"] = 1; $e["run"] = $run; [Console]::Out.WriteLine("@@DJ1 " + $serializer.Serialize($e)); [Console]::Out.Flush() }'
    'function Result($status, $count, $bytes, $reason) { Emit @{ type = "result"; result = [ordered]@{ schemaVersion = 1; runId = $run; drive = $Drive; source = "Manual"; status = $status; stopReason = $reason; selectedCount = $count; selectedBytes = $bytes; removedCount = 0; removedBytes = 0; skippedCount = 0; freeBeforeBytes = 21474836480; freeAfterBytes = 21474836480; startedUtc = [DateTime]::UtcNow.ToString("o"); finishedUtc = [DateTime]::UtcNow.ToString("o") } } }'
    'Emit @{ type = "progress"; phase = "inventory"; rule = "Stub rule"; eligible = 0 }'
    '$slow = Join-Path $PSScriptRoot "slow-seconds.txt"'
    'if (Test-Path -LiteralPath $slow) {'
    '    $stop = if ($StopEvent) { [Threading.EventWaitHandle]::OpenExisting($StopEvent) } else { $null }'
    '    $until = [DateTime]::UtcNow.AddSeconds([int](Get-Content -LiteralPath $slow))'
    '    while ([DateTime]::UtcNow -lt $until) { if ($stop -and $stop.WaitOne(0)) { Result "Cancelled" 0 0 "Cancelled by the user."; exit 0 }; Start-Sleep -Milliseconds 100 }'
    '} else { Start-Sleep -Milliseconds 400 }'
    'if ($PlanDirectory) {'
    '    $entries = [Collections.Generic.List[object]]::new(); $count = [int](Get-Content -LiteralPath (Join-Path $PSScriptRoot "entries.txt"))'
    '    $long = [IO.File]::Exists((Join-Path $PSScriptRoot "long-paths.txt"))'
    '    for ($i = 0; $i -lt $count; $i++) {'
    '        $korean = [regex]::Unescape("\uC784\uC2DC\u0020\uCE90\uC2DC\u0020\uD3F4\uB354\u0020\uB9E4\uC6B0\u0020\uAE34\u0020\uC774\uB984"); $child = [regex]::Unescape("\uD558\uC704\u0020\uD3F4\uB354")'
    '        $folder = if ($long) { "C:\Fixture\" + (("$korean " * 6).Trim()) + "\$child $($i % 7)" } else { "C:\Fixture\Cache $($i % 7)" }'
    '        $entries.Add([ordered]@{ id = "e$i"; ruleId = "fixture-$($i % 3)"; ruleLabel = "Fixture rule $($i % 3)"; rank = $i % 3; path = "$folder\file-$i.tmp"; identity = ("{0:x40}" -f $i).PadLeft(40, "0"); parentIdentity = $null; length = 1048576 * ($i + 1); lastWriteFileTimeUtc = 133000000000000000 + $i; allocatedBytes = $null; reason = "fixture older than 24 hours" })'
    '    }'
    '    $total = 0L; foreach ($e in $entries) { $total += $e.length }'
    '    $plan = [ordered]@{ schemaVersion = 1; engineVersionText = "2.0.0"; planId = [guid]::NewGuid().ToString("N"); createdUtc = [DateTime]::UtcNow.ToString("o"); drive = $Drive; volumeId = "stub-volume"; displayRoot = "C:\"; settingsRevision = ("1" * 64); prioritiesRevision = ("2" * 64); complete = $true; warnings = @(); targetBytes = 1125899906842624; freeBytes = 18253611008; entryCount = $entries.Count; totalBytes = $total; entries = $entries.ToArray(); skipped = @([ordered]@{ path = "C:\Fixture\locked.tmp"; reason = "exclusive access failed (fixture)" }) }'
    '    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($serializer.Serialize($plan))'
    '    [IO.File]::WriteAllBytes((Join-Path $PlanDirectory "plan.json"), $bytes)'
    '    $sha = [Security.Cryptography.SHA256]::Create(); $digest = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace("-", "").ToLowerInvariant()'
    '    Emit @{ type = "plan"; planId = $plan.planId; digest = $digest }'
    '    Result "PreviewComplete" $entries.Count $total $null; exit 0'
    '}'
    'if ($ExecutePlan) { Emit @{ type = "progress"; phase = "execute"; removed = 0 }; Start-Sleep -Seconds 2; Result "Cancelled" 0 0 "Stub engine: nothing was deleted."; exit 0 }'
    'Write-Output "[stub] read-only helper"; exit 0'
)
[IO.File]::WriteAllLines((Join-Path $engine 'Invoke-DiskJanitor.ps1'), $stub, [Text.UTF8Encoding]::new($true))
foreach ($name in 'CleanupEngine.ps1', 'DataDriveCleanup.ps1', 'DiskJanitorSchedule.ps1') {
    [IO.File]::WriteAllLines((Join-Path $engine $name), $header, [Text.UTF8Encoding]::new($true))
}
[IO.File]::WriteAllText((Join-Path $engine 'entries.txt'), [string]$Entries)
if ($SlowSeconds -gt 0) { [IO.File]::WriteAllText((Join-Path $engine 'slow-seconds.txt'), [string]$SlowSeconds) }
if ($LongPaths) { [IO.File]::WriteAllText((Join-Path $engine 'long-paths.txt'), '1') }
$registry = [ordered]@{
    InstallDirectory = @{ kind = 'String'; value = $engine }
    ScheduleVersion = @{ kind = 'DWord'; value = 1 }
    SystemSchedule = @{ kind = 'String'; value = '0:480' }
    DataSchedule = @{ kind = 'String'; value = '0:480' }
}
if ($DisconnectedDrive) {
    # An enrolled drive whose (invented) volume is not connected.
    $volumeId = '\\?\Volume{00000000-0000-0000-0000-00000000beef}\|0000beef|NTFS'
    $sha = [Security.Cryptography.SHA256]::Create()
    $key = 'Volume' + ([BitConverter]::ToString($sha.ComputeHash([Text.UTF8Encoding]::new($false).GetBytes($volumeId))).Replace('-', '').ToLowerInvariant()).Substring(0, 16)
    $profiles = [ordered]@{ version = 1; migratedFrom = 'sandbox'; profiles = @(
        [ordered]@{ key = 'System'; role = 'System'; volumeId = $null; displayName = 'C:'; mount = 'C:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' },
        [ordered]@{ key = 'Data'; role = 'Data'; volumeId = $null; displayName = 'D:'; mount = 'D:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' },
        [ordered]@{ key = $key; role = 'Extra'; volumeId = $volumeId; displayName = 'Fixture USB'; mount = 'E:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' }) }
    [IO.File]::WriteAllText((Join-Path $config 'drives.json'), (ConvertTo-Json $profiles -Depth 4))
    $registry["${key}Schedule"] = @{ kind = 'String'; value = '0:30' }
}
[IO.File]::WriteAllText((Join-Path $Root 'registry.json'), (ConvertTo-Json $registry -Depth 4))
$Root
