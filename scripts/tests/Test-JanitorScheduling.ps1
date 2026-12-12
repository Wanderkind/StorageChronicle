#Requires -Version 5.1
<#
Scheduling tests with a fake registry, fake clock and fake engine. Compiles the windowless launcher
with the same compiler the installer uses and checks when it would start PowerShell, then drives the
dispatcher through every System/Data on/off combination plus an enrolled drive that is disconnected.
Never reads or writes HKCU, never registers tasks and never runs the engine. Exit code = failures.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$engineDirectory = Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'diskjanitor'
. (Join-Path $engineDirectory 'DiskJanitorSchedule.ps1')
# Every dispatch log line goes to a temporary folder, never to the repository's engine folder.
$logDirectory = Join-Path ([IO.Path]::GetTempPath()) ('sc-dispatch-' + [guid]::NewGuid().ToString('N'))
$DispatchLogDirectory = $logDirectory
# The compiled launcher stays loaded until this process ends, so earlier runs' copies are removed here.
Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Filter 'sc-launcher-*.dll' -File -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTimeUtc -lt [datetime]::UtcNow.AddMinutes(-10) } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
$failures = 0
function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name $Detail" }
}

# Launcher: compiled exactly as Install-DiskJanitor.ps1 compiles it.
$output = Join-Path ([IO.Path]::GetTempPath()) ('sc-launcher-' + [guid]::NewGuid().ToString('N') + '.dll')
Add-Type -Path (Join-Path $engineDirectory 'DiskJanitorLauncher.cs') -OutputAssembly $output -OutputType Library
$launcher = [Reflection.Assembly]::LoadFile($output).GetType('DiskJanitorLauncher')
$anyEnabled = $launcher.GetMethod('AnyScheduleEnabled', [Reflection.BindingFlags]'Static,NonPublic')
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic;
public static class FakeRegistryReader {
    public static Func<string, object> For(Dictionary<string, object> values) {
        return name => values.ContainsKey(name) ? values[name] : null;
    }
    // Simulates a value that exists but cannot be read.
    public static Func<string, object> Throwing(Dictionary<string, object> values, string unreadable) {
        return name => {
            if (name == unreadable) throw new System.Security.SecurityException("access denied (fake)");
            return values.ContainsKey(name) ? values[name] : null;
        };
    }
}
'@
function Test-Launch([hashtable]$Values, [string]$Unreadable) {
    $stored = [Collections.Generic.Dictionary[string, object]]::new()
    foreach ($key in $Values.Keys) { $stored[$key] = if ($Values[$key] -is [int]) { $Values[$key] } else { [string]$Values[$key] } }
    $reader = if ($Unreadable) { [FakeRegistryReader]::Throwing($stored, $Unreadable) } else { [FakeRegistryReader]::For($stored) }
    [bool]$anyEnabled.Invoke($null, @([string[]]@($stored.Keys), $reader))
}
Check 'launcher skips PowerShell when every drive is off' (-not (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:480'; Volume0123456789abcdefSchedule = '0:30' }))
# v0.2.1 task 4: MissingScheduleNeverStartsWorker. The historical expectation ("missing System and Data
# values mean on") is replaced: a missing, malformed, out-of-range or unreadable value never grants permission.
$vectors = [ordered]@{
    'absent values' = @{}
    'absent System value' = @{ DataSchedule = '0:30' }
    'malformed type (DWord)' = @{ SystemSchedule = 1; DataSchedule = 1 }
    'empty string' = @{ SystemSchedule = ''; DataSchedule = '' }
    'out-of-range interval' = @{ SystemSchedule = '1:0'; DataSchedule = '1:1441' }
    'stale retry without a schedule' = @{ SystemNextRetry = '1'; SystemRetryCount = '1' }
}
foreach ($name in $vectors.Keys) {
    Check "MissingScheduleNeverStartsWorker: launcher, $name" (-not (Test-Launch $vectors[$name]))
}
Check 'MissingScheduleNeverStartsWorker: launcher, unreadable value' (-not (Test-Launch @{ SystemSchedule = '1:30'; DataSchedule = '0:30' } 'SystemSchedule'))
Check 'MissingScheduleNeverStartsWorker: launcher still starts for one explicitly enabled drive' (Test-Launch @{ DataSchedule = '1:60' })
Check 'launcher starts for an enabled enrolled drive' (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:30'; Volume0123456789abcdefSchedule = '1:60' })
Check 'launcher ignores unrelated values' (-not (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:30'; OtherSchedule = '1:30'; VolumeXSchedule = '1:30' }))
Check 'launcher treats invalid schedules as off' (-not (Test-Launch @{ SystemSchedule = '1:0'; DataSchedule = '1:1441' }))

function New-FakeRegistry([hashtable]$Values) {
    $store = @{} + $Values
    $writes = [Collections.Generic.List[string]]::new()
    $registry = [pscustomobject]@{ Store = $store; Writes = $writes }
    $registry | Add-Member ScriptMethod GetValue { param($name, $default) if ($this.Store.ContainsKey($name)) { $this.Store[$name] } else { $default } }
    $registry | Add-Member ScriptMethod SetValue {
        param($name, $value, $kind)
        $this.Store[$name] = switch ([string]$kind) { 'QWord' { [long]$value } 'DWord' { [int]$value } default { [string]$value } }
        $this.Writes.Add($name)
    }
    $registry | Add-Member ScriptMethod DeleteValue { param($name, $throw) if ($this.Store.ContainsKey($name)) { $this.Store.Remove($name); $this.Writes.Add("-$name") } }
    $registry | Add-Member ScriptMethod GetValueNames { [string[]]@($this.Store.Keys) }
    return $registry
}

$signIn = [datetime]::new(2026, 12, 12, 5, 53, 0, [DateTimeKind]::Utc)
$extra = 'Volume0123456789abcdef'
foreach ($systemOn in $false, $true) {
    foreach ($dataOn in $false, $true) {
        $registry = New-FakeRegistry @{
            SystemSchedule = $(if ($systemOn) { '1:30' } else { '0:30' })
            DataSchedule = $(if ($dataOn) { '1:60' } else { '0:60' })
            "${extra}Schedule" = '1:30'
        }
        $runs = @{}
        $clock = [pscustomobject]@{ Now = $signIn }
        for ($minute = 0; $minute -le 120; $minute++) {
            $clock.Now = $signIn.AddMinutes($minute)
            $run = {
                param($Drive)
                if (-not $runs.ContainsKey($Drive)) { $runs[$Drive] = [Collections.Generic.List[string]]::new() }
                $runs[$Drive].Add($clock.Now.ToString('HH:mm'))
                if ($Drive -eq $extra) { throw 'drive not connected (fake engine)' }
            }.GetNewClosure()
            $null = Invoke-DiskJanitorDispatch $registry ({ $clock.Now }.GetNewClosure()) ({ $signIn }.GetNewClosure()) $run -Quick 2>$null
        }
        $name = "System=$systemOn Data=$dataOn"
        $systemRuns = if ($runs['System']) { $runs['System'] -join ',' } else { '' }
        $dataRuns = if ($runs['Data']) { $runs['Data'] -join ',' } else { '' }
        Check "$name system timing" ($systemRuns -eq $(if ($systemOn) { '06:23,06:53,07:23,07:53' } else { '' })) $systemRuns
        Check "$name data timing" ($dataRuns -eq $(if ($dataOn) { '06:53,07:53' } else { '' })) $dataRuns
        Check "$name disconnected drive runs on its own timer without blocking others" (($runs[$extra] -join ',') -eq '06:23,06:53,07:23,07:53') ($runs[$extra] -join ',')
        $writes = $registry.Writes | Group-Object | ForEach-Object { "$($_.Name)=$($_.Count)" }
        # v0.2.1: each attempt records its own attempt time, ID and outcome beside the timing anchor. These fake
        # checks report no outcome (or a non-transient failure), so they are failures with normal cadence.
        $dueCounts = [ordered]@{}
        if ($systemOn) { $dueCounts['System'] = 4 }
        if ($dataOn) { $dueCounts['Data'] = 2 }
        $dueCounts[$extra] = 4
        $expectedWrites = foreach ($due in $dueCounts.Keys) {
            foreach ($value in 'LastAttempt', 'LastAttemptId', 'LastAutomaticCheck', 'LastOutcome') { "$due$value=$($dueCounts[$due])" }
        }
        Check "$name writes only each due drive's own checkpoint" ((($writes | Sort-Object) -join ';') -eq (($expectedWrites | Sort-Object) -join ';')) ($writes -join ';')
        Check "$name never changes schedules" ($registry.Store['SystemSchedule'] -is [string] -and $registry.Store['DataSchedule'] -is [string])
    }
}

# Simultaneous due drives each run once per poll, in a stable order.
$registry = New-FakeRegistry @{ SystemSchedule = '1:30'; DataSchedule = '1:30'; "${extra}Schedule" = '1:30' }
$order = [Collections.Generic.List[string]]::new()
$ran = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(30) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure())
Check 'simultaneous due drives run once each in order' (($order -join ',') -eq "System,Data,$extra") ($order -join ',')
$again = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(30) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure())
Check 'a second poll in the same minute runs nothing' ($order.Count -eq 3)

# An enrolled drive without a schedule value is off; an invalid schedule pauses only that drive.
$registry = New-FakeRegistry @{ SystemSchedule = '1:30'; DataSchedule = 'bad'; "${extra}Schedule" = '0:30' }
$order.Clear()
$null = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(30) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure()) 2>$null 3>$null
Check 'invalid or disabled drives are skipped without affecting others' (($order -join ',') -eq 'System') ($order -join ',')

# Regression: the scheduled task passes plain script blocks that use the caller's own variable names
# ($signIn), exactly as DiskJanitorSchedule.ps1 -Dispatch does. They must not resolve to parameters.
$registry = New-FakeRegistry @{ SystemSchedule = '1:30'; DataSchedule = '0:30' }
$now = $signIn.AddMinutes(31)
$engine = [pscustomobject]@{ FullName = 'fake-engine' }
$calls = [Collections.Generic.List[string]]::new()
$null = Invoke-DiskJanitorDispatch $registry { $now } { $signIn } {
    param($Drive)
    $calls.Add("$($engine.FullName) $Drive")
}
Check 'the dispatcher works with the plain script blocks the task passes' (($calls -join ',') -eq 'fake-engine System') ($calls -join ',')
$dispatchSource = Get-Content -LiteralPath (Join-Path $engineDirectory 'DiskJanitorSchedule.ps1') -Raw
Check 'the task still passes { $signIn } as the sign-in source' ($dispatchSource -match 'Invoke-DiskJanitorDispatch \$registry \{ \[datetime\]::UtcNow \} \{ \$signIn \}')

# v0.2.1 task 4: the same vectors against the PowerShell dispatcher. No drive may run.
foreach ($name in $vectors.Keys) {
    $values = @{}
    foreach ($key in $vectors[$name].Keys) { $values[$key] = $vectors[$name][$key] }
    if ($values.ContainsKey('SystemNextRetry')) { $values['SystemNextRetry'] = $signIn.AddMinutes(1).ToFileTimeUtc(); $values['SystemRetryCount'] = 1 }
    $registry = New-FakeRegistry $values
    $order = [Collections.Generic.List[string]]::new()
    $null = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(600) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure()) 3>$null
    Check "MissingScheduleNeverStartsWorker: dispatcher, $name" ($order.Count -eq 0) ($order -join ',')
    if ($name -eq 'stale retry without a schedule') { Check 'MissingScheduleNeverStartsWorker: a stale retry is cleared' (-not $registry.Store.ContainsKey('SystemNextRetry')) }
}
$registry = New-FakeRegistry @{ SystemSchedule = '1:30' }
$registry | Add-Member ScriptMethod GetValue { param($name, $default) if ($name -eq 'SystemSchedule') { throw [Security.SecurityException]::new('denied (fake)') } elseif ($this.Store.ContainsKey($name)) { $this.Store[$name] } else { $default } } -Force
$order = [Collections.Generic.List[string]]::new()
$null = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(600) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure()) 3>$null
Check 'MissingScheduleNeverStartsWorker: dispatcher, unreadable value' ($order.Count -eq 0) ($order -join ',')
$registry = New-FakeRegistry @{ DataSchedule = '1:60' }
$order = [Collections.Generic.List[string]]::new()
$null = Invoke-DiskJanitorDispatch $registry ({ $signIn.AddMinutes(60) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({ param($Drive) $order.Add($Drive) }.GetNewClosure())
Check 'MissingScheduleNeverStartsWorker: only the explicitly enabled drive runs' (($order -join ',') -eq 'Data') ($order -join ',')

# v0.2.1 section 7: power, activity and cooldown decisions, extracted as side-effect-free functions and
# called by the engine. Readings come from Windows in the engine; here every boundary is fed directly.
$power = @(
    @{ Name = 'power status unavailable'; Args = @($false, 1, $true, [uint32]3600000); Expect = 'AC power status unavailable' },
    @{ Name = 'unknown AC line (255)'; Args = @($true, 255, $true, [uint32]3600000); Expect = 'AC power status unavailable' },
    @{ Name = 'battery'; Args = @($true, 0, $true, [uint32]3600000); Expect = 'running on battery' },
    @{ Name = 'idle time unavailable'; Args = @($true, 1, $false, [uint32]0); Expect = 'keyboard and mouse idle time unavailable' },
    @{ Name = 'active user (0 s idle)'; Args = @($true, 1, $true, [uint32]0); Expect = 'less than 10 minutes' },
    @{ Name = 'idle 9:59'; Args = @($true, 1, $true, [uint32]599999); Expect = 'less than 10 minutes' },
    @{ Name = 'idle exactly 10:00 on AC'; Args = @($true, 1, $true, [uint32]600000); Expect = '' },
    @{ Name = 'idle counter wrapped'; Args = @($true, 1, $true, [uint32]::MaxValue); Expect = 'less than 10 minutes' })
foreach ($case in $power) {
    $readings = $case.Args
    $reason = [string](Get-PowerDeferralReason @readings)
    $expected = [string]$case.Expect
    $ok = if ($expected.Length -gt 0) { $reason.Contains($expected) } else { $reason.Length -eq 0 }
    Check "power: $($case.Name)" $ok $reason
}
$now = [DateTimeOffset]::new(2026, 12, 12, 12, 0, 0, [TimeSpan]::Zero)
$stamp = { param($Offset) $now.Add($Offset).ToString('o', [Globalization.CultureInfo]::InvariantCulture) }
Check 'cooldown: never run' (-not (Get-CooldownReason '' $now 20GB 8GB))
Check 'cooldown: 23:59 after a run is still cooling down' ((Get-CooldownReason (& $stamp ([TimeSpan]::FromMinutes(-1439))) $now 20GB 8GB) -match '24-hour')
Check 'cooldown: exactly 24 h later is allowed' (-not (Get-CooldownReason (& $stamp ([TimeSpan]::FromHours(-24))) $now 20GB 8GB))
Check 'cooldown: below urgent the cooldown is 1 h' ((Get-CooldownReason (& $stamp ([TimeSpan]::FromMinutes(-59))) $now 7GB 8GB) -match '1-hour' -and
    -not (Get-CooldownReason (& $stamp ([TimeSpan]::FromMinutes(-60))) $now 7GB 8GB))
Check 'band: at the preventive trigger nothing runs' ((Get-DiskJanitorBand 14GB 8GB 14GB) -eq 'AboveTrigger')
Check 'band: just below preventive waits for power and idle' ((Get-DiskJanitorBand (14GB - 1) 8GB 14GB) -eq 'Preventive')
Check 'band: exactly at urgent is still preventive' ((Get-DiskJanitorBand 8GB 8GB 14GB) -eq 'Preventive')
Check 'band: below urgent runs at once' ((Get-DiskJanitorBand (8GB - 1) 8GB 14GB) -eq 'Urgent')
Check 'band: equal triggers leave no preventive band' ((Get-DiskJanitorBand (8GB - 1) 8GB 8GB) -eq 'Urgent' -and (Get-DiskJanitorBand 8GB 8GB 8GB) -eq 'AboveTrigger')
$engineSource = Get-Content -LiteralPath (Join-Path $engineDirectory 'Invoke-DiskJanitor.ps1') -Raw
Check 'the engine uses the tested decisions' ($engineSource -match 'Get-DiskJanitorBand \$freeAtGate' -and $engineSource -match 'Get-PowerDeferralReason \$powerKnown' -and
    $engineSource -match 'Get-CooldownReason' -and $engineSource -notmatch 'PreventivePowerDeferral\(\)')

# v0.2.1 task 4: install and upgrade record missing schedules as off and never change explicit values.
# (Simulation with a fake registry; real registration is verified in a disposable VM only.)
$registry = New-FakeRegistry @{}
$first = Initialize-DiskJanitorScheduleDefaults $registry
Check 'fresh install records System and Data as off' ((($first | Sort-Object) -join ',') -eq 'DataSchedule,SystemSchedule' -and $registry.Store['SystemSchedule'] -eq '0:30' -and $registry.Store['DataSchedule'] -eq '0:30')
$second = Initialize-DiskJanitorScheduleDefaults $registry
$third = Initialize-DiskJanitorScheduleDefaults $registry
Check 'upgrading twice changes nothing more' ($second.Count -eq 0 -and $third.Count -eq 0)
$registry = New-FakeRegistry @{ SystemSchedule = '1:45'; DataSchedule = 'bad'; "${extra}Schedule" = '1:60'; SystemLastAutomaticCheck = 7L }
$written = Initialize-DiskJanitorScheduleDefaults $registry
Check 'reinstall keeps explicit, invalid and enrolled schedules and checkpoints' ($written.Count -eq 0 -and $registry.Store['SystemSchedule'] -eq '1:45' -and
    $registry.Store['DataSchedule'] -eq 'bad' -and $registry.Store["${extra}Schedule"] -eq '1:60' -and $registry.Store['SystemLastAutomaticCheck'] -eq 7L)
$registry = New-FakeRegistry @{ SystemSchedule = '1:45' }
$written = Initialize-DiskJanitorScheduleDefaults $registry
Check 'a value missing after initial setup is recorded as off, others untouched' (($written -join ',') -eq 'DataSchedule' -and $registry.Store['SystemSchedule'] -eq '1:45' -and $registry.Store['DataSchedule'] -eq '0:30')
$installer = Get-Content -LiteralPath (Join-Path $engineDirectory 'Install-DiskJanitor.ps1') -Raw
Check 'the installer uses the shared default and never enables a schedule' ($installer -match 'Initialize-DiskJanitorScheduleDefaults' -and $installer -notmatch "'1:30'")

# v0.2.1 task 3: FailedDispatchDoesNotAdvanceSuccess. Two drives are due; the first throws a transient
# error and the second completes a no-action check. Each runs exactly once, the failure stays visible in
# the persisted log and registry, no success is recorded for it, and it gets a bounded retry instead of
# waiting a full interval.
if ([IO.Directory]::Exists($logDirectory)) { [IO.Directory]::Delete($logDirectory, $true) } # start this check with an empty log
try {
    $registry = New-FakeRegistry @{ SystemSchedule = '1:30'; DataSchedule = '1:30' }
    $calls = @{ System = 0; Data = 0 }
    $now = $signIn.AddMinutes(30)
    $result = Invoke-DiskJanitorDispatch $registry ({ $now }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({
        param($Drive)
        $calls[$Drive]++
        if ($Drive -eq 'System') { throw [IO.IOException]::new('the engine file is locked (fake)') }
        @{ outcome = 'NoAction'; reason = 'D: is at or above its trigger (fake)'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'FailedDispatchDoesNotAdvanceSuccess: each due drive runs exactly once' ($calls.System -eq 1 -and $calls.Data -eq 1) "System=$($calls.System) Data=$($calls.Data)"
    Check 'FailedDispatchDoesNotAdvanceSuccess: no success is recorded for the failed drive' (-not $registry.Store.ContainsKey('SystemLastSuccessfulCheck'))
    Check 'FailedDispatchDoesNotAdvanceSuccess: the succeeding drive records its success' ($registry.Store['DataLastSuccessfulCheck'] -is [long])
    Check 'FailedDispatchDoesNotAdvanceSuccess: separate outcomes' ([string]$registry.Store['SystemLastOutcome'] -match '^Failed' -and [string]$registry.Store['DataLastOutcome'] -match '^NoAction') "$($registry.Store['SystemLastOutcome']) / $($registry.Store['DataLastOutcome'])"
    Check 'FailedDispatchDoesNotAdvanceSuccess: a transient failure retries in 5 minutes, not a full interval' ($registry.Store['SystemNextRetry'] -eq $now.AddMinutes(5).ToFileTimeUtc()) "$($registry.Store['SystemNextRetry'])"
    $log = if ([IO.File]::Exists((Join-Path $logDirectory 'dispatcher.log'))) { [IO.File]::ReadAllText((Join-Path $logDirectory 'dispatcher.log')) } else { '' }
    Check 'FailedDispatchDoesNotAdvanceSuccess: the persisted log keeps the failure' ($log -match 'System: .*Failed' -and $log -match 'Data: .*NoAction' -and $log -notmatch 'Checked: System') $log
    $typed = @($result | Where-Object { $_.Drive -eq 'System' })
    Check 'FailedDispatchDoesNotAdvanceSuccess: typed per-drive results' ($typed.Count -eq 1 -and $typed[0].Outcome -eq 'Failed' -and $typed[0].RetryEligible -and $typed[0].AttemptId) ($result | Out-String)

    # Polls once a minute from $From to $To minutes after sign-in and returns the minutes with an attempt.
    function Invoke-Polls($Registry, [int]$From, [int]$To, [scriptblock]$Engine) {
        $attempts = [Collections.Generic.List[int]]::new()
        $clock = [pscustomobject]@{ Now = $signIn }
        for ($minute = $From; $minute -le $To; $minute++) {
            $clock.Now = $signIn.AddMinutes($minute)
            $tick = $minute
            $run = { param($Drive, $Result) $attempts.Add($tick); & $Engine $Drive $Result }.GetNewClosure()
            $null = Invoke-DiskJanitorDispatch $Registry ({ $clock.Now }.GetNewClosure()) ({ $signIn }.GetNewClosure()) $run -Quick 2>$null
        }
        return ,$attempts
    }
    $transient = { param($Drive) throw [IO.IOException]::new('locked (fake)') }
    $fine = { param($Drive) @{ outcome = 'NoAction'; reason = 'fine'; deleted = $false } }

    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $attempts = Invoke-Polls $registry 0 170 $transient
    Check 'retries: one after 5 min, another 15 min later, then the normal cadence' (($attempts -join ',') -eq '60,65,80,140,145,160') ($attempts -join ',')
    Check 'retries: exhaustion clears the retry state' (-not $registry.Store.ContainsKey('SystemNextRetry') -or $registry.Store['SystemNextRetry'] -gt $signIn.AddMinutes(160).ToFileTimeUtc())

    $registry = New-FakeRegistry @{ SystemSchedule = '1:3'; DataSchedule = '0:60' }
    $attempts = Invoke-Polls $registry 0 30 $transient
    Check 'short interval: retries coalesce with the regular cadence, never more often' (($attempts -join ',') -eq '3,6,9,12,15,18,21,24,27,30') ($attempts -join ',')

    $registry = New-FakeRegistry @{ SystemSchedule = '1:1440'; DataSchedule = '0:60' }
    $attempts = Invoke-Polls $registry 0 3000 $fine
    Check 'long interval: one check a day' (($attempts -join ',') -eq '1440,2880') ($attempts -join ',')

    $registry = New-FakeRegistry @{ SystemSchedule = '1:30'; DataSchedule = '0:60' }
    $first = Invoke-Polls $registry 0 45 $fine
    $afterSleep = Invoke-Polls $registry 400 410 $fine
    Check 'sleep: one check on resume, no catch-up storm' (($first -join ',') -eq '30' -and ($afterSleep -join ',') -eq '400') "$($first -join ',') / $($afterSleep -join ',')"

    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $null = Invoke-Polls $registry 0 60 $transient
    Check 'disable: a pending retry exists first' ($registry.Store.ContainsKey('SystemNextRetry'))
    $registry.Store['SystemSchedule'] = '0:60'
    $attempts = Invoke-Polls $registry 61 70 $transient
    Check 'disable: no attempt and the obsolete retry is cleared' ($attempts.Count -eq 0 -and -not $registry.Store.ContainsKey('SystemNextRetry') -and -not $registry.Store.ContainsKey('SystemRetryCount'))
    $registry.Store['SystemSchedule'] = '1:60'
    $attempts = Invoke-Polls $registry 71 125 $fine
    Check 're-enable: no inherited retry; the next check follows the normal timing' (($attempts -join ',') -eq '120') ($attempts -join ',')

    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $turnOff = { param($Drive) $registry.Store['SystemSchedule'] = '0:60'; throw [IO.IOException]::new('locked (fake)') }.GetNewClosure()
    $null = Invoke-Polls $registry 0 60 $turnOff
    Check 'a schedule turned off during an attempt never gets a retry' (-not $registry.Store.ContainsKey('SystemNextRetry'))

    $registry = New-FakeRegistry @{ SystemSchedule = '0:60'; DataSchedule = '0:60'; "${extra}Schedule" = '1:60' }
    $attempts = Invoke-Polls $registry 0 125 { param($Drive) @{ outcome = 'Deferred'; reason = 'Not connected. Automatic checks are paused and history is kept.'; deleted = $false } }
    Check 'missing drive: a deferral keeps the normal cadence and is not a success' (($attempts -join ',') -eq '60,120' -and -not $registry.Store.ContainsKey("${extra}LastSuccessfulCheck") -and [string]$registry.Store["${extra}LastOutcome"] -match '^Deferred: Not connected') "$($attempts -join ',') $($registry.Store["${extra}LastOutcome"])"

    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $attempts = Invoke-Polls $registry 0 90 { param($Drive, $Result) $Result['deleted'] = $true; throw [IO.IOException]::new('failed after deleting (fake)') }
    Check 'a failure after a deletion is never replayed' (($attempts -join ',') -eq '60' -and -not $registry.Store.ContainsKey('SystemNextRetry')) ($attempts -join ',')

    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $partialRun = { param($Drive) @{ outcome = 'Partial'; reason = 'time limit'; deleted = $true } }
    $attempts = Invoke-Polls $registry 0 90 $partialRun
    Check 'a partial check is a failure without retry or success' (($attempts -join ',') -eq '60' -and -not $registry.Store.ContainsKey('SystemLastSuccessfulCheck') -and -not $registry.Store.ContainsKey('SystemNextRetry'))

    foreach ($case in @(
            @{ Name = 'no reported outcome'; Engine = { param($Drive) } },
            @{ Name = 'a non-zero exit'; Engine = { param($Drive) $global:LASTEXITCODE = 3; @{ outcome = 'NoAction'; deleted = $false } } },
            @{ Name = 'an authorization error'; Engine = { param($Drive) throw [UnauthorizedAccessException]::new('denied (fake)') } },
            @{ Name = 'a settings error'; Engine = { param($Drive) throw 'Settings rejected (fake)' } })) {
        $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
        $attempts = Invoke-Polls $registry 0 90 $case.Engine
        Check "$($case.Name) is never a success or a retry" (($attempts -join ',') -eq '60' -and -not $registry.Store.ContainsKey('SystemLastSuccessfulCheck') -and
            -not $registry.Store.ContainsKey('SystemNextRetry') -and [string]$registry.Store['SystemLastOutcome'] -match '^(Unknown|Failed)') "$($attempts -join ',') $($registry.Store['SystemLastOutcome'])"
    }

    # A crash after the attempt was recorded: the next polls do not retry it every minute.
    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60'; SystemLastAttempt = $signIn.AddMinutes(60).ToFileTimeUtc() }
    $attempts = Invoke-Polls $registry 61 125 $fine
    Check 'restart after an unfinished attempt waits for the normal timing' (($attempts -join ',') -eq '120') ($attempts -join ',')

    # The persisted log names each attempt and avoids the profile path.
    $registry = New-FakeRegistry @{ SystemSchedule = '1:60'; DataSchedule = '0:60' }
    $profileDirectory = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $null = Invoke-Polls $registry 0 60 ({ param($Drive) throw [IO.IOException]::new("locked: $profileDirectory\x.tmp") }.GetNewClosure())
    $log = [IO.File]::ReadAllText((Join-Path $logDirectory 'dispatcher.log'))
    Check 'the persisted log redacts the profile path' ($log -match '%USERPROFILE%' -and $log.IndexOf($profileDirectory, [StringComparison]::OrdinalIgnoreCase) -lt 0)
    Check 'the persisted log names the retry' ($log -match 'System: Regular attempt [0-9a-f]{32} Failed: .* Retry at ')
} finally { Remove-Item -LiteralPath $logDirectory -Recurse -Force -ErrorAction SilentlyContinue }

Remove-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue
Write-Host "Scheduling checks failed: $failures"
exit $failures
