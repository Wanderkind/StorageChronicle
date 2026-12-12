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
}
'@
function Test-Launch([hashtable]$Values) {
    $stored = [Collections.Generic.Dictionary[string, object]]::new()
    foreach ($key in $Values.Keys) { $stored[$key] = [string]$Values[$key] }
    [bool]$anyEnabled.Invoke($null, @([string[]]@($stored.Keys), [FakeRegistryReader]::For($stored)))
}
Check 'launcher skips PowerShell when every drive is off' (-not (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:480'; Volume0123456789abcdefSchedule = '0:30' }))
Check 'launcher keeps the historical default for missing System and Data values' (Test-Launch @{})
Check 'launcher starts for an enabled enrolled drive' (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:30'; Volume0123456789abcdefSchedule = '1:60' })
Check 'launcher ignores unrelated values' (-not (Test-Launch @{ SystemSchedule = '0:30'; DataSchedule = '0:30'; OtherSchedule = '1:30'; VolumeXSchedule = '1:30' }))
Check 'launcher treats invalid schedules as off' (-not (Test-Launch @{ SystemSchedule = '1:0'; DataSchedule = '1:1441' }))

function New-FakeRegistry([hashtable]$Values) {
    $store = @{} + $Values
    $writes = [Collections.Generic.List[string]]::new()
    $registry = [pscustomobject]@{ Store = $store; Writes = $writes }
    $registry | Add-Member ScriptMethod GetValue { param($name, $default) if ($this.Store.ContainsKey($name)) { $this.Store[$name] } else { $default } }
    $registry | Add-Member ScriptMethod SetValue { param($name, $value, $kind) $this.Store[$name] = [long]$value; $this.Writes.Add($name) }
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
        $expectedWrites = @(if ($systemOn) { 'SystemLastAutomaticCheck=4' }; if ($dataOn) { 'DataLastAutomaticCheck=2' }; "${extra}LastAutomaticCheck=4")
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

Remove-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue
Write-Host "Scheduling checks failed: $failures"
exit $failures
