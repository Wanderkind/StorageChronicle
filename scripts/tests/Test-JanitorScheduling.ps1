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
            "${due}ScheduleState=$($dueCounts[$due] * 2)"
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

    # Helper: clone a fake registry store by value (for crash-in-callback simulations).
    function Copy-FakeRegistryStore($Registry) {
        $copy = @{}
        foreach ($k in @($Registry.Store.Keys)) { $copy[$k] = $Registry.Store[$k] }
        return $copy
    }

    # --- v0.2.2 task 2 (Objective 1): InterruptedRetryCannotReplay ---
    $t0 = [datetime]::new(2026, 12, 14, 10, 0, 0, [DateTimeKind]::Utc)
    $signInDayBefore = $t0.AddDays(-1)
    $reg1 = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $reg1 ({ $t0 }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) {
        param($Drive, $Result)
        throw [TimeoutException]::new('transient timeout before deletion (fake)')
    } 2>$null
    Check 'InterruptedRetryCannotReplay: initial transient timeout schedules retry at T+5m' ($reg1.Store['SystemNextRetry'] -eq $t0.AddMinutes(5).ToFileTimeUtc()) "$($reg1.Store['SystemNextRetry'])"

    $crashState = @{ Entered = 0; Clone = $null }
    $null = Invoke-DiskJanitorDispatch $reg1 ({ $t0.AddMinutes(5) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result)
        $crashState.Entered++
        $Result['deleted'] = $true
        $crashState.Clone = Copy-FakeRegistryStore $reg1
        throw [TimeoutException]::new('later writes discarded by crash simulation')
    }.GetNewClosure()) 2>$null
    Check 'InterruptedRetryCannotReplay: retry callback ran at T+5m and captured pre-completion snapshot' ($crashState.Entered -eq 1 -and $null -ne $crashState.Clone)

    # Restore the in-callback clone into a fresh dispatcher (simulating sudden process loss after deletion).
    $freshReg = New-FakeRegistry $crashState.Clone
    $afterCrashCalls = [Collections.Generic.List[string]]::new()
    foreach ($offsetMin in 6, 7, 10, 20, 100, 484) {
        $pollTime = $t0.AddMinutes($offsetMin)
        $null = Invoke-DiskJanitorDispatch $freshReg ({ $pollTime }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
            param($Drive, $Result)
            $afterCrashCalls.Add($pollTime.ToString('HH:mm'))
            @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    Check 'InterruptedRetryCannotReplay: zero callbacks at T+6m and repeated polls before regular deadline' ($afterCrashCalls.Count -eq 0) ($afterCrashCalls -join ',')
    Check 'InterruptedRetryCannotReplay: no pending retry authorization remains' (-not $freshReg.Store.ContainsKey('SystemNextRetry'))
    Check 'InterruptedRetryCannotReplay: no false success recorded' (-not $freshReg.Store.ContainsKey('SystemLastSuccessfulCheck'))
    Check 'InterruptedRetryCannotReplay: recovered outcome is Interrupted without inventing removals' ([string]$freshReg.Store['SystemLastOutcome'] -match '^Interrupted:' -and [string]$freshReg.Store['SystemLastOutcome'] -notmatch 'Cleaned|removed \d+') "$($freshReg.Store['SystemLastOutcome'])"
    $recoveredJson = ConvertFrom-DiskJanitorScheduleStateJson ([string]$freshReg.Store['SystemScheduleState'])
    Check 'InterruptedRetryCannotReplay: attempt state persisted as Interrupted with retryEligible=false' ($recoveredJson.Valid -and $recoveredJson.Record.attempt.state -ceq 'Interrupted' -and -not $recoveredJson.Record.attempt.retryEligible -and $null -eq $recoveredJson.Record.retry)
    # At the next valid regular deadline (sign-in was 10:00 yesterday -> slots at 10:00, 18:00; attempt at 10:05 + 480m = 18:05), permit exactly one normal check.
    $regularTime = $t0.AddMinutes(485)
    $null = Invoke-DiskJanitorDispatch $freshReg ({ $regularTime }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result)
        $afterCrashCalls.Add($regularTime.ToString('HH:mm'))
        @{ outcome = 'NoAction'; reason = 'regular ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'InterruptedRetryCannotReplay: permits exactly one normal check at next regular deadline' ($afterCrashCalls.Count -eq 1 -and $afterCrashCalls[0] -eq '18:05') ($afterCrashCalls -join ',')

    # Objective 1 edge cases: claim write failure, 2nd retry crash, commit write failure, concurrent poller lock,
    # unaffected second drive, coincident regular deadline, and long sleep after interruption.
    $regClaimFail = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $regClaimFail | Add-Member ScriptMethod SetValue {
        param($name, $value, $kind)
        if ($name -eq 'SystemScheduleState') { throw [IO.IOException]::new('simulated claim write failure') }
        $this.Store[$name] = switch ([string]$kind) { 'QWord' { [long]$value } 'DWord' { [int]$value } default { [string]$value } }
        $this.Writes.Add($name)
    } -Force
    $claimFailCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regClaimFail ({ $t0 }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result) $claimFailCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective1: claim write failure aborts before invoking worker' ($claimFailCalls.Count -eq 0) "calls=$($claimFailCalls.Count)"

    # Crash on 2nd retry (ordinal 2, T+20m) after deletion.
    $regRetry2 = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '1:60' }
    $null = Invoke-DiskJanitorDispatch $regRetry2 ({ $t0 }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) {
        param($Drive, $Result)
        if ($Drive -eq 'System') { throw [TimeoutException]::new('transient 1 (fake)') }
        @{ outcome = 'NoAction'; reason = 'data ok'; deleted = $false }
    } 2>$null
    $null = Invoke-DiskJanitorDispatch $regRetry2 ({ $t0.AddMinutes(5) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient 2 (fake)')
    } 2>$null
    Check 'Objective1: 2nd retry scheduled at T+20m with ordinal 2' ($regRetry2.Store['SystemNextRetry'] -eq $t0.AddMinutes(20).ToFileTimeUtc() -and $regRetry2.Store['SystemRetryCount'] -eq 2)
    $crash2 = @{ Clone = $null; Entered = 0 }
    $null = Invoke-DiskJanitorDispatch $regRetry2 ({ $t0.AddMinutes(20) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result)
        $crash2.Entered++
        $Result['deleted'] = $true
        $crash2.Clone = Copy-FakeRegistryStore $regRetry2
        throw [TimeoutException]::new('crashed on 2nd retry')
    }.GetNewClosure()) 2>$null
    $freshReg2 = New-FakeRegistry $crash2.Clone
    $calls2 = @{ System = 0; Data = 0 }
    foreach ($offsetMin in 21, 35, 60, 120, 499) {
        $pt = $t0.AddMinutes($offsetMin)
        $null = Invoke-DiskJanitorDispatch $freshReg2 ({ $pt }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
            param($Drive, $Result) $calls2[$Drive]++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    Check 'Objective1: 2nd retry crash never replays early while unaffected Data keeps running' ($calls2.System -eq 0 -and $calls2.Data -ge 2) "System=$($calls2.System) Data=$($calls2.Data)"
    $null = Invoke-DiskJanitorDispatch $freshReg2 ({ $t0.AddMinutes(500) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result) $calls2[$Drive]++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective1: 2nd retry crash permits one normal check at T+500m' ($calls2.System -eq 1) "System=$($calls2.System)"

    # Long sleep after interruption: one check on resume, no catch-up storm.
    $freshSleep = New-FakeRegistry $crash2.Clone
    $sleepRuns = [Collections.Generic.List[int]]::new()
    foreach ($offsetMin in 21, 1500, 1501, 1505) {
        $pt = $t0.AddMinutes($offsetMin)
        $m = $offsetMin
        $null = Invoke-DiskJanitorDispatch $freshSleep ({ $pt }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
            param($Drive, $Result)
            if ($Drive -eq 'System') { $sleepRuns.Add($m) }
            @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    Check 'Objective1: long sleep after interruption runs once on resume without storm' (($sleepRuns -join ',') -eq '1500') ($sleepRuns -join ',')

    # Commit write failure on System does not block Data and leaves System to recover as Interrupted without replaying.
    $regCommitFail = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '1:480' }
    $commitFailCounter = @{ SysWrites = 0 }
    $regCommitFail | Add-Member ScriptMethod SetValue {
        param($name, $value, $kind)
        if ($name -eq 'SystemScheduleState') {
            $commitFailCounter.SysWrites++
            if ($commitFailCounter.SysWrites -eq 2) { throw [IO.IOException]::new('simulated commit write failure') }
        }
        $this.Store[$name] = switch ([string]$kind) { 'QWord' { [long]$value } 'DWord' { [int]$value } default { [string]$value } }
        $this.Writes.Add($name)
    } -Force
    $cfRuns = [Collections.Generic.List[string]]::new()
    $null = Invoke-DiskJanitorDispatch $regCommitFail ({ $t0 }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result) $cfRuns.Add($Drive); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective1: commit write failure on System still runs Data' (($cfRuns -join ',') -eq 'System,Data') ($cfRuns -join ',')
    $cfRuns.Clear()
    $null = Invoke-DiskJanitorDispatch $regCommitFail ({ $t0.AddMinutes(2) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result) $cfRuns.Add($Drive); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective1: commit write failure recovers as Interrupted on next poll without replaying' ($cfRuns.Count -eq 0 -and [string]$regCommitFail.Store['SystemLastOutcome'] -match '^Interrupted:') "$($cfRuns -join ',') $($regCommitFail.Store['SystemLastOutcome'])"

    # Concurrent poller skips when execution lock is already held and never disturbs live InProgress attempt.
    $regConcurrent = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $fakeExecLock = [pscustomobject]@{ Held = $false }
    $fakeExecLock | Add-Member ScriptMethod TryEnter { if ($this.Held) { return $false }; $this.Held = $true; return $true }
    $fakeExecLock | Add-Member ScriptMethod Exit { $this.Held = $false }
    $concurrentCalls = @{ Poller1 = 0; Poller2 = 0 }
    $null = Invoke-DiskJanitorDispatch $regConcurrent ({ $t0 }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
        param($Drive, $Result)
        $concurrentCalls.Poller1++
        $null = Invoke-DiskJanitorDispatch $regConcurrent ({ $t0.AddSeconds(10) }.GetNewClosure()) ({ $signInDayBefore }.GetNewClosure()) ({
            param($D2, $R2) $concurrentCalls.Poller2++; @{ outcome = 'NoAction'; reason = 'p2'; deleted = $false }
        }.GetNewClosure()) -ExecutionLock $fakeExecLock 2>$null
        @{ outcome = 'NoAction'; reason = 'p1 ok'; deleted = $false }
    }.GetNewClosure()) -ExecutionLock $fakeExecLock 2>$null
    Check 'Objective1: concurrent poller skips while execution lock is held and preserves Poller1 completion' ($concurrentCalls.Poller1 -eq 1 -and $concurrentCalls.Poller2 -eq 0 -and [string]$regConcurrent.Store['SystemLastOutcome'] -match '^NoAction: p1 ok') "p1=$($concurrentCalls.Poller1) p2=$($concurrentCalls.Poller2) out=$($regConcurrent.Store['SystemLastOutcome'])"

    # Coincident regular deadline supersedes a pending due retry and runs as Regular.
    $regCoincide = New-FakeRegistry @{ SystemSchedule = '1:5'; DataSchedule = '0:60' }
    $null = Invoke-DiskJanitorDispatch $regCoincide ({ $signIn.AddMinutes(5) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient (fake)')
    } 2>$null
    $coincideRes = Invoke-DiskJanitorDispatch $regCoincide ({ $signIn.AddMinutes(10) }.GetNewClosure()) ({ $signIn }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient again (fake)')
    } 2>$null
    $coincideParsed = ConvertFrom-DiskJanitorScheduleStateJson ([string]$regCoincide.Store['SystemScheduleState'])
    Check 'Objective1: coincident regular deadline supersedes due retry and resets ordinal' ($coincideParsed.Valid -and $coincideParsed.Record.attempt.reason -ceq 'Regular' -and $coincideParsed.Record.attempt.retryOrdinal -eq 0 -and $coincideParsed.Record.retry.ordinal -eq 1)

    # --- v0.2.2 task 3 (Objective 2): PreviousSessionRetryCannotBypassSignIn ---
    $sessionA = [datetime]::new(2026, 12, 13, 8, 0, 0, [DateTimeKind]::Utc)
    $failTimeA = $sessionA.AddMinutes(480) # 16:00
    $reg2 = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $reg2 ({ $failTimeA }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) {
        param($Drive, $Result)
        throw [TimeoutException]::new('transient in session A (fake)')
    } 2>$null
    Check 'PreviousSessionRetryCannotBypassSignIn: retry scheduled in session A' ($reg2.Store['SystemNextRetry'] -eq $failTimeA.AddMinutes(5).ToFileTimeUtc())

    $sessionB = [datetime]::new(2026, 12, 14, 9, 0, 0, [DateTimeKind]::Utc)
    $snapStale = Get-DiskJanitorStatusSnapshot $reg2 $sessionB $sessionB.AddSeconds(30)
    Check 'PreviousSessionRetryCannotBypassSignIn: status snapshot agrees stale session retry is not due' ($snapStale.Due -eq '' -and -not $snapStale.Unavailable)
    $sessionBCalls = [Collections.Generic.List[string]]::new()
    $null = Invoke-DiskJanitorDispatch $reg2 ({ $sessionB.AddSeconds(30) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result)
        $sessionBCalls.Add('S+30s')
        @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    $null = Invoke-DiskJanitorDispatch $reg2 ({ $sessionB.AddMinutes(479).AddSeconds(59) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result)
        $sessionBCalls.Add('S+479m59s')
        @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'PreviousSessionRetryCannotBypassSignIn: zero dispatches at S+30s and S+479m59s' ($sessionBCalls.Count -eq 0) ($sessionBCalls -join ',')
    $null = Invoke-DiskJanitorDispatch $reg2 ({ $sessionB.AddMinutes(480) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result)
        $sessionBCalls.Add('S+480m')
        @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'PreviousSessionRetryCannotBypassSignIn: first regular attempt runs at S+480m' (($sessionBCalls -join ',') -eq 'S+480m') ($sessionBCalls -join ',')

    # Objective 2 edge cases: future-due previous-session retry, same-session sleep/resume & lock/unlock,
    # unavailable sign-in evidence, backward clock jump, enrolled drive, unbound legacy NextRetry, 05:53 -> 06:23 -> 06:53.
    $regFutureStale = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $regFutureStale ({ $failTimeA }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient before fast relogin (fake)')
    } 2>$null
    # Session B signs in 2 minutes after failure (so Session A's retry due at fail+5m is AFTER Session B sign-in S!).
    $sessionBQuick = $failTimeA.AddMinutes(2)
    $quickCalls = [Collections.Generic.List[string]]::new()
    foreach ($offsetMin in 1, 3, 5, 10, 479) {
        $pt = $sessionBQuick.AddMinutes($offsetMin)
        $null = Invoke-DiskJanitorDispatch $regFutureStale ({ $pt }.GetNewClosure()) ({ $sessionBQuick }.GetNewClosure()) ({
            param($Drive, $Result) $quickCalls.Add("+$offsetMin"); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    Check 'Objective2: previous-session retry due AFTER new sign-in S is still rejected' ($quickCalls.Count -eq 0) ($quickCalls -join ',')
    $null = Invoke-DiskJanitorDispatch $regFutureStale ({ $sessionBQuick.AddMinutes(480) }.GetNewClosure()) ({ $sessionBQuick }.GetNewClosure()) ({
        param($Drive, $Result) $quickCalls.Add('+480'); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: full 480m waits after fast relogin then runs once' (($quickCalls -join ',') -eq '+480') ($quickCalls -join ',')

    # Same-session sleep/resume and lock/unlock preserve a valid retry (status snapshot does not consume it).
    $regSameSession = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $regSameSession ({ $failTimeA }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient same session (fake)')
    } 2>$null
    $snapValid = Get-DiskJanitorStatusSnapshot $regSameSession $sessionA $failTimeA.AddMinutes(5)
    Check 'Objective2: status snapshot reports valid same-session retry due without consuming it' ($snapValid.Due -eq 'System' -and $regSameSession.Store.ContainsKey('SystemNextRetry'))
    $sameSessionCalls = @{ Count = 0 }
    # Simulate sleep from +1m to +12m in the SAME sign-in session (signIn stays $sessionA).
    $null = Invoke-DiskJanitorDispatch $regSameSession ({ $failTimeA.AddMinutes(12) }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) ({
        param($Drive, $Result) $sameSessionCalls.Count++; @{ outcome = 'NoAction'; reason = 'resumed ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: same-session sleep/resume preserves valid retry and runs it once' ($sameSessionCalls.Count -eq 1 -and $regSameSession.Store.ContainsKey('SystemLastSuccessfulCheck')) "count=$($sameSessionCalls.Count)"

    # Unavailable / throwing sign-in evidence never dispatches and never consumes a pending retry.
    $regUnavail = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $regUnavail ({ $failTimeA }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient before unavail signIn (fake)')
    } 2>$null
    $unavailCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regUnavail ({ $failTimeA.AddMinutes(10) }.GetNewClosure()) { $null } ({
        param($Drive, $Result) $unavailCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    $null = Invoke-DiskJanitorDispatch $regUnavail ({ $failTimeA.AddMinutes(10) }.GetNewClosure()) { throw [InvalidOperationException]::new('no interactive session') } ({
        param($Drive, $Result) $unavailCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    $snapUnavail = Get-DiskJanitorStatusSnapshot $regUnavail $null $failTimeA.AddMinutes(10)
    Check 'Objective2: unavailable sign-in skips dispatch, keeps retry untouched, and reports Unavailable' ($unavailCalls.Count -eq 0 -and $regUnavail.Store.ContainsKey('SystemNextRetry') -and $snapUnavail.Unavailable -and $snapUnavail.Due -eq '')

    # Backward clock jump before sign-in never dispatches a retry.
    $backCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regUnavail ({ $sessionA.AddMinutes(-5) }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) ({
        param($Drive, $Result) $backCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: backward clock jump before sign-in never runs a retry' ($backCalls.Count -eq 0)

    # Enrolled drive session-bound retry is invalidated on new sign-in.
    $regEnrolledSess = New-FakeRegistry @{ SystemSchedule = '0:480'; DataSchedule = '0:480'; "${extra}Schedule" = '1:480' }
    $null = Invoke-DiskJanitorDispatch $regEnrolledSess ({ $failTimeA }.GetNewClosure()) ({ $sessionA }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('enrolled transient (fake)')
    } 2>$null
    $enrCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regEnrolledSess ({ $sessionB.AddSeconds(30) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result) $enrCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: enrolled drive retry from previous session is rejected at S+30s' ($enrCalls.Count -eq 0 -and -not $regEnrolledSess.Store.ContainsKey("${extra}NextRetry"))

    # Unbound legacy NextRetry (pre-v0.2.2) without ScheduleState is rejected and cleared; regular cadence preserved.
    $regLegacyRetry = New-FakeRegistry @{
        SystemSchedule = '1:480'; DataSchedule = '0:480'
        SystemNextRetry = $sessionB.AddSeconds(10).ToFileTimeUtc(); SystemRetryCount = 1
    }
    $legacyRetryCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regLegacyRetry ({ $sessionB.AddSeconds(30) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result) $legacyRetryCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: unbound legacy NextRetry is rejected and cleared' ($legacyRetryCalls.Count -eq 0 -and -not $regLegacyRetry.Store.ContainsKey('SystemNextRetry') -and -not $regLegacyRetry.Store.ContainsKey('SystemRetryCount'))
    $null = Invoke-DiskJanitorDispatch $regLegacyRetry ({ $sessionB.AddMinutes(480) }.GetNewClosure()) ({ $sessionB }.GetNewClosure()) ({
        param($Drive, $Result) $legacyRetryCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective2: legacy regular schedule still fires at S+480m' ($legacyRetryCalls.Count -eq 1)

    # Explicit v2 saved schedule: 05:53 sign-in with 30m -> first regular check 06:23, next 06:53.
    $reg0553 = New-FakeRegistry @{}
    $null = Save-DiskJanitorSchedule $reg0553 'System' $true 30 $signIn.AddDays(-1)
    $null = Save-DiskJanitorSchedule $reg0553 'Data' $false 30 $signIn.AddDays(-1)
    $runs0553 = [Collections.Generic.List[string]]::new()
    for ($m = 0; $m -le 70; $m++) {
        $pt = $signIn.AddMinutes($m)
        $null = Invoke-DiskJanitorDispatch $reg0553 ({ $pt }.GetNewClosure()) ({ $signIn }.GetNewClosure()) ({
            param($Drive, $Result) $runs0553.Add($pt.ToString('HH:mm')); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) -Quick 2>$null
    }
    Check 'Objective2: v2 schedule 05:53 sign-in + 30m runs at 06:23 then 06:53' (($runs0553 -join ',') -eq '06:23,06:53') ($runs0553 -join ',')

    # --- v0.2.2 task 4 (Objective 3): ScheduleSaveDuringAttemptInvalidatesRetry ---
    $tSaveBase = [datetime]::new(2026, 12, 14, 12, 0, 0, [DateTimeKind]::Utc)
    $signInSave = $tSaveBase.AddDays(-1)
    $reg3 = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $clock3 = [pscustomobject]@{ Now = $tSaveBase }
    $null = Invoke-DiskJanitorDispatch $reg3 ({ $clock3.Now }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $clock3.Now = $tSaveBase.AddSeconds(30)
        $null = Save-DiskJanitorSchedule $reg3 'System' $true 720 $clock3.Now
        $clock3.Now = $tSaveBase.AddSeconds(40)
        throw [TimeoutException]::new('transient failure after schedule changed (fake)')
    }.GetNewClosure()) 2>$null
    Check 'ScheduleSaveDuringAttemptInvalidatesRetry: no retry scheduled for T+5m' (-not $reg3.Store.ContainsKey('SystemNextRetry')) "$($reg3.Store['SystemNextRetry'])"
    $saveCalls = [Collections.Generic.List[string]]::new()
    foreach ($offsetMin in 5, 20, 480, 719) {
        $pTime = $tSaveBase.AddMinutes($offsetMin)
        $null = Invoke-DiskJanitorDispatch $reg3 ({ $pTime }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
            param($Drive, $Result)
            $saveCalls.Add("+$offsetMin")
            @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    Check 'ScheduleSaveDuringAttemptInvalidatesRetry: zero callbacks before full 720m from save' ($saveCalls.Count -eq 0) ($saveCalls -join ',')
    $due720 = $tSaveBase.AddSeconds(30).AddMinutes(720)
    $null = Invoke-DiskJanitorDispatch $reg3 ({ $due720 }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $saveCalls.Add('+720m30s')
        @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'ScheduleSaveDuringAttemptInvalidatesRetry: runs once at full 720m after save' (($saveCalls -join ',') -eq '+720m30s') ($saveCalls -join ',')

    # Objective 3 edge cases:
    # 1. Shortening interval (720 -> 30) during active attempt.
    $regShort = New-FakeRegistry @{ SystemSchedule = '1:720'; DataSchedule = '0:480' }
    $null = Invoke-DiskJanitorDispatch $regShort ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $null = Save-DiskJanitorSchedule $regShort 'System' $true 30 $tSaveBase.AddSeconds(30)
        throw [TimeoutException]::new('stale transient on shorten (fake)')
    }.GetNewClosure()) 2>$null
    $shortCalls = [Collections.Generic.List[string]]::new()
    foreach ($offsetMin in 5, 20, 29) {
        $pt = $tSaveBase.AddMinutes($offsetMin)
        $null = Invoke-DiskJanitorDispatch $regShort ({ $pt }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
            param($Drive, $Result) $shortCalls.Add("+$offsetMin"); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
        }.GetNewClosure()) 2>$null
    }
    $null = Invoke-DiskJanitorDispatch $regShort ({ $tSaveBase.AddSeconds(30).AddMinutes(30) }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result) $shortCalls.Add('+30m30s'); @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 2>$null
    Check 'Objective3: shortening 720->30 during attempt suppresses stale +5m retry and runs at save+30m' (($shortCalls -join ',') -eq '+30m30s' -and -not $regShort.Store.ContainsKey('SystemNextRetry')) ($shortCalls -join ',')

    # 2. Disable then re-enable with identical values (1:480 -> 0:480 -> 1:480) during attempt.
    $regToggle = New-FakeRegistry @{}
    $gInit = (Save-DiskJanitorSchedule $regToggle 'System' $true 480 $tSaveBase.AddHours(-10)).Generation
    $null = Save-DiskJanitorSchedule $regToggle 'Data' $false 480 $tSaveBase.AddHours(-10)
    $toggleGens = @{ Off = $null; On = $null }
    $toggleRes = Invoke-DiskJanitorDispatch $regToggle ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $toggleGens.Off = (Save-DiskJanitorSchedule $regToggle 'System' $false 480 $tSaveBase.AddSeconds(10)).Generation
        $toggleGens.On = (Save-DiskJanitorSchedule $regToggle 'System' $true 480 $tSaveBase.AddSeconds(20)).Generation
        throw [TimeoutException]::new('stale after disable/re-enable (fake)')
    }.GetNewClosure()) 2>$null
    Check 'Objective3: disable then re-enable with identical values rotates generation and rejects stale worker' ($gInit -cne $toggleGens.Off -and $toggleGens.Off -cne $toggleGens.On -and $toggleRes[0].Stale -and -not $regToggle.Store.ContainsKey('SystemNextRetry'))

    # 3. Identical-value re-save (1:480 -> 1:480) rotates generation and clears existing retry.
    $regIdent = New-FakeRegistry @{}
    $gA = (Save-DiskJanitorSchedule $regIdent 'System' $true 480 $tSaveBase.AddHours(-10)).Generation
    $null = Invoke-DiskJanitorDispatch $regIdent ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) {
        param($Drive, $Result) throw [TimeoutException]::new('transient before identical save (fake)')
    } 2>$null
    Check 'Objective3: retry exists before identical re-save' ($regIdent.Store.ContainsKey('SystemNextRetry'))
    $gB = (Save-DiskJanitorSchedule $regIdent 'System' $true 480 $tSaveBase.AddMinutes(1)).Generation
    Check 'Objective3: identical re-save rotates generation and clears pending retry' ($gA -cne $gB -and -not $regIdent.Store.ContainsKey('SystemNextRetry'))

    # 4. Stale worker outcomes across every terminal branch never overwrite newer schedule, anchor, outcome or success.
    $staleBranches = @(
        @{ Name = 'NoAction'; Fn = { param($D, $R) @{ outcome = 'NoAction'; reason = 'stale noaction'; deleted = $false } } },
        @{ Name = 'Cleaned'; Fn = { param($D, $R) @{ outcome = 'Cleaned'; reason = 'stale cleaned'; deleted = $true } } },
        @{ Name = 'Deferred'; Fn = { param($D, $R) @{ outcome = 'Deferred'; reason = 'stale deferred'; deleted = $false } } },
        @{ Name = 'Transient'; Fn = { param($D, $R) throw [IO.IOException]::new('stale transient') } },
        @{ Name = 'Permanent'; Fn = { param($D, $R) throw [UnauthorizedAccessException]::new('stale denied') } },
        @{ Name = 'Partial'; Fn = { param($D, $R) @{ outcome = 'Partial'; reason = 'stale partial'; deleted = $true } } }
    )
    foreach ($branch in $staleBranches) {
        $regBr = New-FakeRegistry @{}
        $null = Save-DiskJanitorSchedule $regBr 'System' $true 480 $tSaveBase.AddHours(-10)
        $regBr.Store['SystemLastOutcome'] = 'NoAction: prior outcome'
        $savedNew = @{ Gen = $null; Anchor = $tSaveBase.AddSeconds(15) }
        $brLogs = [Collections.Generic.List[string]]::new()
        $brRes = Invoke-DiskJanitorDispatch $regBr ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
            param($Drive, $Result)
            $savedNew.Gen = (Save-DiskJanitorSchedule $regBr 'System' $true 720 $savedNew.Anchor).Generation
            & $branch.Fn $Drive $Result
        }.GetNewClosure()) -WriteLog ({ param($L) $brLogs.Add($L) }.GetNewClosure()) 2>$null
        $afterBr = Read-DiskJanitorSchedule $regBr 'System'
        $logText = $brLogs -join "`n"
        Check "Objective3: stale $($branch.Name) leaves newer schedule/anchor/outcome/success intact and logs generation" (
            $brRes[0].Stale -and $afterBr.Generation -ceq $savedNew.Gen -and $afterBr.Minutes -eq 720 -and
            $afterBr.ScheduleState.anchorFileTimeUtc -eq $savedNew.Anchor.ToFileTimeUtc() -and
            -not $regBr.Store.ContainsKey('SystemLastSuccessfulCheck') -and
            -not $regBr.Store.ContainsKey('SystemNextRetry') -and
            ($logText -match 'stale Regular attempt [0-9a-f]{32} \(generation [0-9a-f]{32}\)')
        ) "stale=$($brRes[0].Stale) gen=$($afterBr.Generation) log=$logText"
    }

    # 5. Abandoned InProgress recovery from an older generation does not overwrite newer schedule/anchor/outcome.
    $regAbandOld = New-FakeRegistry @{}
    $null = Save-DiskJanitorSchedule $regAbandOld 'System' $true 480 $tSaveBase.AddHours(-10)
    $abandSnap = @{ Clone = $null; NewAnchor = $tSaveBase.AddSeconds(25); NewGen = $null }
    $null = Invoke-DiskJanitorDispatch $regAbandOld ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $abandSnap.NewGen = (Save-DiskJanitorSchedule $regAbandOld 'System' $true 720 $abandSnap.NewAnchor).Generation
        $abandSnap.Clone = Copy-FakeRegistryStore $regAbandOld
        throw [TimeoutException]::new('worker crashed after G2 saved')
    }.GetNewClosure()) 2>$null
    $regAbandRestored = New-FakeRegistry $abandSnap.Clone
    $null = Invoke-DiskJanitorDispatch $regAbandRestored ({ $tSaveBase.AddMinutes(2) }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) {
        param($Drive, $Result) @{ outcome = 'NoAction'; reason = 'should not run'; deleted = $false }
    } 2>$null
    $abandAfter = Read-DiskJanitorSchedule $regAbandRestored 'System'
    Check 'Objective3: abandoned old-generation InProgress never overwrites newer generation anchor or outcome' (
        $abandAfter.Generation -ceq $abandSnap.NewGen -and
        $abandAfter.ScheduleState.anchorFileTimeUtc -eq $abandSnap.NewAnchor.ToFileTimeUtc() -and
        -not $regAbandRestored.Store.ContainsKey('SystemLastOutcome')
    )

    # 6. Concurrent app instances: ExpectedGeneration conflict rejects stale save without overwriting newer save.
    $regConcSave = New-FakeRegistry @{}
    $g1 = (Save-DiskJanitorSchedule $regConcSave 'System' $true 60 $tSaveBase).Generation
    $g2 = (Save-DiskJanitorSchedule $regConcSave 'System' $true 120 $tSaveBase.AddSeconds(5) -ExpectedGeneration $g1).Generation
    $conflictThrew = $false
    try {
        $null = Save-DiskJanitorSchedule $regConcSave 'System' $false 30 $tSaveBase.AddSeconds(10) -ExpectedGeneration $g1
    } catch [InvalidOperationException] {
        $conflictThrew = $true
    }
    $concAfter = Read-DiskJanitorSchedule $regConcSave 'System'
    Check 'Objective3: concurrent app save with stale ExpectedGeneration fails without overwriting newer save' ($conflictThrew -and $concAfter.Generation -ceq $g2 -and $concAfter.Enabled -and $concAfter.Minutes -eq 120)

    # 7. Saving Data during System attempt does not invalidate System.
    $regTwoDrives = New-FakeRegistry @{}
    $sysG = (Save-DiskJanitorSchedule $regTwoDrives 'System' $true 480 $tSaveBase.AddHours(-10)).Generation
    $dataG = (Save-DiskJanitorSchedule $regTwoDrives 'Data' $true 60 $tSaveBase.AddMinutes(-10)).Generation
    $twoRes = Invoke-DiskJanitorDispatch $regTwoDrives ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $null = Save-DiskJanitorSchedule $regTwoDrives 'Data' $true 120 $tSaveBase.AddSeconds(10)
        throw [TimeoutException]::new('system transient while data saved (fake)')
    }.GetNewClosure()) 2>$null
    Check 'Objective3: saving Data does not invalidate System attempt or its bounded retry' (-not $twoRes[0].Stale -and $regTwoDrives.Store['SystemNextRetry'] -eq $tSaveBase.AddMinutes(5).ToFileTimeUtc() -and (Read-DiskJanitorSchedule $regTwoDrives 'Data').Generation -cne $dataG -and (Read-DiskJanitorSchedule $regTwoDrives 'System').Generation -ceq $sysG)

    # 8. Torn / inconsistent Schedule vs ScheduleState pauses drive and grants zero permission; explicit save recovers.
    $regTornEnable = New-FakeRegistry @{ SystemSchedule = '0:480'; DataSchedule = '0:480' }
    $tornStateJson = ConvertTo-DiskJanitorScheduleStateJson ([ordered]@{
        version = 2; scheduleBound = $true; enabled = $true; minutes = 480; generation = 'torn1'
        anchorFileTimeUtc = $tSaveBase.AddHours(-10).ToFileTimeUtc(); lastSuccessFileTimeUtc = $null; lastOutcome = $null; attempt = $null; retry = $null
    })
    $regTornEnable.Store['SystemScheduleState'] = $tornStateJson
    $tornRead1 = Read-DiskJanitorSchedule $regTornEnable 'System' 3>$null
    $tornCalls = @{ Count = 0 }
    $null = Invoke-DiskJanitorDispatch $regTornEnable ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result) $tornCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 3>$null
    Check 'Objective3: torn enable (Schedule=0:480 vs State=enabled) pauses drive and grants zero permission' ($tornRead1.State -eq 'Paused' -and -not $tornRead1.Enabled -and $tornCalls.Count -eq 0)

    $regTornDisable = New-FakeRegistry @{ SystemSchedule = '1:480'; DataSchedule = '0:480' }
    $regTornDisable.Store['SystemScheduleState'] = (ConvertTo-DiskJanitorScheduleStateJson ([ordered]@{
        version = 2; scheduleBound = $true; enabled = $false; minutes = 480; generation = 'torn2'
        anchorFileTimeUtc = $null; lastSuccessFileTimeUtc = $null; lastOutcome = $null; attempt = $null; retry = $null
    }))
    $tornRead2 = Read-DiskJanitorSchedule $regTornDisable 'System' 3>$null
    $null = Invoke-DiskJanitorDispatch $regTornDisable ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result) $tornCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 3>$null
    Check 'Objective3: torn disable (Schedule=1:480 vs State=disabled) pauses drive and grants zero permission' ($tornRead2.State -eq 'Paused' -and -not $tornRead2.Enabled -and $tornCalls.Count -eq 0)

    $regCorruptState = New-FakeRegistry @{ SystemSchedule = '1:480'; SystemScheduleState = '{not-json' }
    $corruptRead = Read-DiskJanitorSchedule $regCorruptState 'System' 3>$null
    $null = Invoke-DiskJanitorDispatch $regCorruptState ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result) $tornCalls.Count++; @{ outcome = 'NoAction'; reason = 'ok'; deleted = $false }
    }.GetNewClosure()) 3>$null
    Check 'Objective3: corrupted ScheduleState JSON pauses drive and grants zero permission' ($corruptRead.State -eq 'Paused' -and -not $corruptRead.Enabled -and $tornCalls.Count -eq 0)
    $recoveredSave = Save-DiskJanitorSchedule $regCorruptState 'System' $true 60 $tSaveBase 3>$null
    $afterRecover = Read-DiskJanitorSchedule $regCorruptState 'System'
    Check 'Objective3: explicit save cleanly recovers a corrupted ScheduleState' ($afterRecover.State -eq 'On' -and $afterRecover.Minutes -eq 60 -and $afterRecover.Generation -ceq $recoveredSave.Generation)

    # 9. Short settings lock is held during claim and commit, and RELEASED during worker execution so UI saves never block.
    $lockEvents = [Collections.Generic.List[string]]::new()
    $settingsLockObj = [pscustomobject]@{ Depth = 0; Events = $lockEvents }
    $settingsLockObj | Add-Member ScriptMethod Enter { if ($this.Depth -ne 0) { throw 're-entrant lock' }; $this.Depth++; $this.Events.Add('Enter') }
    $settingsLockObj | Add-Member ScriptMethod Exit { if ($this.Depth -ne 1) { throw 'unbalanced unlock' }; $this.Depth--; $this.Events.Add('Exit') }
    $regLockTest = New-FakeRegistry @{}
    $null = Save-DiskJanitorSchedule $regLockTest 'System' $true 480 $tSaveBase.AddHours(-10) -SettingsLock $settingsLockObj
    $null = Save-DiskJanitorSchedule $regLockTest 'Data' $false 480 $tSaveBase.AddHours(-10) -SettingsLock $settingsLockObj
    $lockEvents.Clear()
    $lockDuringWorker = @{ Depth = -1; SavedOk = $false }
    $null = Invoke-DiskJanitorDispatch $regLockTest ({ $tSaveBase }.GetNewClosure()) ({ $signInSave }.GetNewClosure()) ({
        param($Drive, $Result)
        $lockDuringWorker.Depth = $settingsLockObj.Depth
        # Saving under the same settings lock while the worker runs must succeed without blocking or deadlocking.
        $null = Save-DiskJanitorSchedule $regLockTest 'System' $true 720 $tSaveBase.AddSeconds(15) -SettingsLock $settingsLockObj
        $lockDuringWorker.SavedOk = $true
        throw [TimeoutException]::new('transient after unlocked save')
    }.GetNewClosure()) -SettingsLock $settingsLockObj 2>$null
    Check 'Objective3: settings lock is released during worker so concurrent UI save never blocks and stale commit is rejected' (
        $lockDuringWorker.Depth -eq 0 -and $lockDuringWorker.SavedOk -and $settingsLockObj.Depth -eq 0 -and
        -not $regLockTest.Store.ContainsKey('SystemNextRetry') -and (Read-DiskJanitorSchedule $regLockTest 'System').Minutes -eq 720
    ) "depth=$($lockDuringWorker.Depth) saved=$($lockDuringWorker.SavedOk)"
} finally { Remove-Item -LiteralPath $logDirectory -Recurse -Force -ErrorAction SilentlyContinue }

Remove-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue
Write-Host "Scheduling checks failed: $failures"
exit $failures
