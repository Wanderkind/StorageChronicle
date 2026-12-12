#Requires -Version 5.1
<#
End-to-end manual cleanup test of the repository DiskJanitor engine against a disposable fixture
profile (dj-fixture-* in this user's Temp). The engine's -FixtureProfile switch moves every user
root, setting, log, cooldown and run record into the fixture, so HKCU, the installed engine, the
live profile and scheduled tasks are never read for cleanup or changed. Only fixture files are deleted.
Run it outside `dotnet test`: manual cleanup correctly defers while build or test tools run.
Exit code = number of failed checks.
#>
[CmdletBinding()]
param([string]$EngineDirectory)

$ErrorActionPreference = 'Stop'
if (-not $EngineDirectory) { $EngineDirectory = Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'diskjanitor' }
$EngineDirectory = [IO.Path]::GetFullPath($EngineDirectory).TrimEnd('\')
$localData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$registered = $null
try { $registered = [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor', 'InstallDirectory', $null) } catch { }
foreach ($live in @((Join-Path $localData 'DiskJanitor'), $registered)) {
    if ($live -and [string]::Equals([IO.Path]::GetFullPath($live).TrimEnd('\'), $EngineDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to test the installed DiskJanitor engine or live configuration. Use the repository copy.'
    }
}

Add-Type -AssemblyName System.Web.Extensions
$serializer = [Web.Script.Serialization.JavaScriptSerializer]::new()
$serializer.MaxJsonLength = [int]::MaxValue
$engine = Join-Path $EngineDirectory 'Invoke-DiskJanitor.ps1'
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$fixture = Join-Path (Join-Path $localData 'Temp') ('dj-fixture-' + [guid]::NewGuid().ToString('N'))
$temp = Join-Path $fixture 'profile\AppData\Local\Temp'
$config = Join-Path $fixture 'config'
$failures = 0
$old = [datetime]::UtcNow.AddDays(-3)

function Check([string]$Name, [scriptblock]$Body) {
    try { & $Body; Write-Host "PASS $Name" }
    catch { $script:failures++; Write-Host "FAIL $Name :: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)" }
}
function Assert-True($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Assert-Equal($Expected, $Actual, [string]$Message) { if ($Expected -ne $Actual) { throw "$Message (expected '$Expected', got '$Actual')" } }

function New-Fixture([string]$Name) {
    $path = Join-Path $temp $Name
    [IO.File]::WriteAllBytes($path, [byte[]]::new(4096))
    [IO.File]::SetCreationTimeUtc($path, $old)
    [IO.File]::SetLastWriteTimeUtc($path, $old)
    return $path
}

function Invoke-Engine([string[]]$Arguments, [switch]$WithoutFixture) {
    $ErrorActionPreference = 'Continue'
    $fixtureArguments = if ($WithoutFixture) { @() } else { @('-FixtureProfile', $fixture) }
    $output = & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $engine @Arguments @fixtureArguments 2>&1
    $events = @(foreach ($line in $output) {
        $text = [string]$line
        if ($text.StartsWith('@@DJ1 ')) { $serializer.DeserializeObject($text.Substring(6)) }
    })
    $result = $events | Where-Object { $_['type'] -eq 'result' } | Select-Object -Last 1
    $plan = $events | Where-Object { $_['type'] -eq 'plan' } | Select-Object -Last 1
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output | ForEach-Object { [string]$_ }) -join "`n"
        Result = if ($result) { $result['result'] } else { $null }; Plan = $plan; Events = $events }
}

function New-Transfer { $path = Join-Path $fixture ('t-' + [guid]::NewGuid().ToString('N')); $null = [IO.Directory]::CreateDirectory($path); $path }

function Invoke-Preview {
    # Manual cleanup correctly defers while it cannot verify build or installer activity (for
    # example a slow process query right after a build). Retry such a deferral a few times.
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $directory = New-Transfer
        $run = Invoke-Engine @('-Manual', '-WhatIf', '-Drive', 'System', '-PlanDirectory', $directory)
        if (-not $run.Result -or $run.Result['status'] -ne 'Deferred') { break }
        Write-Host "Preview deferred ($($run.Result['stopReason'])); retrying."
        Start-Sleep -Seconds 10
    }
    Assert-True ($run.Result) "preview reported a result ($($run.Output))"
    Assert-Equal 'PreviewComplete' $run.Result['status'] "preview status ($($run.Result['stopReason']))"
    $bytes = [IO.File]::ReadAllBytes((Join-Path $directory 'plan.json'))
    $plan = $serializer.DeserializeObject([Text.Encoding]::UTF8.GetString($bytes))
    [pscustomobject]@{ Directory = $directory; Digest = $run.Plan['digest']; Plan = $plan; Bytes = $bytes }
}

function Invoke-Execute($Preview, [string[]]$SelectPaths, [string]$Mode = 'AllSelected') {
    $directory = New-Transfer
    [IO.File]::WriteAllBytes((Join-Path $directory 'plan.json'), $Preview.Bytes)
    $selected = @(foreach ($entry in $Preview.Plan['entries']) { if ($SelectPaths -contains $entry['path']) { $entry['id'] } })
    $request = [ordered]@{ schemaVersion = 1; planId = $Preview.Plan['planId']; planDigest = $Preview.Digest; selected = $selected
        mode = $Mode; requestedBytes = $null; targetBytes = $Preview.Plan['targetBytes']; volumeId = $Preview.Plan['volumeId'] }
    [IO.File]::WriteAllText((Join-Path $directory 'request.json'), $serializer.Serialize($request))
    Invoke-Engine @('-Manual', '-Drive', 'System', '-ExecutePlan', $directory, '-PlanDigest', $Preview.Digest)
}

try {
    $null = [IO.Directory]::CreateDirectory($temp)
    $null = [IO.Directory]::CreateDirectory($config)
    [IO.File]::WriteAllText((Join-Path $config 'priorities.json'), '["old-temp"]')
    $a = New-Fixture 'A.tmp'
    $b = New-Fixture 'B.tmp'

    Check 'Unrestricted manual runs from older apps are refused' {
        # Fails validation before reading or changing anything, so no fixture is needed.
        $run = Invoke-Engine @('-Manual', '-ExpectedThresholds', '8:15:20') -WithoutFixture
        Assert-True ($run.ExitCode -ne 0) 'legacy manual run must fail'
        Assert-True ($run.Output -match 'reviewed plan') "actionable message ($($run.Output))"
        Assert-True ([IO.File]::Exists($a) -and [IO.File]::Exists($b)) 'nothing deleted'
    }

    $first = $null
    Check 'Preview lists eligible files and changes nothing' {
        $script:first = Invoke-Preview
        $paths = @($first.Plan['entries'] | ForEach-Object { $_['path'] })
        Assert-True ($paths -contains $a -and $paths -contains $b) "A and B are listed ($($paths -join ', '))"
        Assert-True ([IO.File]::Exists($a) -and [IO.File]::Exists($b)) 'preview deleted nothing'
    }

    $c = $null
    Check 'A newly eligible file blocks execution until another review' {
        $script:c = New-Fixture 'C.tmp'
        $run = Invoke-Execute $first @($a)
        Assert-Equal 'ReviewRequired' $run.Result['status'] "status ($($run.Result['stopReason']))"
        $difference = $run.Events | Where-Object { $_['type'] -eq 'difference' } | Select-Object -Last 1
        Assert-Equal 1 $difference['new'] 'one new file'
        Assert-True ([IO.File]::Exists($a) -and [IO.File]::Exists($b) -and [IO.File]::Exists($c)) 'nothing deleted'
    }

    Check 'A used preview cannot be replayed' {
        $run = Invoke-Execute $first @($a)
        Assert-Equal 'Failed' $run.Result['status'] 'replay fails'
        Assert-True ($run.Result['stopReason'] -match 'already used|not issued') "reason ($($run.Result['stopReason']))"
    }

    Check 'After another review only the selected file disappears' {
        $second = Invoke-Preview
        $run = Invoke-Execute $second @($a)
        $reasons = if ($run.Result['skippedReasons']) { ($run.Result['skippedReasons'].Keys) -join '; ' } else { '' }
        Assert-Equal 'SelectionCompleted' $run.Result['status'] "status ($($run.Result['stopReason']) $reasons)"
        Assert-Equal 1 $run.Result['removedCount'] 'one file removed'
        Assert-True (-not [IO.File]::Exists($a)) 'A removed'
        Assert-True ([IO.File]::Exists($b) -and [IO.File]::Exists($c)) 'B and C kept'
        $record = Get-ChildItem -LiteralPath (Join-Path $config 'runs\System') -Filter '*.json' | Sort-Object LastWriteTimeUtc | Select-Object -Last 1
        $saved = $serializer.DeserializeObject([IO.File]::ReadAllText($record.FullName))
        Assert-Equal 'SelectionCompleted' $saved['status'] 'run record agrees with the result'
        Assert-Equal 'Manual' $saved['source'] 'manual source recorded'
    }

    Check 'A file replaced after review is never deleted' {
        $third = Invoke-Preview
        [IO.File]::Delete($b)
        $null = New-Fixture 'B.tmp'
        $run = Invoke-Execute $third @($b)
        Assert-Equal 'ReviewRequired' $run.Result['status'] 'a changed selection requires review'
        Assert-True ([IO.File]::Exists($b)) 'replacement kept'
    }

    # v0.2.1 task 2 on the real system path: the engine pauses after its first confirmed removal
    # (fixture-only pause point), the harness replaces the next reviewed file, and the run must stop.
    Check 'A reviewed file replaced during execution stops the remaining selection' {
        $names = 'M1.tmp', 'M2.tmp', 'M3.tmp'
        $made = @(foreach ($name in $names) { New-Fixture $name })
        $preview = Invoke-Preview
        $order = @($preview.Plan['entries'] | Where-Object { $made -contains $_['path'] } | ForEach-Object { $_['path'] })
        Assert-Equal 3 $order.Count 'the three files are reviewed'
        $hooks = Join-Path $fixture 'hooks'
        $null = [IO.Directory]::CreateDirectory($hooks)
        [IO.File]::WriteAllText((Join-Path $hooks 'pause-after-removals'), '')
        $directory = New-Transfer
        [IO.File]::WriteAllBytes((Join-Path $directory 'plan.json'), $preview.Bytes)
        $selected = @(foreach ($entry in $preview.Plan['entries']) { if ($made -contains $entry['path']) { $entry['id'] } })
        $request = [ordered]@{ schemaVersion = 1; planId = $preview.Plan['planId']; planDigest = $preview.Digest; selected = $selected
            mode = 'AllSelected'; requestedBytes = $null; targetBytes = $preview.Plan['targetBytes']; volumeId = $preview.Plan['volumeId'] }
        [IO.File]::WriteAllText((Join-Path $directory 'request.json'), $serializer.Serialize($request))
        $start = [Diagnostics.ProcessStartInfo]::new($powershell, ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Manual -Drive System -ExecutePlan "{1}" -PlanDigest {2} -FixtureProfile "{3}"' -f $engine, $directory, $preview.Digest, $fixture))
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.CreateNoWindow = $true
        $process = [Diagnostics.Process]::Start($start)
        $output = $process.StandardOutput.ReadToEndAsync()
        try {
            $deadline = [datetime]::UtcNow.AddSeconds(120)
            while (-not [IO.File]::Exists((Join-Path $hooks 'removed-1')) -and -not $process.HasExited -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
            # Never read $output.Result here: it blocks until the engine exits.
            Assert-True ([IO.File]::Exists((Join-Path $hooks 'removed-1')) -and -not $process.HasExited) 'the engine paused after its first removal'
            Assert-True (-not [IO.File]::Exists((Join-Path $hooks 'removed-2'))) 'the engine is still paused at the first removal'
            Assert-True ([IO.File]::Exists($order[1]) -and [IO.File]::Exists($order[2])) 'the later files are still present'
            Assert-True (-not [IO.File]::Exists($order[0])) 'the first reviewed file was removed'
            [IO.File]::Delete($order[1])
            $null = New-Fixture ([IO.Path]::GetFileName($order[1]))
            [IO.File]::WriteAllText((Join-Path $hooks 'continue-1'), '')
            Assert-True ($process.WaitForExit(120000)) 'the engine finished'
        } finally {
            if (-not $process.HasExited) { $process.Kill() }
            Remove-Item -LiteralPath $hooks -Recurse -Force -ErrorAction SilentlyContinue
        }
        $events = @(foreach ($line in ($output.Result -split "`r?`n")) { if ($line.StartsWith('@@DJ1 ')) { $serializer.DeserializeObject($line.Substring(6)) } })
        $result = ($events | Where-Object { $_['type'] -eq 'result' } | Select-Object -Last 1)['result']
        Assert-Equal 'Partial' $result['status'] "status ($($result['stopReason']))"
        Assert-True ($result['reviewRequired'] -eq $true) 'review required'
        Assert-Equal 1 $result['removedCount'] 'one confirmed removal'
        Assert-Equal 1 $result['unattemptedCount'] 'the third file was not attempted'
        Assert-Equal $order[1] $result['offendingEntry']['path'] 'the replaced file is named'
        Assert-Equal 'identity-changed' $result['offendingEntry']['code'] 'structured code'
        Assert-True ([IO.File]::Exists($order[1]) -and [IO.File]::Exists($order[2])) 'the replacement and the unchanged third file survive'
        $replay = Invoke-Execute $preview @($order[2])
        Assert-Equal 'Failed' $replay.Result['status'] 'the stopped plan cannot be reused'
        foreach ($path in $order[1], $order[2]) { [IO.File]::Delete($path) }
    }

    # v0.2.1 section 7, worker loss (deterministic substitute for power interruption): the engine is
    # killed right after its first confirmed removal. History stays readable, the run is Interrupted with
    # its confirmed progress, never a success, and the used plan is never replayed.
    Check 'A worker killed mid-run is recorded as interrupted and never replayed' {
        $made = @(foreach ($name in 'K1.tmp', 'K2.tmp', 'K3.tmp') { New-Fixture $name })
        $preview = Invoke-Preview
        $order = @($preview.Plan['entries'] | Where-Object { $made -contains $_['path'] } | ForEach-Object { $_['path'] })
        $hooks = Join-Path $fixture 'hooks'
        $null = [IO.Directory]::CreateDirectory($hooks)
        [IO.File]::WriteAllText((Join-Path $hooks 'pause-after-removals'), '')
        $directory = New-Transfer
        [IO.File]::WriteAllBytes((Join-Path $directory 'plan.json'), $preview.Bytes)
        $selected = @(foreach ($entry in $preview.Plan['entries']) { if ($made -contains $entry['path']) { $entry['id'] } })
        $request = [ordered]@{ schemaVersion = 1; planId = $preview.Plan['planId']; planDigest = $preview.Digest; selected = $selected
            mode = 'AllSelected'; requestedBytes = $null; targetBytes = $preview.Plan['targetBytes']; volumeId = $preview.Plan['volumeId'] }
        [IO.File]::WriteAllText((Join-Path $directory 'request.json'), $serializer.Serialize($request))
        $start = [Diagnostics.ProcessStartInfo]::new($powershell, ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Manual -Drive System -ExecutePlan "{1}" -PlanDigest {2} -FixtureProfile "{3}"' -f $engine, $directory, $preview.Digest, $fixture))
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.CreateNoWindow = $true
        $process = [Diagnostics.Process]::Start($start)
        $null = $process.StandardOutput.ReadToEndAsync()
        try {
            $deadline = [datetime]::UtcNow.AddSeconds(120)
            while (-not [IO.File]::Exists((Join-Path $hooks 'removed-1')) -and -not $process.HasExited -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
            Assert-True ([IO.File]::Exists((Join-Path $hooks 'removed-1')) -and -not $process.HasExited) 'the engine paused after its first removal'
            Start-Sleep -Milliseconds 700 # past the 500 ms progress-record interval
            $process.Kill() # abrupt loss of the worker
            Assert-True ($process.WaitForExit(30000)) 'the worker is gone'
        } finally {
            if (-not $process.HasExited) { $process.Kill() }
            Remove-Item -LiteralPath $hooks -Recurse -Force -ErrorAction SilentlyContinue
        }
        Assert-True (-not [IO.File]::Exists($order[0]) -and [IO.File]::Exists($order[1]) -and [IO.File]::Exists($order[2])) 'only the first file was removed'
        $null = Invoke-Preview # the next engine start classifies unfinished records
        $records = @(Get-ChildItem -LiteralPath (Join-Path $config 'runs\System') -Filter '*.json' | ForEach-Object { $serializer.DeserializeObject([IO.File]::ReadAllText($_.FullName)) })
        $killed = @($records | Where-Object { $_['planId'] -eq $preview.Plan['planId'] })
        Assert-Equal 1 $killed.Count 'one record for the killed run'
        Assert-Equal 'Interrupted' $killed[0]['status'] "the killed run is interrupted ($($killed[0]['status']))"
        Assert-True ([int]$killed[0]['removedCount'] -le 1 -and $killed[0]['stopReason'] -match 'never resumed') "confirmed progress kept ($($killed[0]['removedCount']))"
        $replay = Invoke-Execute $preview @($order[1], $order[2])
        Assert-Equal 'Failed' $replay.Result['status'] 'the interrupted plan is never replayed'
        Assert-True ([IO.File]::Exists($order[1]) -and [IO.File]::Exists($order[2])) 'nothing else was deleted'
        foreach ($path in $order[1], $order[2]) { [IO.File]::Delete($path) }
    }

    # v0.2.1 task 3: the real engine reports a typed outcome to the in-process dispatcher. Scheduled checks
    # run here only as a dry run (-WhatIf) in the fixture profile; nothing can be deleted.
    Check 'A scheduled dry run reports its outcome to the dispatcher' {
        $probe = Join-Path $fixture 'scheduled-probe.ps1'
        $text = '$result = @{ outcome = $null; reason = $null; deleted = $false }' + "`r`n" +
            ('$null = & ''{0}'' -Scheduled -ScheduledDrive System -WhatIf -FixtureProfile ''{1}'' -ScheduledResult $result' -f $engine, $fixture) + "`r`n" +
            '''@@RESULT '' + ($result | ConvertTo-Json -Compress)'
        [IO.File]::WriteAllText($probe, $text, [Text.UTF8Encoding]::new($true))
        $settings = Join-Path $config 'settings.json'
        $kept = New-Fixture 'scheduled-kept.tmp'
        try {
            [IO.File]::WriteAllText($settings, '{"urgentGiB":1,"preventiveGiB":2,"targetGiB":3}')
            $output = & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $probe 2>&1 | ForEach-Object { [string]$_ }
            $line = $output | Where-Object { $_.StartsWith('@@RESULT ') } | Select-Object -Last 1
            Assert-True $line "a result was reported ($($output -join ' '))"
            $result = $serializer.DeserializeObject($line.Substring(9))
            Assert-Equal 'NoAction' $result['outcome'] "above the trigger is a completed no-action check ($($result['reason']))"
            Assert-True (-not $result['deleted']) 'nothing deleted'

            [IO.File]::WriteAllText($settings, '{"urgentGiB":100000,"preventiveGiB":100001,"targetGiB":100002}')
            $output = & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $probe 2>&1 | ForEach-Object { [string]$_ }
            $line = $output | Where-Object { $_.StartsWith('@@RESULT ') } | Select-Object -Last 1
            $result = $serializer.DeserializeObject($line.Substring(9))
            Assert-True ($result['outcome'] -in 'NoAction', 'Deferred') "a dry run below the trigger reports an outcome ($($result['outcome']): $($result['reason']))"
            Assert-True (-not $result['deleted']) 'a dry run deletes nothing'
            Assert-True ([IO.File]::Exists($kept)) 'the fixture file is kept'
            $ErrorActionPreference = 'Continue' # the refusal arrives on stderr
            $refused = & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $engine -Scheduled -ScheduledDrive System -FixtureProfile $fixture 2>&1 | Out-String
            $ErrorActionPreference = 'Stop'
            Assert-True ($refused -match 'scheduled dry run') "a scheduled run in a fixture must be a dry run ($refused)"
        } finally {
            Remove-Item -LiteralPath $settings, $probe, $kept -Force -ErrorAction SilentlyContinue
        }
    }

    Check 'A request naming an unreviewed file is rejected' {
        $fourth = Invoke-Preview
        $directory = New-Transfer
        [IO.File]::WriteAllBytes((Join-Path $directory 'plan.json'), $fourth.Bytes)
        $request = [ordered]@{ schemaVersion = 1; planId = $fourth.Plan['planId']; planDigest = $fourth.Digest; selected = @('e999')
            mode = 'AllSelected'; requestedBytes = $null; targetBytes = $fourth.Plan['targetBytes']; volumeId = $fourth.Plan['volumeId'] }
        [IO.File]::WriteAllText((Join-Path $directory 'request.json'), $serializer.Serialize($request))
        $run = Invoke-Engine @('-Manual', '-Drive', 'System', '-ExecutePlan', $directory, '-PlanDigest', $fourth.Digest)
        Assert-Equal 'Failed' $run.Result['status'] 'unknown selection fails'
        Assert-True ([IO.File]::Exists($b) -and [IO.File]::Exists($c)) 'nothing deleted'
    }
    Check 'An enrolled drive that is not connected is paused, never mapped to another volume' {
        $volumeId = '\\?\Volume{00000000-dead-beef-0000-000000000000}\|deadbeef|NTFS'
        $sha = [Security.Cryptography.SHA256]::Create()
        $key = 'Volume' + ([BitConverter]::ToString($sha.ComputeHash([Text.UTF8Encoding]::new($false).GetBytes($volumeId))).Replace('-', '').ToLowerInvariant()).Substring(0, 16)
        $profiles = [ordered]@{ version = 1; migratedFrom = $null; profiles = @([ordered]@{ key = $key; role = 'Extra'; volumeId = $volumeId
            displayName = 'Fixture USB'; mount = 'E:\'; enrolledUtc = '2026-12-12T00:00:00Z' }) }
        [IO.File]::WriteAllText((Join-Path $config 'drives.json'), $serializer.Serialize($profiles))
        $directory = New-Transfer
        $run = Invoke-Engine @('-Manual', '-WhatIf', '-Drive', $key, '-PlanDirectory', $directory)
        Assert-Equal 'Deferred' $run.Result['status'] "status ($($run.Result['stopReason']))"
        Assert-True ($run.Result['stopReason'] -match 'not connected') 'reason names the missing drive'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $directory 'plan.json'))) 'no plan is issued'
        $unknown = Invoke-Engine @('-Manual', '-WhatIf', '-Drive', 'Volume0000000000000000', '-PlanDirectory', (New-Transfer))
        Assert-Equal 'Failed' $unknown.Result['status'] 'an unenrolled key fails closed'
    }

    Check 'A run while another DiskJanitor session holds the lock reports Busy and deletes nothing' {
        $preview = Invoke-Preview
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $mutex = [Threading.Mutex]::new($false, 'Global\DiskJanitor-' + $sid)
        $held = $mutex.WaitOne(0)
        try {
            Assert-True $held 'the harness holds the per-user lock'
            $paths = @($preview.Plan['entries'] | ForEach-Object { $_['path'] })
            $run = Invoke-Execute $preview $paths
            Assert-Equal 'Busy' $run.Result['status'] 'concurrent run is busy'
            foreach ($path in $paths) { Assert-True ([IO.File]::Exists($path)) "kept $path" }
        } finally { if ($held) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
    }

    Check 'The legacy D: run switch is refused' {
        $run = Invoke-Engine @('-RunDataDrive', ('A' * 64)) -WithoutFixture
        Assert-True ($run.ExitCode -ne 0 -and $run.Output -match 'reviewed cleanup plans') "message ($($run.Output))"
    }
} finally {
    if ([IO.Directory]::Exists($fixture)) { Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "End-to-end checks failed: $failures"
exit $failures
