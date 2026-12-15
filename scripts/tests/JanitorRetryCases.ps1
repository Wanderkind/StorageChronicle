#Requires -Version 5.1
# Shared by Test-JanitorScheduling and the .NET reader parity tests. No real drives or registry.
param([string]$ExportGroup)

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

function Get-JanitorRetryCases([ValidateSet('R13','R14','R15')][string]$Group) {
    $caseTime = [datetime]::new(2026,12,16,10,0,0,[DateTimeKind]::Utc)
    $caseSession = $caseTime.AddDays(-1)
    $face = [char]::ConvertFromUtf32(0x1f600)
    $bad = [string][char]0xd800
    $replacement = [char]0xfffd
    $cases = switch ($Group) {
        'R13' {
            @{ Name='cut'; Message=('x' * 299) + $face + ' tail'; Visible=('x' * 299) + $face + '...' }
            @{ Name='control'; Message='ok ' + $face; Visible='ok ' + $face }
            @{ Name='unpaired'; Message='a' + $bad + 'b' + [char]0xdc00; Visible='a' + $replacement + 'b' + $replacement }
            @{ Name='external damage'; Damage=$true; Paused=$true }
        }
        'R14' {
            # The root consumes one level. Use empty innermost arrays to test opening the container itself.
            @{ Name='depth 32'; Extra=('[' * 31) + (']' * 31) }
            @{ Name='depth 33'; Extra=('[' * 32) + (']' * 32); Paused=$true }
            @{ Name='finite'; Extra='1e308' }
            @{ Name='positive overflow'; Extra='1e400'; Paused=$true }
            @{ Name='negative overflow'; Extra='-1e400'; Paused=$true }
        }
        'R15' {
            @{ Name='untouched' }
            @{ Name='same values'; Save=$true }
            @{ Name='off then on'; Save=$true; Toggle=$true }
        }
    }
    foreach ($case in $cases) {
        $fixture = New-FakeRegistry @{ SystemSchedule='1:480'; DataSchedule='0:480' }
        $failureText = if ($case.Message) { $case.Message } else { 'fixture timeout' }
        $null = Invoke-DiskJanitorDispatch $fixture { $caseTime } { $caseSession } {
            throw [TimeoutException]::new($failureText)
        } -WriteLog {}
        $raw = $fixture.Store.SystemScheduleState
        if (-not $raw -or -not $fixture.Store.SystemNextRetry) { throw "Failed to seed $Group $($case.Name)" }
        if ($case.Extra) { $raw = '{"extra":' + $case.Extra + ',' + $raw.Substring(1) }
        if ($case.Damage) { $raw = $raw.Replace('fixture timeout', $bad) }
        $fixture.Store.SystemScheduleState = $raw
        if ($case.Save) {
            # A 0.2.1 save never modifies ScheduleState or advances its generation.
            if ($case.Toggle) { $fixture.Store.SystemSchedule = '0:480' }
            $fixture.Store.SystemSchedule = '1:480'
            $fixture.Store.SystemLastAutomaticCheck = $caseTime.AddSeconds(30).ToFileTimeUtc()
            $fixture.Store.Remove('SystemNextRetry')
            $fixture.Store.Remove('SystemRetryCount')
        }
        $whenDue = $caseTime.AddMinutes(5)
        $snapshot = Get-DiskJanitorStatusSnapshot $fixture $caseSession $whenDue 3>$null
        $readOnly = $raw.Equals($fixture.Store.SystemScheduleState)
        $parsed = ConvertFrom-DiskJanitorScheduleStateJson $raw
        $visible = -not $case.Visible -or ($parsed.Valid -and
            $parsed.Record.attempt.reasonText.Equals($case.Visible) -and
            $parsed.Record.lastOutcome.Equals('Failed: ' + $case.Visible) -and
            $fixture.Store.SystemLastOutcome.Equals($parsed.Record.lastOutcome))
        $counts = foreach ($fast in $false,$true) {
            $copy = New-FakeRegistry $fixture.Store
            $seen = [Collections.Generic.List[datetime]]::new()
            foreach ($instant in $whenDue.AddTicks(-1),$whenDue,$whenDue) {
                $null = Invoke-DiskJanitorDispatch $copy { $instant } { $caseSession } {
                    param($d,$result)
                    $seen.Add($instant)
                    $result.outcome = 'NoAction'
                } -Quick:$fast -WriteLog {} 3>$null
            }
            if ($seen.Count -and $seen[0] -ne $whenDue) { throw 'Retry fired early' }
            $seen.Count
        }
        # Preserve every UTF-16 code unit, including deliberately unpaired surrogates.
        $bytes = [byte[]]::new(2 * $raw.Length)
        [Buffer]::BlockCopy($raw.ToCharArray(), 0, $bytes, 0, $bytes.Length)
        [pscustomobject]@{
            Name=$case.Name; Start=$caseTime.ToFileTimeUtc(); Raw=[Convert]::ToBase64String($bytes)
            Last=$fixture.Store.SystemLastAutomaticCheck; Paused=[bool]$case.Paused
            Expected=[int](-not ($case.Paused -or $case.Save)); Visible=$visible; ReadOnly=$readOnly
            State=$snapshot.System.State; Due=[int]($snapshot.Due -eq 'System')
            Normal=$counts[0]; Quick=$counts[1]
        }
    }
}

if ($ExportGroup) {
    . (Join-Path $PSScriptRoot '..\diskjanitor\DiskJanitorSchedule.ps1')
    ConvertTo-Json -InputObject @(Get-JanitorRetryCases $ExportGroup) -Compress
}
