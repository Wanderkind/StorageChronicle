#Requires -Version 5.1
<#
T03 review findings R5-R6 and R8: recording priority after Windows reassigns drive letters, enrolled
drive settings that cannot be loaded, and drives already waiting to write when the selection changes.
Dot-sourced by Test-DashboardUi.ps1 after
DashboardHistoryCases.ps1 and DashboardHistoryReviewCases.ps1, whose helpers it uses.

Every case runs in its own New-JanitorSandbox sandbox with a temporary database. Drive lookups,
probes, readings and the clock are scripted. In the R6 case the drives are not scripted: they come
from the sandbox's own config\drives.json through the app's production loader, and only the volume
query is scripted. Ordering is observed through gates with bounded waits, and every hold is removed
in cleanup. This file stays ASCII for Windows PowerShell 5.1.
#>

function Remove-HistoryGates([string]$Sandbox) {
    $folder = Join-Path $Sandbox 'dashboard-gates'
    if (Test-Path -LiteralPath $folder) { Get-ChildItem -LiteralPath $folder -Filter '*.hold' | Remove-Item -Force -ErrorAction SilentlyContinue }
}

function Get-HistoryFixtureLog([string]$Sandbox) {
    $path = Join-Path $Sandbox 'dashboard-fixture.log'
    if (Test-Path -LiteralPath $path) { return @(Get-Content -LiteralPath $path) }
    return @()
}

# R5. Two enrolled USB drives whose letters were swapped since enrollment, and other cases where the
# letter stored at enrollment says nothing about where a drive is now.
function Invoke-ReassignedDriveLettersKeepPriority {
    $driveC = 'C:\'; $driveE = 'E:\'; $driveF = 'F:\'; $driveG = 'G:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $cap = 64 * $HistoryGiB
        Invoke-SqliteFixture $database @(
            (New-HistorySeed $driveE $t.AddDays(-1) (40 * $HistoryGiB) $cap), (New-HistorySeed $driveF $t.AddDays(-1) (41 * $HistoryGiB) $cap),
            (New-HistorySeed $driveC $t.AddDays(-1) (20 * $HistoryGiB) (500 * $HistoryGiB)), (New-HistorySeed $driveG $t.AddDays(-1) (42 * $HistoryGiB) $cap))
        function Reading([int]$Gib) { @{ free = $Gib * $HistoryGiB; capacity = $cap } }
        $steps = @(
            (New-HistoryStep $t @{ 'E:\' = (Reading 50); 'F:\' = (Reading 60) }),                                           # 0 swapped letters
            (New-HistoryStep $t.AddHours(1) @{ 'C:\' = (Reading 30); 'G:\' = (Reading 55); 'E:\' = @{ free = 1; capacity = 2 } }), # 1 moved to a letter no profile mentions
            (New-HistoryStep $t.AddHours(2) @{ 'C:\' = (Reading 31); 'F:\' = (Reading 61) }),                               # 2 selection during a held lookup
            (New-HistoryStep $t.AddHours(3) @{ 'C:\' = (Reading 32); 'E:\' = (Reading 52); 'F:\' = (Reading 62) }),           # 3 selection with several probes pending
            (New-HistoryStep $t.AddHours(4) @{ 'C:\' = (Reading 33); 'E:\' = @{ unavailable = 'the device is not ready' } }), # 4 selected drive cannot be measured
            (New-HistoryStep $t.AddHours(5) @{ 'C:\' = (Reading 34); 'E:\' = @{ free = 1; capacity = 2 } }),                  # 5 selected drive cannot be located
            (New-HistoryStep $t.AddHours(6) @{ 'C:\' = (Reading 35); 'F:\' = (Reading 63) }))                               # 6 two profiles at the selected mount
        $usbA = @{ name = 'USB A'; mount = $driveE; lookup = $driveF }   # enrolled as E:, now F:
        $usbB = @{ name = 'USB B'; mount = $driveF; lookup = $driveE }   # enrolled as F:, now E:
        Write-HistoryFixture $sandbox @() $steps 0 @($usbA, $usbB)
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        $record = FindId $window 'RecordButton'
        $invoke = $record.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        function Rows([string]$Drive) { Get-HistoryRows $database $Drive }
        function Feedback([string]$Key) { (Get-HistoryStatus $window 'RecordFeedbackText')[$Key] }
        function Start-Recording([string[]]$Gates) {
            foreach ($gate in $Gates) { Set-HistoryGate $sandbox $gate }
            $state = [pscustomobject]@{ Seq = [int](Feedback 'seq'); C = (Rows $driveC); E = (Rows $driveE); F = (Rows $driveF); G = (Rows $driveG) }
            $invoke.Invoke()
            return $state
        }
        function Wait-Shown([string]$Drive, [int]$Before) {
            Wait-History { (Rows $Drive) -eq $Before + 1 -and (Feedback 'shown') -eq "m:$(Get-HistoryMaxRow $database $Drive)" } "the committed $Drive reading to be shown"
        }
        function Complete-Recording([string]$Label, $State, [string]$Text, [int]$Saved, [int]$Attempted) {
            Wait-History { [int](Feedback 'seq') -gt $State.Seq } 'the recording to finish'
            $feedback = Get-HistoryFeedback $window
            Check "$Label`: one final feedback for the whole request" ($feedback.Status['state'] -eq 'Displayed' -and $feedback.Status['saved'] -eq "$Saved" -and
                $feedback.Status['attempted'] -eq "$Attempted" -and [int]$feedback.Status['seq'] -eq $State.Seq + 1 -and $feedback.Text -eq $Text) "$($feedback.Text) | $($feedback.Raw)"
            Check "$Label`: Record works again" $record.Current.IsEnabled
        }

        # 1. Swapped letters with E: on screen: USB B, now at E:, must reach its write while F: is still held.
        Select-HistoryDrive $window $driveE
        $run = Start-Recording @('probe-E', 'probe-F', 'write-E', 'write-F')
        Wait-HistoryGate $sandbox 'probe-E'
        Wait-HistoryGate $sandbox 'probe-F'
        Clear-HistoryGate $sandbox 'probe-E'
        Wait-HistoryGate $sandbox 'write-E'
        Check 'R5 swapped letters: E: reaches its write while F: is still held at its probe' ((Test-HistoryGateReached $sandbox 'write-E') -and
            -not (Test-HistoryGateReached $sandbox 'write-F') -and (Rows $driveE) -eq $run.E -and (Rows $driveF) -eq $run.F)
        Clear-HistoryGate $sandbox 'write-E'
        Wait-Shown $driveE $run.E
        $null = Test-HistoryView $window 'R5 swapped letters: E: shown while F: is held' $driveE 2 $t (50 * $HistoryGiB) $database
        $during = Get-HistoryFeedback $window
        $refused = $false
        try { $invoke.Invoke() } catch { $refused = $true }
        Check 'R5 swapped letters: F: is unchanged and the request is still running' ((Rows $driveF) -eq $run.F -and $during.Status['state'] -eq 'Recording' -and
            $during.Status['finished'] -eq '1' -and [int]$during.Status['seq'] -eq $run.Seq -and -not (Test-HistoryGateReached $sandbox 'write-F') -and
            $during.Text -eq "$(Format-HistorySaved $driveE $t (50 * $HistoryGiB)). Still recording other drives$HistoryEllipsis") "$($during.Text) | $($during.Raw)"
        Check 'R5 swapped letters: a repeated activation is refused while the request runs' ((-not $record.Current.IsEnabled) -and $refused)
        Write-Host ("R5 evidence while F: is held: chart {0}; newest stored E: row m:{1}; E: rows {2}; F: rows {3} (unchanged); feedback {4}." -f
            ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestUtc.*', ''), (Get-HistoryMaxRow $database $driveE), (Rows $driveE), (Rows $driveF), $during.Raw)
        Clear-HistoryGate $sandbox 'probe-F'
        Clear-HistoryGate $sandbox 'write-F'
        Complete-Recording 'R5 swapped letters' $run "$(Format-HistorySaved $driveE $t (50 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Check 'R5 swapped letters: exactly one new row per drive' ((Rows $driveE) -eq $run.E + 1 -and (Rows $driveF) -eq $run.F + 1 -and (Get-HistoryTotalRows $database) -eq 6) "E=$(Rows $driveE) F=$(Rows $driveF)"
        Select-HistoryDrive $window $driveF
        $null = Test-HistoryView $window 'R5 swapped letters: F: afterwards' $driveF 2 $t (60 * $HistoryGiB) $database

        # 2. A drive now at G:, a letter no profile mentions, is on screen. It goes first; C: waits for it.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, @{ name = 'USB A'; mount = $driveE; lookup = $driveG })
        Select-HistoryDrive $window $driveG
        $run = Start-Recording @('probe-G', 'write-C')
        Wait-HistoryGate $sandbox 'probe-G'
        Clear-HistoryGate $sandbox 'probe-G'
        Wait-Shown $driveG $run.G
        Wait-HistoryGate $sandbox 'write-C'
        $null = Test-HistoryView $window 'R5 unmentioned letter: G: shown while C: is held' $driveG 2 $t.AddHours(1) (55 * $HistoryGiB) $database
        Check 'R5 unmentioned letter: C: has stored nothing yet and the request is still running' ((Rows $driveC) -eq $run.C -and (Feedback 'state') -eq 'Recording')
        Clear-HistoryGate $sandbox 'write-C'
        Complete-Recording 'R5 unmentioned letter' $run "$(Format-HistorySaved $driveG $t.AddHours(1) (55 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Check 'R5 unmentioned letter: the letter stored at enrollment was never probed or recorded' ((Rows $driveE) -eq $run.E -and
            @(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -eq 'probe E:\' }).Count -eq 1) "E=$(Rows $driveE) probes=$(@(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -eq 'probe E:\' }).Count)"

        # 3. The selection moves to F: while the lookup that will resolve to F: is still held.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, $usbA)
        Select-HistoryDrive $window $driveC
        $run = Start-Recording @('resolve-E', 'probe-C', 'write-C')
        Wait-HistoryGate $sandbox 'resolve-E'
        Wait-HistoryGate $sandbox 'probe-C'
        Select-HistoryDrive $window $driveF
        Clear-HistoryGate $sandbox 'probe-C'
        Clear-HistoryGate $sandbox 'resolve-E'
        Wait-Shown $driveF $run.F
        Wait-HistoryGate $sandbox 'write-C'
        $null = Test-HistoryView $window 'R5 selection during a held lookup: F: shown first' $driveF 3 $t.AddHours(2) (61 * $HistoryGiB) $database
        Check 'R5 selection during a held lookup: C:, selected at the start, has stored nothing yet' ((Rows $driveC) -eq $run.C -and (Feedback 'state') -eq 'Recording')
        Clear-HistoryGate $sandbox 'write-C'
        Complete-Recording 'R5 selection during a held lookup' $run "$(Format-HistorySaved $driveF $t.AddHours(2) (61 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Check 'R5 selection during a held lookup: the selection is kept and each drive stored one row' ((Get-SelectedHistoryDrive $window) -eq $driveF -and
            (Rows $driveC) -eq $run.C + 1 -and (Rows $driveF) -eq $run.F + 1)

        # 4. Three probes pending; the selection moves from C: to E:. C: and F: answer first and must wait for E:.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, $usbB, $usbA)
        Select-HistoryDrive $window $driveC
        $run = Start-Recording @('probe-C', 'probe-E', 'probe-F', 'write-C', 'write-F')
        foreach ($gate in 'probe-C', 'probe-E', 'probe-F') { Wait-HistoryGate $sandbox $gate }
        Select-HistoryDrive $window $driveF
        Select-HistoryDrive $window $driveE
        Clear-HistoryGate $sandbox 'probe-C'
        Clear-HistoryGate $sandbox 'probe-F'
        Clear-HistoryGate $sandbox 'probe-E'
        Wait-Shown $driveE $run.E
        $null = Test-HistoryView $window 'R5 several probes pending: the last selection, E:, is shown first' $driveE 3 $t.AddHours(3) (52 * $HistoryGiB) $database
        Check 'R5 several probes pending: C: and F: have stored nothing yet' ((Rows $driveC) -eq $run.C -and (Rows $driveF) -eq $run.F -and (Feedback 'state') -eq 'Recording')
        Clear-HistoryGate $sandbox 'write-C'
        Clear-HistoryGate $sandbox 'write-F'
        Complete-Recording 'R5 several probes pending' $run "$(Format-HistorySaved $driveE $t.AddHours(3) (52 * $HistoryGiB)) $HistoryDot 3 of 3 drives saved." 3 3
        Check 'R5 several probes pending: one row per drive' ((Rows $driveC) -eq $run.C + 1 -and (Rows $driveE) -eq $run.E + 1 -and (Rows $driveF) -eq $run.F + 1)

        # 5. The drive on screen cannot be measured. The other drive waits for that outcome, then finishes.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, $usbB)
        $run = Start-Recording @('probe-E')
        Wait-HistoryGate $sandbox 'probe-E'
        Clear-HistoryGate $sandbox 'probe-E'
        Wait-History { [int](Feedback 'seq') -gt $run.Seq } 'the recording to finish'
        $unmeasured = Get-HistoryFeedback $window
        Check 'R5 selected drive not measured: the other drive is still recorded and both outcomes are named' ($unmeasured.Status['saved'] -eq '1' -and $unmeasured.Status['attempted'] -eq '2' -and
            $unmeasured.Text -eq "E: was not recorded (unavailable: the device is not ready) $HistoryDot 1 of 2 drives saved. $(Format-HistorySaved $driveC $t.AddHours(4) (33 * $HistoryGiB))." -and
            (Rows $driveC) -eq $run.C + 1 -and (Rows $driveE) -eq $run.E) $unmeasured.Text

        # 6. The drive on screen cannot be located at all. Nothing waits for it and its old letter is not used.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, @{ name = 'USB A'; mount = $driveE; lookupError = 5 })
        $before = [pscustomobject]@{ C = (Rows $driveC); E = (Rows $driveE); Probes = @(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -eq 'probe E:\' }).Count }
        $lost = Invoke-HistoryRecord $window
        Check 'R5 selected drive not located: the other drive is recorded and the missing drive is named' ($lost.Status['saved'] -eq '1' -and $lost.Status['attempted'] -eq '2' -and
            $lost.Text -match "^1 of 2 drives saved\. $([regex]::Escape((Format-HistorySaved $driveC $t.AddHours(5) (34 * $HistoryGiB))))\. USB A was not recorded \(unavailable: could not be located: .*\)\. E: was not part of this recording\.$" -and
            (Rows $driveC) -eq $before.C + 1) $lost.Text
        Check 'R5 selected drive not located: its old letter was neither probed nor recorded' ((Rows $driveE) -eq $before.E -and
            @(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -eq 'probe E:\' }).Count -eq $before.Probes)

        # 7. Two profiles resolve to F:, which is on screen: one attempt, first, one row.
        Write-HistoryFixture $sandbox @() $steps 0 @(@{ mount = $driveC }, $usbA, @{ name = 'USB twin'; mount = $driveG; lookup = 'f:\' })
        Select-HistoryDrive $window $driveF
        $run = Start-Recording @('probe-F', 'write-C')
        Wait-HistoryGate $sandbox 'probe-F'
        Clear-HistoryGate $sandbox 'probe-F'
        Wait-Shown $driveF $run.F
        Wait-HistoryGate $sandbox 'write-C'
        $null = Test-HistoryView $window 'R5 duplicate profiles at the selected mount: F: shown first' $driveF 5 $t.AddHours(6) (63 * $HistoryGiB) $database
        Clear-HistoryGate $sandbox 'write-C'
        Complete-Recording 'R5 duplicate profiles at the selected mount' $run "$(Format-HistorySaved $driveF $t.AddHours(6) (63 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        $strays = [int](Read-SqliteFixture $database "SELECT count(*) FROM volume_measurements WHERE volume_root NOT IN ('C:\', 'E:\', 'F:\', 'G:\')")[0]
        $duplicates = [int](Read-SqliteFixture $database 'SELECT count(*) FROM (SELECT volume_root, observed_utc FROM volume_measurements GROUP BY 1, 2 HAVING count(*) > 1)')[0]
        Check 'R5: every request stored one row per recorded drive, under one spelling, with no stray value' ((Rows $driveC) -eq 7 -and (Rows $driveE) -eq 3 -and (Rows $driveF) -eq 5 -and
            (Rows $driveG) -eq 2 -and $strays -eq 0 -and $duplicates -eq 0 -and [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements WHERE free_bytes <= 2')[0] -eq 0) "C=$(Rows $driveC) E=$(Rows $driveE) F=$(Rows $driveF) G=$(Rows $driveG) strays=$strays duplicates=$duplicates"
    } finally {
        Remove-HistoryGates $sandbox   # never leave the app waiting at a gate
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R6. The enrolled drives come from the sandbox's drives.json through the production loader.
function New-HistoryVolume([string]$Tag) {
    $volumeId = "\\?\Volume{00000000-0000-0000-0000-00000000$Tag}\|0000$Tag|NTFS"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.UTF8Encoding]::new($false).GetBytes($volumeId))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    return [pscustomobject]@{ Id = $volumeId; Key = 'Volume' + $hash.Substring(0, 16) }
}

# Valid settings: C:, D: and one enrolled drive last seen at E:. Returns the text that was written.
function Write-HistoryDriveSettings([string]$Sandbox, $Volume) {
    $settings = [ordered]@{ version = 1; migratedFrom = 'sandbox'; profiles = @(
        [ordered]@{ key = 'System'; role = 'System'; volumeId = $null; displayName = 'C:'; mount = 'C:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' },
        [ordered]@{ key = 'Data'; role = 'Data'; volumeId = $null; displayName = 'D:'; mount = 'D:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' },
        [ordered]@{ key = $Volume.Key; role = 'Extra'; volumeId = $Volume.Id; displayName = 'Fixture USB'; mount = 'E:\'; enrolledUtc = '2026-12-12T00:00:00+00:00' }) }
    $text = ConvertTo-Json $settings -Depth 4
    [IO.File]::WriteAllText((Join-Path $Sandbox 'config\drives.json'), $text, [Text.UTF8Encoding]::new($false))
    return $text
}

function Write-HistorySettingsFixture([string]$Sandbox, $Steps, [hashtable]$Lookups) {
    $document = [ordered]@{ useDriveSettings = $true; lookups = $Lookups; steps = @($Steps) }
    [IO.File]::WriteAllText((Join-Path $Sandbox 'dashboard-fixture.json'), ($document | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
}

function Get-HistoryFileHash([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return 'absent' }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

# The settings state is exposed on the status line, which is always in the automation tree.
function Get-HistorySettingsState($Window) { Get-HistoryStatus $Window 'DashboardStatusText' }

function Get-HistorySettingsWarning($Window) {
    if (Test-HistoryHidden $Window 'DriveSettingsWarningText') { return '' }
    return (FindId $Window 'DriveSettingsWarningText').Current.Name
}

# Clicks Refresh and waits until that refresh has loaded the drive settings and shown the result.
function Update-HistorySettings($Window, [string]$Expected) {
    $before = [int](Get-HistorySettingsState $Window)['load']
    (FindName $Window 'Refresh').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-History { $state = Get-HistorySettingsState $Window; [int]$state['load'] -gt $before -and $state['settings'] -eq $Expected } "drive settings to be $Expected after Refresh"
}

function Invoke-DriveSettingsFailuresAreVisible {
    $driveC = 'C:\'; $driveD = 'D:\'; $driveE = 'E:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $settingsPath = Join-Path $sandbox 'config\drives.json'
    $backupPath = "$settingsPath.bak"
    $app = $null; $lock = $null
    try {
        # With no settings file the app falls back to the system drive, and to D: when this computer has one.
        $systemMount = [IO.Path]::GetPathRoot([Environment]::GetFolderPath([Environment+SpecialFolder]::Windows))
        if ($systemMount -ne $driveC) { throw "This case expects the system drive to be C:, found $systemMount." }
        $hasD = Test-Path -LiteralPath $driveD
        $defaults = if ($hasD) { 2 } else { 1 }
        $scope = if ($hasD) { 'C: and D:' } else { 'C:' }
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        if (Test-Path -LiteralPath $settingsPath) { throw 'The sandbox unexpectedly has drive settings already.' }
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $capC = 500 * $HistoryGiB; $capD = 1000 * $HistoryGiB
        Invoke-SqliteFixture $database @((New-HistorySeed $driveC $t.AddDays(-2) (20 * $HistoryGiB) $capC), (New-HistorySeed $driveC $t.AddDays(-1) (21 * $HistoryGiB) $capC), (New-HistorySeed $driveD $t.AddDays(-1) (300 * $HistoryGiB) $capD))
        # E: gets a real reading only in the steps where the enrolled drive is connected. Elsewhere it is one byte that must never be stored.
        function Step([int]$Index, [bool]$Usb) {
            $usbReading = if ($Usb) { @{ free = (5 + $Index) * $HistoryGiB; capacity = 64 * $HistoryGiB } } else { @{ free = 1; capacity = 2 } }
            New-HistoryStep $t.AddHours($Index) @{ 'C:\' = @{ free = (30 + $Index) * $HistoryGiB; capacity = $capC }; 'D:\' = @{ free = (310 + $Index) * $HistoryGiB; capacity = $capD }; 'E:\' = $usbReading }
        }
        $steps = @((Step 0 $false), (Step 1 $true), (Step 2 $false), (Step 3 $false), (Step 4 $false), (Step 5 $true))
        $connected = @{ 'Fixture USB' = $driveE }
        Write-HistorySettingsFixture $sandbox $steps $connected
        $volume = New-HistoryVolume 'beef'
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        function Rows([string]$Drive) { Get-HistoryRows $database $Drive }
        function Probes([string]$Line) { @(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -eq $Line }).Count }
        $prefix = 'Enrolled drive settings could not be loaded: '
        $suffix = " Only $scope can be shown and recorded until drives.json can be read again. The settings file has not been changed."
        $note = "Enrolled drives were not recorded: their settings could not be loaded. This recording covered only $scope."

        # 0. No settings file: the defaults, no warning, full coverage.
        $absent = Invoke-HistoryRecord $window
        Check 'R6 absent settings: no warning and a normal recording of the default drives' ((Get-HistorySettingsWarning $window) -eq '' -and (Get-HistorySettingsState $window)['settings'] -eq 'loaded' -and
            $absent.Status['coverage'] -eq 'full' -and $absent.Status['saved'] -eq "$defaults" -and
            $absent.Text -eq "$(Format-HistorySaved $driveC $t (30 * $HistoryGiB)) $HistoryDot $defaults of $defaults drives saved." -and (Rows $driveE) -eq 0) $absent.Text
        Check 'R6 absent settings: nothing was created in the settings folder' (-not (Test-Path -LiteralPath $settingsPath) -and -not (Test-Path -LiteralPath $backupPath))

        # 1. Valid settings with the enrolled drive connected at E:. A backup copy stands in for the app's own.
        $valid = Write-HistoryDriveSettings $sandbox $volume
        [IO.File]::Copy($settingsPath, $backupPath)
        $backupHash = Get-HistoryFileHash $backupPath
        Update-HistorySettings $window 'loaded'
        $full = Invoke-HistoryRecord $window
        Check 'R6 valid settings: three drives recorded, no warning' ((Get-HistorySettingsWarning $window) -eq '' -and $full.Status['coverage'] -eq 'full' -and $full.Status['saved'] -eq '3' -and
            $full.Text -eq "$(Format-HistorySaved $driveC $t.AddHours(1) (31 * $HistoryGiB)) $HistoryDot 3 of 3 drives saved." -and (Rows $driveE) -eq 1 -and (Probes 'lookup Fixture USB') -eq 1) $full.Text

        # 2. Valid settings, drive disconnected: named and counted, as before. No warning: the settings are fine.
        Write-HistorySettingsFixture $sandbox $steps @{ 'Fixture USB' = 'missing' }
        $probesE = Probes 'probe E:\'
        $away = Invoke-HistoryRecord $window
        Check 'R6 valid settings, disconnected drive: named with its reason and counted' ((Get-HistorySettingsWarning $window) -eq '' -and $away.Status['coverage'] -eq 'full' -and
            $away.Text -eq "$(Format-HistorySaved $driveC $t.AddHours(2) (32 * $HistoryGiB)) $HistoryDot 2 of 3 drives saved. Fixture USB was not recorded (unavailable: not connected)." -and
            (Rows $driveE) -eq 1 -and (Probes 'probe E:\') -eq $probesE -and (Probes 'lookup Fixture USB') -eq 2) $away.Text
        Write-HistorySettingsFixture $sandbox $steps $connected

        # 3. The enrolled drive loses its volume identity. The whole file is rejected, and that is said.
        [IO.File]::WriteAllText($settingsPath, $valid.Replace((ConvertTo-Json $volume.Id), 'null'), [Text.UTF8Encoding]::new($false))
        if ((Get-Content -LiteralPath $settingsPath -Raw) -eq $valid) { throw 'The volume identity was not removed from the settings.' }
        $damagedHash = Get-HistoryFileHash $settingsPath
        Update-HistorySettings $window 'failed'
        $warning = Get-HistorySettingsWarning $window
        Check 'R6 missing identity: the warning is visible and says what is still covered' ($warning -eq "$($prefix)An enrolled drive is missing its volume identity.$suffix") $warning
        $lookups = Probes 'lookup Fixture USB'; $probesE = Probes 'probe E:\'; $rows = [pscustomobject]@{ C = (Rows $driveC); D = (Rows $driveD); E = (Rows $driveE) }
        $loadBefore = [int](Get-HistorySettingsState $window)['load']
        $limited = Invoke-HistoryRecord $window
        Check 'R6 missing identity: the recording says its coverage is limited and counts only what it covered' ($limited.Status['state'] -eq 'Displayed' -and $limited.Status['coverage'] -eq 'limited' -and
            $limited.Status['saved'] -eq "$defaults" -and $limited.Status['attempted'] -eq "$defaults" -and
            $limited.Text -eq "$(Format-HistorySaved $driveC $t.AddHours(3) (33 * $HistoryGiB)) $HistoryDot $defaults of $defaults drives saved. $note") $limited.Text
        Check 'R6 missing identity: the rejected profile was neither looked up nor probed, and its old letter stored nothing' ((Probes 'lookup Fixture USB') -eq $lookups -and
            (Probes 'probe E:\') -eq $probesE -and (Rows $driveE) -eq $rows.E -and (Rows $driveC) -eq $rows.C + 1 -and (Rows $driveD) -eq $rows.D + ($defaults - 1)) "E=$(Rows $driveE)"
        $null = Test-HistoryView $window 'R6 missing identity: the safe recording is shown' $driveC ($rows.C + 1) $t.AddHours(3) (33 * $HistoryGiB) $database
        # The recording loaded the settings once and the panels that follow it load them again.
        Wait-History { [int](Get-HistorySettingsState $window)['load'] -ge $loadBefore + 2 } 'the panel refresh after the recording'
        Check 'R6 missing identity: the warning survives the panel refresh that follows a recording' ((Get-HistorySettingsWarning $window) -eq $warning -and (Get-HistorySettingsState $window)['settings'] -eq 'failed')
        Update-HistorySettings $window 'failed'
        Select-Tab $window 'File changes'
        Start-Sleep -Milliseconds 500
        Select-Tab $window 'Dashboard'
        Wait-Text (FindId $window 'DashboardStatusText') 'Nothing was scanned or cleaned' 30 | Out-Null
        Check 'R6 missing identity: the warning survives Refresh and leaving and reopening the dashboard' ((Get-HistorySettingsWarning $window) -eq $warning)
        Check 'R6 missing identity: the feedback still states the limited coverage' ((Get-HistoryFeedback $window).Text -ceq $limited.Text)
        Check 'R6 missing identity: settings and backup are byte-identical' ((Get-HistoryFileHash $settingsPath) -eq $damagedHash -and (Get-HistoryFileHash $backupPath) -eq $backupHash -and
            @(Get-ChildItem -LiteralPath (Join-Path $sandbox 'config') -Filter 'drives*').Count -eq 2)
        Write-Host ("R6 evidence: warning '{0}'; feedback '{1}'; status {2}." -f $warning, $limited.Text, (FindId $window 'RecordFeedbackText').Current.ItemStatus)

        # 4. Malformed JSON, then an unsupported version: each gives its own reason. Nothing is recorded here.
        [IO.File]::WriteAllText($settingsPath, $valid.Substring(0, [int]($valid.Length / 2)), [Text.UTF8Encoding]::new($false))
        $damagedHash = Get-HistoryFileHash $settingsPath
        Update-HistorySettings $window 'failed'
        Check 'R6 malformed settings: the warning gives that reason' ((Get-HistorySettingsWarning $window) -eq "$($prefix)The DiskJanitor drive profiles are unreadable. Enrolled drives are paused.$suffix" -and
            (Get-HistoryFileHash $settingsPath) -eq $damagedHash) (Get-HistorySettingsWarning $window)
        $versionTwo = $valid -replace '"version":\s*1', '"version":  2'
        if ($versionTwo -eq $valid) { throw 'The settings version was not changed.' }
        [IO.File]::WriteAllText($settingsPath, $versionTwo, [Text.UTF8Encoding]::new($false))
        Update-HistorySettings $window 'failed'
        Check 'R6 unsupported version: the warning gives that reason' ((Get-HistorySettingsWarning $window) -eq "$($prefix)Unsupported DiskJanitor drive profile version.$suffix") (Get-HistorySettingsWarning $window)

        # 5. Valid settings that another program holds open: unreadable is a failure too, not "absent".
        $null = Write-HistoryDriveSettings $sandbox $volume
        $validHash = Get-HistoryFileHash $settingsPath
        $lock = [IO.File]::Open($settingsPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        Update-HistorySettings $window 'failed'
        $lockedWarning = Get-HistorySettingsWarning $window
        Check 'R6 unreadable settings: the warning is shown' ($lockedWarning.StartsWith($prefix) -and $lockedWarning.EndsWith($suffix) -and $lockedWarning.Length -gt ($prefix.Length + $suffix.Length)) $lockedWarning
        $rows = [pscustomobject]@{ C = (Rows $driveC); E = (Rows $driveE) }; $probesE = Probes 'probe E:\'
        $blocked = Invoke-HistoryRecord $window
        Check 'R6 unreadable settings: the recording is limited and says so' ($blocked.Status['coverage'] -eq 'limited' -and $blocked.Status['saved'] -eq "$defaults" -and
            $blocked.Text -eq "$(Format-HistorySaved $driveC $t.AddHours(4) (34 * $HistoryGiB)) $HistoryDot $defaults of $defaults drives saved. $note" -and
            (Rows $driveE) -eq $rows.E -and (Probes 'probe E:\') -eq $probesE -and (Rows $driveC) -eq $rows.C + 1) $blocked.Text
        $lock.Dispose(); $lock = $null

        # 6. The settings can be read again. The next recording loads them itself: the warning clears and coverage is full.
        Check 'R6 recovery: the warning is still shown until the settings are loaded again' ((Get-HistorySettingsWarning $window) -eq $lockedWarning)
        $recovered = Invoke-HistoryRecord $window
        Check 'R6 recovery: the warning clears and the enrolled drive is recorded again' ((Get-HistorySettingsWarning $window) -eq '' -and (Get-HistorySettingsState $window)['settings'] -eq 'loaded' -and
            $recovered.Status['coverage'] -eq 'full' -and $recovered.Status['saved'] -eq '3' -and
            $recovered.Text -eq "$(Format-HistorySaved $driveC $t.AddHours(5) (35 * $HistoryGiB)) $HistoryDot 3 of 3 drives saved." -and (Rows $driveE) -eq 2) $recovered.Text
        Update-HistorySettings $window 'loaded'
        Check 'R6 recovery: the warning stays clear after Refresh' ((Get-HistorySettingsWarning $window) -eq '')
        Check 'R6: the app never wrote the settings or the backup, and stored no fabricated value' ((Get-HistoryFileHash $settingsPath) -eq $validHash -and (Get-HistoryFileHash $backupPath) -eq $backupHash -and
            [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements WHERE free_bytes <= 2')[0] -eq 0 -and (Rows $driveC) -eq 8 -and (Rows $driveE) -eq 2) "C=$(Rows $driveC) E=$(Rows $driveE)"
    } finally {
        if ($lock) { $lock.Dispose() }
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R8. Drives already waiting for the write turn follow a later change of selection. The fixture log
# records "ready X:\" when a drive starts waiting and "writing X:\" when it is given the turn, in the
# order in which that happens, so the case waits for a drive to be queued instead of assuming it.
function Get-HistoryLogCount([string]$Sandbox, [string]$Line) { @(Get-HistoryFixtureLog $Sandbox | Where-Object { $_ -eq $Line }).Count }

function Wait-HistoryLog([string]$Sandbox, [string]$Line, [int]$Count, [int]$Seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ((Get-HistoryLogCount $Sandbox $Line) -lt $Count) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The fixture log never showed '$Line' $Count time(s)." }
        Start-Sleep -Milliseconds 25
    }
}

function Invoke-QueuedWritersFollowLatestSelection {
    $driveE = 'E:\'; $driveF = 'F:\'; $driveG = 'G:\'; $driveZ = 'Z:\'; $driveQ = 'Q:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $cap = 64 * $HistoryGiB
        # One stored reading per drive. Q: has history but is not among the drives that are recorded.
        Invoke-SqliteFixture $database @(
            (New-HistorySeed $driveE $t.AddDays(-1) (40 * $HistoryGiB) $cap), (New-HistorySeed $driveF $t.AddDays(-1) (41 * $HistoryGiB) $cap),
            (New-HistorySeed $driveG $t.AddDays(-1) (42 * $HistoryGiB) $cap), (New-HistorySeed $driveZ $t.AddDays(-1) (43 * $HistoryGiB) $cap),
            (New-HistorySeed $driveQ $t.AddDays(-1) (44 * $HistoryGiB) $cap))
        function Step([int]$Index, [hashtable]$LastDrive) {
            $reading = if ($LastDrive) { $LastDrive } else { @{ free = (53 + $Index) * $HistoryGiB; capacity = $cap } }
            New-HistoryStep $t.AddHours($Index) @{ 'E:\' = @{ free = (50 + $Index) * $HistoryGiB; capacity = $cap }; 'F:\' = @{ free = (51 + $Index) * $HistoryGiB; capacity = $cap }
                'G:\' = @{ free = (52 + $Index) * $HistoryGiB; capacity = $cap }; 'Z:\' = $reading }
        }
        $steps = @((Step 0), (Step 1 @{ unavailable = 'the device is not ready' }), (Step 2))
        Write-HistoryFixture $sandbox @($driveE, $driveF, $driveG, $driveZ) $steps
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        $record = FindId $window 'RecordButton'
        $invoke = $record.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        function Rows([string]$Drive) { Get-HistoryRows $database $Drive }
        function Feedback([string]$Key) { (Get-HistoryStatus $window 'RecordFeedbackText')[$Key] }
        function Turns([string]$Stage, [string]$Drive) { Get-HistoryLogCount $sandbox "$Stage $Drive" }
        function Start-Recording([string[]]$Gates) {
            foreach ($gate in $Gates) { Set-HistoryGate $sandbox $gate }
            $state = [pscustomobject]@{ Seq = [int](Feedback 'seq'); E = (Rows $driveE); F = (Rows $driveF); G = (Rows $driveG); Z = (Rows $driveZ)
                ReadyG = (Turns 'ready' $driveG); ReadyZ = (Turns 'ready' $driveZ); WritingG = (Turns 'writing' $driveG); WritingZ = (Turns 'writing' $driveZ) }
            $invoke.Invoke()
            return $state
        }
        # E: is on screen: it is stored and shown, then F: takes the turn and is held inside its write.
        function Wait-FirstDriveThenHeldWriter($State) {
            Wait-History { (Rows $driveE) -eq $State.E + 1 -and (Feedback 'shown') -eq "m:$(Get-HistoryMaxRow $database $driveE)" } 'the committed E: reading to be shown'
            Wait-HistoryGate $sandbox 'write-F'
        }

        # 1. The review's sequence. G: is queued behind F: before Z: is selected; Z: must still get the next write.
        Select-HistoryDrive $window $driveE
        $run = Start-Recording @('write-F', 'probe-G', 'write-G', 'probe-Z', 'write-Z')
        Wait-FirstDriveThenHeldWriter $run
        $null = Test-HistoryView $window 'R8: E: shown first' $driveE 2 $t (50 * $HistoryGiB) $database
        Wait-HistoryGate $sandbox 'probe-G'
        Wait-HistoryGate $sandbox 'probe-Z'
        Clear-HistoryGate $sandbox 'probe-G'
        Wait-HistoryLog $sandbox "ready $driveG" ($run.ReadyG + 1)
        Check 'R8: G: is waiting for the write turn behind F:, which is inside its write' ((Turns 'ready' $driveG) -eq $run.ReadyG + 1 -and (Turns 'writing' $driveG) -eq $run.WritingG -and
            (Rows $driveF) -eq $run.F -and (Test-Path -LiteralPath (Get-HistoryGatePath $sandbox 'write-F' 'hold')))
        Select-HistoryDrive $window $driveZ
        Clear-HistoryGate $sandbox 'probe-Z'
        Wait-HistoryLog $sandbox "ready $driveZ" ($run.ReadyZ + 1)
        Check 'R8: Z:, selected after G: was queued, is waiting too and F: still holds the turn' ((Turns 'writing' $driveZ) -eq $run.WritingZ -and (Turns 'writing' $driveG) -eq $run.WritingG -and
            (Rows $driveF) -eq $run.F -and (Rows $driveZ) -eq $run.Z -and (Rows $driveG) -eq $run.G)
        Clear-HistoryGate $sandbox 'write-F'
        Wait-HistoryGate $sandbox 'write-Z'
        Wait-History { (Rows $driveF) -eq $run.F + 1 } 'the F: write to be committed'
        Check 'R8: when F: finished, the next write went to Z:, not to G:' ((Turns 'writing' $driveZ) -eq $run.WritingZ + 1 -and (Turns 'writing' $driveG) -eq $run.WritingG -and
            -not (Test-HistoryGateReached $sandbox 'write-G') -and (Rows $driveG) -eq $run.G) "writing Z=$(Turns 'writing' $driveZ) G=$(Turns 'writing' $driveG)"
        Clear-HistoryGate $sandbox 'write-Z'
        Wait-History { (Rows $driveZ) -eq $run.Z + 1 -and @((Feedback 'shown') -split ',') -contains "m:$(Get-HistoryMaxRow $database $driveZ)" } 'the committed Z: reading to be shown'
        Wait-HistoryGate $sandbox 'write-G'
        $null = Test-HistoryView $window 'R8: Z: shown while G: is held' $driveZ 2 $t (53 * $HistoryGiB) $database
        $during = Get-HistoryFeedback $window
        $refused = $false
        try { $invoke.Invoke() } catch { $refused = $true }
        Check 'R8: Z: has exactly one new row, G: has none and the request is still running' ((Rows $driveZ) -eq $run.Z + 1 -and (Rows $driveG) -eq $run.G -and
            $during.Status['state'] -eq 'Recording' -and $during.Status['finished'] -eq '3' -and [int]$during.Status['seq'] -eq $run.Seq) $during.Raw
        Check 'R8: a repeated activation is refused while the request runs' ((-not $record.Current.IsEnabled) -and $refused)
        $order = @(Get-HistoryFixtureLog $sandbox | Where-Object { $_ -like 'writing *' })
        Check 'R8: the write turn went E:, F:, Z:, G:' (($order -join ', ') -eq "writing $driveE, writing $driveF, writing $driveZ, writing $driveG") ($order -join ', ')
        Write-Host ("R8 evidence while G: is held: chart {0}; newest stored Z: row m:{1}; rows E:={2} F:={3} G:={4} Z:={5}; turns: {6}; feedback {7}." -f
            ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestUtc.*', ''), (Get-HistoryMaxRow $database $driveZ), (Rows $driveE), (Rows $driveF), (Rows $driveG), (Rows $driveZ),
            (($order | ForEach-Object { $_.Substring(8, 2) }) -join ' '), $during.Raw)
        Clear-HistoryGate $sandbox 'write-G'
        Wait-History { [int](Feedback 'seq') -gt $run.Seq } 'the recording to finish'
        $final = Get-HistoryFeedback $window
        Check 'R8: one final feedback with the right counts, and Record works again' ($final.Status['state'] -eq 'Displayed' -and $final.Status['saved'] -eq '4' -and $final.Status['attempted'] -eq '4' -and
            [int]$final.Status['seq'] -eq $run.Seq + 1 -and $record.Current.IsEnabled -and
            $final.Text -eq "$(Format-HistorySaved $driveZ $t (53 * $HistoryGiB)) $HistoryDot 4 of 4 drives saved.") "$($final.Text) | $($final.Raw)"
        Check 'R8: every drive has exactly one new reading and the selection is still Z:' ((Rows $driveE) -eq $run.E + 1 -and (Rows $driveF) -eq $run.F + 1 -and (Rows $driveG) -eq $run.G + 1 -and
            (Rows $driveZ) -eq $run.Z + 1 -and (Get-SelectedHistoryDrive $window) -eq $driveZ) "E=$(Rows $driveE) F=$(Rows $driveF) G=$(Rows $driveG) Z=$(Rows $driveZ)"
        $null = Test-HistoryView $window 'R8: Z: after the request finished' $driveZ 2 $t (53 * $HistoryGiB) $database

        # 2. The selection moves to a drive that then cannot be measured. G:, already waiting, writes only once that is known.
        Select-HistoryDrive $window $driveE
        $run = Start-Recording @('write-F', 'probe-G', 'probe-Z')
        Wait-FirstDriveThenHeldWriter $run
        Clear-HistoryGate $sandbox 'probe-G'
        Wait-HistoryLog $sandbox "ready $driveG" ($run.ReadyG + 1)
        Select-HistoryDrive $window $driveZ
        Clear-HistoryGate $sandbox 'write-F'
        Wait-History { (Rows $driveF) -eq $run.F + 1 -and (Feedback 'finished') -eq '2' } 'the F: write to be committed and reported'
        Check 'R8 failing selection: G: is not given the turn while the selected drive has no outcome' ((Turns 'writing' $driveG) -eq $run.WritingG -and (Rows $driveG) -eq $run.G -and
            (Feedback 'state') -eq 'Recording' -and (Test-Path -LiteralPath (Get-HistoryGatePath $sandbox 'probe-Z' 'hold')))
        Clear-HistoryGate $sandbox 'probe-Z'
        Wait-History { [int](Feedback 'seq') -gt $run.Seq } 'the recording to finish'
        $failed = Get-HistoryFeedback $window
        Check 'R8 failing selection: the other drives finish and every outcome is named once' ($failed.Status['saved'] -eq '3' -and $failed.Status['attempted'] -eq '4' -and
            [int]$failed.Status['seq'] -eq $run.Seq + 1 -and $record.Current.IsEnabled -and (Rows $driveG) -eq $run.G + 1 -and (Rows $driveZ) -eq $run.Z -and
            $failed.Text -eq "Z: was not recorded (unavailable: the device is not ready) $HistoryDot 3 of 4 drives saved. $(Format-HistorySaved $driveE $t.AddHours(1) (51 * $HistoryGiB)). $(Format-HistorySaved $driveF $t.AddHours(1) (52 * $HistoryGiB)). $(Format-HistorySaved $driveG $t.AddHours(1) (53 * $HistoryGiB)).") "$($failed.Text) | $($failed.Raw)"

        # 3. The selection moves to Q:, which has history but is not recorded at all. Nobody waits for it.
        Select-HistoryDrive $window $driveE
        $run = Start-Recording @('write-F', 'probe-G')
        Wait-FirstDriveThenHeldWriter $run
        Clear-HistoryGate $sandbox 'probe-G'
        Wait-HistoryLog $sandbox "ready $driveG" ($run.ReadyG + 1)
        Select-HistoryDrive $window $driveQ
        Clear-HistoryGate $sandbox 'write-F'
        Wait-History { [int](Feedback 'seq') -gt $run.Seq } 'the recording to finish'
        $absent = Get-HistoryFeedback $window
        Check 'R8 absent selection: all four drives finish and the feedback says Q: was not recorded' ($absent.Status['saved'] -eq '4' -and $absent.Status['attempted'] -eq '4' -and
            [int]$absent.Status['seq'] -eq $run.Seq + 1 -and $record.Current.IsEnabled -and $absent.Text.StartsWith('4 of 4 drives saved. ') -and
            $absent.Text.EndsWith(' Q: was not part of this recording.') -and (Get-SelectedHistoryDrive $window) -eq $driveQ) "$($absent.Text) | $($absent.Raw)"
        $duplicates = [int](Read-SqliteFixture $database 'SELECT count(*) FROM (SELECT volume_root, observed_utc FROM volume_measurements GROUP BY 1, 2 HAVING count(*) > 1)')[0]
        Check 'R8: three requests stored one row per recorded drive, with no duplicate and nothing for Q:' ((Rows $driveE) -eq 4 -and (Rows $driveF) -eq 4 -and (Rows $driveG) -eq 4 -and
            (Rows $driveZ) -eq 3 -and (Rows $driveQ) -eq 1 -and $duplicates -eq 0 -and (Get-HistoryTotalRows $database) -eq 16) "E=$(Rows $driveE) F=$(Rows $driveF) G=$(Rows $driveG) Z=$(Rows $driveZ) Q=$(Rows $driveQ) duplicates=$duplicates"
    } finally {
        Remove-HistoryGates $sandbox   # never leave the app waiting at a gate, also when a check throws
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
