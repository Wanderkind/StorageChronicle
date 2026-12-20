#Requires -Version 5.1
<#
T03 review findings R1-R4: same-window free-space history under stale reads, slow drives, repeated
attempts and unavailable enrolled drives. Dot-sourced by Test-DashboardUi.ps1 after
DashboardHistoryCases.ps1, whose helpers it uses. Every case runs in its own New-JanitorSandbox
sandbox with a temporary database and scripted drives, readings and clock.

Ordering is observed, never timed: the app waits at a named gate while the gate's hold file exists
(Set-HistoryGate, Wait-HistoryGate, Clear-HistoryGate), and every other wait is on state the app
must reach. This file stays ASCII for Windows PowerShell 5.1.
#>

$HistoryEllipsis = [string][char]0x2026
function Format-HistoryClock([DateTimeOffset]$Utc) { $Utc.ToLocalTime().ToString('HH:mm:ss', $HistoryInvariant) }
function Format-HistorySaved([string]$Drive, [DateTimeOffset]$Utc, [long]$Bytes) { "$($Drive.TrimEnd('\')) recorded at $(Format-HistoryClock $Utc) $HistoryDot $(Format-HistoryGiB $Bytes) free" }
function Open-HistoryReadings($Window) {
    (FindId $Window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 600
}
function Get-HistoryTotalRows([string]$Database) { [int](Read-SqliteFixture $Database 'SELECT count(*) FROM volume_measurements')[0] }

# Releases a held, already obsolete refresh read and waits until the dashboard has handled its result.
function Complete-StaleRead($Window, [string]$Sandbox) {
    $before = Get-HistoryReads $Window
    Clear-HistoryGate $Sandbox 'refresh-read'
    Wait-History { [int](Get-HistoryReads $Window)['settled'] -gt [int]$before['settled'] } 'the released refresh read to be handled'
    $after = Get-HistoryReads $Window
    return [pscustomobject]@{ Ignored = [int]$after['ignored'] - [int]$before['ignored']; Applied = [int]$after['applied'] - [int]$before['applied']
        Failed = [int]$after['failed'] - [int]$before['failed'] }
}

# R1. A refresh that read before a commit is released after the post-commit reload failed. Whether it
# returns its rows or an error, it must not clear the warning, hide Retry display or change the feedback.
function Invoke-StaleReadCannotResolvePendingSave([ValidateSet('success', 'error')][string]$Stale) {
    $label = "R1 stale $Stale"
    $c = 'C:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $free = 30 * $HistoryGiB
        Invoke-SqliteFixture $database @((New-HistorySeed $c $t.AddDays(-1) (20 * $HistoryGiB) (500 * $HistoryGiB)))
        Write-HistoryFixture $sandbox @($c) @((New-HistoryStep $t @{ 'C:\' = @{ free = $free; capacity = 500 * $HistoryGiB } } 0 'history read failed (fixture)'))
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window

        # A refresh reads the one stored row and is held with it.
        if ($Stale -eq 'error') { Set-HistoryGate $sandbox 'refresh-read' 'stale read failed (fixture)' } else { Set-HistoryGate $sandbox 'refresh-read' }
        (FindName $window 'Refresh').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-HistoryGate $sandbox 'refresh-read'

        # The recording commits a second row; the read that follows the commit fails.
        $saved = Invoke-HistoryRecord $window
        $warning = Get-HistoryFeedback $window
        $chart = (FindId $window 'ChartCanvas').Current.ItemStatus
        Check "$label`: the save is reported as saved but not shown" ($saved.Status['state'] -eq 'SavedNotDisplayed' -and $saved.Status['unshown'] -eq 'm:2' -and
            $saved.Text -eq "Saved. History could not reload. $(Format-HistorySaved $c $t $free) $HistoryDot 1 of 1 drives saved. Retry display reads the stored history again and records nothing.") $saved.Text
        Check "$label`: two rows are stored, one marker is drawn and Retry display is offered" ((Get-HistoryRows $database $c) -eq 2 -and
            (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '1' -and (Get-HistoryStatus $window 'ChartCanvas')['latest'] -eq 'm:1' -and
            -not (Test-HistoryHidden $window 'RetryDisplayButton')) $chart
        Check "$label`: the older refresh is still held" (Test-Path -LiteralPath (Get-HistoryGatePath $sandbox 'refresh-read' 'hold'))

        # Release the older read. Its result predates the commit.
        $handled = Complete-StaleRead $window $sandbox
        $after = Get-HistoryFeedback $window
        Check "$label`: the released read is ignored, not applied and not reported" ($handled.Ignored -eq 1 -and $handled.Applied -eq 0 -and $handled.Failed -eq 0) "ignored=$($handled.Ignored) applied=$($handled.Applied) failed=$($handled.Failed)"
        Check "$label`: the warning and its announcement count are unchanged" ($after.Raw -ceq $warning.Raw -and $after.Text -ceq $warning.Text) "$($after.Text) | $($after.Raw)"
        Check "$label`: Retry display is still offered and no other notice replaced the warning" (-not (Test-HistoryHidden $window 'RetryDisplayButton') -and (Test-HistoryHidden $window 'HistoryNoticeText'))
        Check "$label`: the chart and table still show one reading" ((FindId $window 'ChartCanvas').Current.ItemStatus -ceq $chart -and (Get-HistoryTable $window).Rows -eq 1 -and
            (Get-HistoryRows $database $c) -eq 2) (FindId $window 'ChartCanvas').Current.ItemStatus
        Write-Host ("$label evidence: reads {0}; feedback {1}; chart {2}; stored C: rows {3}." -f (FindId $window 'SeriesText').Current.ItemStatus, $after.Raw,
            ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestUtc.*', ''), (Get-HistoryRows $database $c))

        # Retry display rereads the stored history and inserts nothing.
        Invoke-HistoryButton $window 'RetryDisplayButton'
        Wait-History { (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '2' } 'the second marker after Retry display'
        $null = Test-HistoryView $window "$label, after Retry display" $c 2 $t $free $database
        $shown = Get-HistoryFeedback $window
        Check "$label`: Retry display confirms stored row m:2 and reports it once" ($shown.Status['state'] -eq 'Displayed' -and $shown.Status['afterRetry'] -eq 'true' -and
            $shown.Status['recovered'] -eq 'm:2' -and $shown.Status['unshown'] -eq '' -and [int]$shown.Status['seq'] -eq [int]$warning.Status['seq'] + 1 -and
            $shown.Text -eq "$(Format-HistorySaved $c $t $free) $HistoryDot 1 of 1 drives saved. History reloaded.") "$($shown.Text) | $($shown.Raw)"
        Check "$label`: Retry display inserted nothing and is no longer offered" ((Get-HistoryTotalRows $database) -eq 2 -and (Test-HistoryHidden $window 'RetryDisplayButton'))
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R2. The drive on screen shows its committed reading while another drive is still held.
function Invoke-SelectedDriveShownBeforeSlowDrive {
    $c = 'C:\'; $d = 'D:\'; $e = 'E:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $capC = 500 * $HistoryGiB; $capD = 1000 * $HistoryGiB
        Invoke-SqliteFixture $database @(
            (New-HistorySeed $c $t.AddDays(-3) (20 * $HistoryGiB) $capC), (New-HistorySeed $c $t.AddDays(-2) (21 * $HistoryGiB) $capC), (New-HistorySeed $c $t.AddDays(-1) (22 * $HistoryGiB) $capC),
            (New-HistorySeed $d $t.AddDays(-2) (300 * $HistoryGiB) $capD), (New-HistorySeed $d $t.AddDays(-1) (301 * $HistoryGiB) $capD))
        function Step([int]$Index, [hashtable]$ExtraD = @{}, [hashtable]$More = @{}) {
            $drives = @{ 'C:\' = @{ free = (30 + $Index) * $HistoryGiB; capacity = $capC }; 'D:\' = (@{ free = (310 + $Index) * $HistoryGiB; capacity = $capD } + $ExtraD) } + $More
            New-HistoryStep $t.AddHours($Index) $drives
        }
        $steps = @((Step 0), (Step 1), (Step 2), (Step 3 @{ writeError = 'database is locked (fixture)' }), (Step 4 @{} @{ 'E:\' = @{ free = 5 * $HistoryGiB; capacity = 64 * $HistoryGiB } }))
        Write-HistoryFixture $sandbox @($c, $d) $steps
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        $record = FindId $window 'RecordButton'
        $invoke = $record.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        $record.SetFocus()

        # Starts a recording with one gate held. With $Selected, returns once that drive's committed row is on screen.
        function Start-HeldRecording([string]$Gate, [string]$Selected) {
            $state = [pscustomobject]@{ Seq = [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq']; C = (Get-HistoryRows $database $c); D = (Get-HistoryRows $database $d); Gate = $Gate }
            Set-HistoryGate $sandbox $Gate
            $invoke.Invoke()
            Wait-HistoryGate $sandbox $Gate
            if ($Selected) {
                $before = if ($Selected -eq $c) { $state.C } else { $state.D }
                Wait-History { (Get-HistoryRows $database $Selected) -eq $before + 1 -and (Get-HistoryStatus $window 'RecordFeedbackText')['shown'] -eq "m:$(Get-HistoryMaxRow $database $Selected)" } "the committed $Selected reading to be shown"
            }
            return $state
        }
        function Test-StillRecording([string]$Label, $State, [int]$Finished, [string]$Text) {
            $feedback = Get-HistoryFeedback $window
            $refused = $false
            try { $invoke.Invoke() } catch { $refused = $true }
            Check "$Label`: the other drive is still held and the request is still running" ((Test-Path -LiteralPath (Get-HistoryGatePath $sandbox $State.Gate 'hold')) -and
                $feedback.Status['state'] -eq 'Recording' -and $feedback.Status['finished'] -eq "$Finished" -and [int]$feedback.Status['seq'] -eq $State.Seq) $feedback.Raw
            Check "$Label`: the feedback names what finished and that work is pending" ($feedback.Text -eq $Text) $feedback.Text
            Check "$Label`: Record is disabled and a repeated activation is refused" ((-not $record.Current.IsEnabled) -and $refused)
        }
        function Complete-HeldRecording([string]$Label, $State, [string]$Text, [int]$Saved, [int]$Attempted) {
            Clear-HistoryGate $sandbox $State.Gate
            Wait-History { [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq'] -gt $State.Seq } 'the recording to finish'
            $feedback = Get-HistoryFeedback $window
            Check "$Label`: one final feedback for the whole request" ($feedback.Status['state'] -eq 'Displayed' -and $feedback.Status['saved'] -eq "$Saved" -and
                $feedback.Status['attempted'] -eq "$Attempted" -and [int]$feedback.Status['seq'] -eq $State.Seq + 1 -and $feedback.Text -eq $Text) "$($feedback.Text) | $($feedback.Raw)"
            Check "$Label`: Record works again" $record.Current.IsEnabled
        }

        # a. C: selected, D: delayed.
        $run = Start-HeldRecording 'write-D' $c
        $null = Test-HistoryView $window 'R2 C: selected, D: held' $c 4 $t (30 * $HistoryGiB) $database
        Test-StillRecording 'R2 C: selected, D: held' $run 1 "$(Format-HistorySaved $c $t (30 * $HistoryGiB)). Still recording other drives$HistoryEllipsis"
        Check 'R2 C: selected, D: held: D: has stored nothing yet' ((Get-HistoryRows $database $d) -eq $run.D)
        Write-Host ("R2 evidence while D: is held: chart {0}; newest stored C: row m:{1}; D: rows {2} (unchanged); feedback {3}." -f
            ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestUtc.*', ''), (Get-HistoryMaxRow $database $c), (Get-HistoryRows $database $d), (Get-HistoryFeedback $window).Raw)
        Complete-HeldRecording 'R2 C: selected, D: held' $run "$(Format-HistorySaved $c $t (30 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Check 'R2 C: selected, D: held: one row per drive and keyboard focus is back on Record' ((Get-HistoryRows $database $c) -eq $run.C + 1 -and (Get-HistoryRows $database $d) -eq $run.D + 1 -and
            $record.Current.HasKeyboardFocus) "focus=$($record.Current.HasKeyboardFocus)"
        $null = Test-HistoryView $window 'R2 C: selected, after D: finished' $c 4 $t (30 * $HistoryGiB) $database

        # b. D: selected, C: delayed. C: is first in the drive list and must not hold D: back.
        Select-HistoryDrive $window $d
        $run = Start-HeldRecording 'write-C' $d
        $null = Test-HistoryView $window 'R2 D: selected, C: held' $d 4 $t.AddHours(1) (311 * $HistoryGiB) $database
        Test-StillRecording 'R2 D: selected, C: held' $run 1 "$(Format-HistorySaved $d $t.AddHours(1) (311 * $HistoryGiB)). Still recording other drives$HistoryEllipsis"
        Check 'R2 D: selected, C: held: C: has stored nothing yet' ((Get-HistoryRows $database $c) -eq $run.C)
        Write-Host ("R2 evidence while C: is held: chart {0}; newest stored D: row m:{1}; C: rows {2} (unchanged); feedback {3}." -f
            ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestUtc.*', ''), (Get-HistoryMaxRow $database $d), (Get-HistoryRows $database $c), (Get-HistoryFeedback $window).Raw)
        Complete-HeldRecording 'R2 D: selected, C: held' $run "$(Format-HistorySaved $d $t.AddHours(1) (311 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Select-HistoryDrive $window $c
        $null = Test-HistoryView $window 'R2 back on C: after it was the slow drive' $c 5 $t.AddHours(1) (31 * $HistoryGiB) $database

        # c. The selection changes while the selected drive is slow to answer.
        $run = Start-HeldRecording 'probe-C' ''
        $feedback = Get-HistoryFeedback $window
        Check 'R2 selection change: nothing is stored while the selected drive has not answered' ($feedback.Status['state'] -eq 'Recording' -and $feedback.Status['finished'] -eq '0' -and
            (Get-HistoryRows $database $c) -eq $run.C -and (Get-HistoryRows $database $d) -eq $run.D) $feedback.Raw
        Select-HistoryDrive $window $d
        Wait-History { (Get-HistoryRows $database $d) -eq $run.D + 1 -and (Get-HistoryStatus $window 'RecordFeedbackText')['shown'] -eq "m:$(Get-HistoryMaxRow $database $d)" } 'the newly selected D: reading to be shown'
        $null = Test-HistoryView $window 'R2 selection change: D: selected during recording' $d 5 $t.AddHours(2) (312 * $HistoryGiB) $database
        Test-StillRecording 'R2 selection change' $run 1 "$(Format-HistorySaved $d $t.AddHours(2) (312 * $HistoryGiB)). Still recording other drives$HistoryEllipsis"
        Check 'R2 selection change: the first selected drive is still pending' ((Get-HistoryRows $database $c) -eq $run.C)
        Complete-HeldRecording 'R2 selection change' $run "$(Format-HistorySaved $d $t.AddHours(2) (312 * $HistoryGiB)) $HistoryDot 2 of 2 drives saved." 2 2
        Check 'R2 selection change: the selection made during recording is kept' ((Get-SelectedHistoryDrive $window) -eq $d)
        Select-HistoryDrive $window $c
        $null = Test-HistoryView $window 'R2 selection change: C: afterwards' $c 6 $t.AddHours(2) (32 * $HistoryGiB) $database

        # d. The slow drive finally fails. The selected drive's reading stays; the failure is named once.
        $run = Start-HeldRecording 'write-D' $c
        $null = Test-HistoryView $window 'R2 slow drive fails: C: shown first' $c 7 $t.AddHours(3) (33 * $HistoryGiB) $database
        Complete-HeldRecording 'R2 slow drive fails' $run "$(Format-HistorySaved $c $t.AddHours(3) (33 * $HistoryGiB)) $HistoryDot 1 of 2 drives saved. D: was not recorded (could not be saved: database is locked (fixture))." 1 2
        Check 'R2 slow drive fails: the failed drive stored nothing and C: stored one row' ((Get-HistoryRows $database $d) -eq $run.D -and (Get-HistoryRows $database $c) -eq $run.C + 1)
        $null = Test-HistoryView $window 'R2 slow drive fails: C: afterwards' $c 7 $t.AddHours(3) (33 * $HistoryGiB) $database

        # e. A slow lookup of an added drive delays neither connected drive.
        Write-HistoryFixture $sandbox @($c, $d) $steps 0 @(@{ mount = $c }, @{ mount = $d }, @{ name = 'Fixture USB'; mount = $e; lookup = $e })
        $run = Start-HeldRecording 'resolve-E' ''
        Wait-History { (Get-HistoryStatus $window 'RecordFeedbackText')['finished'] -eq '2' -and (Get-HistoryRows $database $c) -eq $run.C + 1 -and
            (Get-HistoryStatus $window 'ChartCanvas')['latest'] -eq "m:$(Get-HistoryMaxRow $database $c)" } 'both connected drives to be stored and C: shown'
        $null = Test-HistoryView $window 'R2 slow lookup: C: shown while the lookup is held' $c 8 $t.AddHours(4) (34 * $HistoryGiB) $database
        Test-StillRecording 'R2 slow lookup' $run 2 "$(Format-HistorySaved $c $t.AddHours(4) (34 * $HistoryGiB)). $(Format-HistorySaved $d $t.AddHours(4) (314 * $HistoryGiB)). Still recording other drives$HistoryEllipsis"
        Check 'R2 slow lookup: D: is stored and the added drive has stored nothing yet' ((Get-HistoryRows $database $d) -eq $run.D + 1 -and (Get-HistoryRows $database $e) -eq 0)
        Complete-HeldRecording 'R2 slow lookup' $run "$(Format-HistorySaved $c $t.AddHours(4) (34 * $HistoryGiB)) $HistoryDot 3 of 3 drives saved." 3 3
        $duplicates = [int](Read-SqliteFixture $database 'SELECT count(*) FROM (SELECT volume_root, observed_utc FROM volume_measurements GROUP BY 1, 2 HAVING count(*) > 1)')[0]
        Check 'R2: every drive stored exactly one row per request' ((Get-HistoryRows $database $c) -eq 8 -and (Get-HistoryRows $database $d) -eq 6 -and (Get-HistoryRows $database $e) -eq 1 -and $duplicates -eq 0) "C=$(Get-HistoryRows $database $c) D=$(Get-HistoryRows $database $d) E=$(Get-HistoryRows $database $e) duplicates=$duplicates"
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R3. A saved reading whose display failed stays tied to the attempt that stored it, whatever later attempts do.
function Invoke-RetryDisplayKeepsAttemptIdentity {
    $c = 'C:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $cap = 500 * $HistoryGiB
        Invoke-SqliteFixture $database @((New-HistorySeed $c $t.AddDays(-1) (20 * $HistoryGiB) $cap))
        $bad = 'history read failed (fixture)'
        function Good([int]$Hour, [int]$Gib, [string]$Reload) { New-HistoryStep $t.AddHours($Hour) @{ 'C:\' = @{ free = $Gib * $HistoryGiB; capacity = $cap } } 0 $Reload }
        Write-HistoryFixture $sandbox @($c) @(
            (Good 0 30 $bad),                                                                                                       # A: saved, reload fails
            (New-HistoryStep $t.AddHours(1) @{ 'C:\' = @{ free = 99 * $HistoryGiB; capacity = $cap; writeError = 'database is locked (fixture)' } }), # B: nothing saved
            (Good 2 31 $bad), (Good 3 32 $bad),                                                                                     # C, D: both saved, both unshown
            (New-HistoryStep $t.AddHours(4) @{ 'C:\' = @{ unavailable = 'the device is not ready' } }),                              # E: nothing saved
            (Good 5 33 $bad),                                                                                                       # F: saved, reload fails
            (Good 6 34 ''))                                                                                                         # G: saved and shown
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        $savedA = Format-HistorySaved $c $t (30 * $HistoryGiB)
        $failedB = "Nothing was recorded. C: was not recorded (could not be saved: database is locked (fixture)) $HistoryDot 0 of 1 drives saved. The history shown is from before this attempt."
        $retryNote = 'Retry display reads the stored history again and records nothing.'

        $attemptA = Invoke-HistoryRecord $window
        Check 'R3 attempt A: saved as row m:2 and not shown' ($attemptA.Status['state'] -eq 'SavedNotDisplayed' -and $attemptA.Status['attempt'] -eq '1' -and $attemptA.Status['unshown'] -eq 'm:2' -and
            (Get-HistoryRows $database $c) -eq 2 -and (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '1') $attemptA.Text

        $attemptB = Invoke-HistoryRecord $window
        Check 'R3 attempt B: reported as a failure that saved nothing' ($attemptB.Status['state'] -eq 'NotSaved' -and $attemptB.Status['saved'] -eq '0' -and $attemptB.Status['attempt'] -eq '2' -and (Get-HistoryRows $database $c) -eq 2) $attemptB.Text
        Check 'R3 attempt B: attempt A is still pending under its own time and value' ($attemptB.Status['unshown'] -eq 'm:2' -and -not (Test-HistoryHidden $window 'RetryDisplayButton') -and
            $attemptB.Text -eq "$failedB Saved earlier and not shown yet: $savedA. $retryNote") $attemptB.Text

        Invoke-HistoryButton $window 'RetryDisplayButton'
        Wait-History { (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '2' } 'attempt A to be shown by Retry display'
        $null = Test-HistoryView $window 'R3 Retry display after A then B' $c 2 $t (30 * $HistoryGiB) $database
        $shown = Get-HistoryFeedback $window
        Check 'R3 Retry display: attempt B is still a failure and nothing claims it was saved' ($shown.Status['state'] -eq 'NotSaved' -and $shown.Status['saved'] -eq '0' -and
            -not $shown.Status.ContainsKey('afterRetry') -and $shown.Text -notmatch 'History reloaded') $shown.Raw
        Check 'R3 Retry display: the recovered reading is identified as attempt A' ($shown.Status['recovered'] -eq 'm:2' -and $shown.Status['unshown'] -eq '' -and
            $shown.Text -eq "$failedB Now shown from an earlier recording: $savedA.") $shown.Text
        Check 'R3 Retry display: announced once, inserted nothing and is no longer offered' ([int]$shown.Status['seq'] -eq [int]$attemptB.Status['seq'] + 1 -and
            (Get-HistoryTotalRows $database) -eq 2 -and (Test-HistoryHidden $window 'RetryDisplayButton')) $shown.Raw
        Write-Host ("R3 evidence after Retry display: feedback {0}; chart {1}; stored rows {2}." -f $shown.Raw, ((FindId $window 'ChartCanvas').Current.ItemStatus -replace ';latestX.*', ''), (Get-HistoryTotalRows $database))

        # Two saved attempts in a row stay unshown; a third attempt saves nothing.
        $null = Invoke-HistoryRecord $window
        $attemptD = Invoke-HistoryRecord $window
        $savedC = Format-HistorySaved $c $t.AddHours(2) (31 * $HistoryGiB); $savedD = Format-HistorySaved $c $t.AddHours(3) (32 * $HistoryGiB)
        Check 'R3 two pending saves: each keeps its own identity' ($attemptD.Status['state'] -eq 'SavedNotDisplayed' -and $attemptD.Status['unshown'] -eq 'm:3,m:4' -and
            $attemptD.Text -eq "Saved. History could not reload. $savedD $HistoryDot 1 of 1 drives saved. Saved earlier and not shown yet: $savedC. $retryNote" -and
            (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '2' -and (Get-HistoryRows $database $c) -eq 4) $attemptD.Text
        $attemptE = Invoke-HistoryRecord $window
        $failedE = "Nothing was recorded. C: was not recorded (unavailable: the device is not ready) $HistoryDot 0 of 1 drives saved. The history shown is from before this attempt."
        Check 'R3 a later failed attempt keeps both pending saves' ($attemptE.Status['state'] -eq 'NotSaved' -and $attemptE.Status['unshown'] -eq 'm:3,m:4' -and
            $attemptE.Text -eq "$failedE Saved earlier and not shown yet: $savedC; $savedD. $retryNote" -and -not (Test-HistoryHidden $window 'RetryDisplayButton')) $attemptE.Text
        Invoke-HistoryButton $window 'RetryDisplayButton'
        Wait-History { (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '4' } 'both pending saves to be shown'
        $null = Test-HistoryView $window 'R3 Retry display with two pending saves' $c 4 $t.AddHours(3) (32 * $HistoryGiB) $database
        $both = Get-HistoryFeedback $window
        Check 'R3 Retry display with two pending saves: both are named, the failure stays a failure' ($both.Status['state'] -eq 'NotSaved' -and $both.Status['recovered'] -eq 'm:3,m:4' -and
            $both.Text -eq "$failedE Now shown from an earlier recording: $savedC; $savedD." -and (Get-HistoryTotalRows $database) -eq 4) $both.Text

        # A pending save is superseded by a later attempt whose reload works: both are shown, each under its own name.
        $attemptF = Invoke-HistoryRecord $window
        $attemptG = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'R3 a later successful attempt shows the earlier save too' $c 6 $t.AddHours(6) (34 * $HistoryGiB) $database
        Check 'R3 a later successful attempt names the earlier save separately' ($attemptF.Status['unshown'] -eq 'm:5' -and $attemptG.Status['state'] -eq 'Displayed' -and $attemptG.Status['recovered'] -eq 'm:5' -and
            $attemptG.Status['unshown'] -eq '' -and -not $attemptG.Status.ContainsKey('afterRetry') -and (Test-HistoryHidden $window 'RetryDisplayButton') -and
            $attemptG.Text -eq "$(Format-HistorySaved $c $t.AddHours(6) (34 * $HistoryGiB)) $HistoryDot 1 of 1 drives saved. Now shown from an earlier recording: $(Format-HistorySaved $c $t.AddHours(5) (33 * $HistoryGiB)).") $attemptG.Text
        Check 'R3: seven attempts stored exactly the five readings that were saved' ((Get-HistoryTotalRows $database) -eq 6)
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R4. Enrolled drives go through the production profile resolution with a scripted lookup: one lookup
# throws before D: is processed, one finds nothing, and one resolves to D: again.
function Invoke-UnavailableEnrolledDrivesAreNamed {
    $c = 'C:\'; $d = 'D:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $capC = 500 * $HistoryGiB; $capD = 1000 * $HistoryGiB
        Invoke-SqliteFixture $database @((New-HistorySeed $c $t.AddDays(-2) (20 * $HistoryGiB) $capC), (New-HistorySeed $c $t.AddDays(-1) (21 * $HistoryGiB) $capC), (New-HistorySeed $d $t.AddDays(-1) (300 * $HistoryGiB) $capD))
        # A reading is scripted for every old drive letter. None may ever be stored: the letter of a drive that was not found is never used.
        $old = @{ 'E:\' = @{ free = 1; capacity = 2 }; 'F:\' = @{ free = 1; capacity = 2 }; 'G:\' = @{ free = 1; capacity = 2 } }
        $steps = @(
            (New-HistoryStep $t (@{ 'C:\' = @{ free = 30 * $HistoryGiB; capacity = $capC }; 'D:\' = @{ free = 310 * $HistoryGiB; capacity = $capD } } + $old)),
            (New-HistoryStep $t.AddHours(1) (@{ 'C:\' = @{ free = 31 * $HistoryGiB; capacity = $capC }; 'D:\' = @{ unavailable = 'the device is not ready' } } + $old)))
        $drives = @(@{ mount = $c }, @{ name = 'Fixture USB'; mount = 'E:\'; lookupError = 5 }, @{ mount = $d },
            @{ name = 'Fixture backup'; mount = 'F:\'; lookup = 'missing' }, @{ name = 'Fixture twin'; mount = 'G:\'; lookup = 'd:\' })
        Write-HistoryFixture $sandbox @() $steps 0 $drives
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window

        $first = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'R4 unavailable added drives' $c 3 $t (30 * $HistoryGiB) $database
        Check 'R4: the connected drives are saved and both unavailable drives are counted' ($first.Status['state'] -eq 'Displayed' -and $first.Status['saved'] -eq '2' -and $first.Status['attempted'] -eq '4') $first.Text
        Check 'R4: each unavailable drive is named with its reason' ($first.Text.StartsWith("$(Format-HistorySaved $c $t (30 * $HistoryGiB)) $HistoryDot 2 of 4 drives saved. Fixture USB was not recorded (unavailable: could not be located: ") -and
            $first.Text.EndsWith('). Fixture backup was not recorded (unavailable: not connected).') -and $first.Text -cnotmatch 'Fixture twin|\b[EFG]:') $first.Text
        Check 'R4: a failed lookup before D: did not stop D:, and the duplicate mount stored one row' ((Get-HistoryRows $database $d) -eq 2 -and (Get-HistoryRows $database $c) -eq 3 -and (Get-HistoryTotalRows $database) -eq 5) "total=$(Get-HistoryTotalRows $database)"
        # SQLite compares text by case here, so a row stored as 'd:\' would count as a stray.
        $strays = [int](Read-SqliteFixture $database "SELECT count(*) FROM volume_measurements WHERE volume_root NOT IN ('C:\', 'D:\')")[0]
        Check 'R4: nothing is stored under an old drive letter or a second spelling of D:' ($strays -eq 0) "strays=$strays"
        Write-Host ("R4 evidence: feedback {0}; rows C:={1} D:={2} total={3} other={4}." -f $first.Status['state'], (Get-HistoryRows $database $c), (Get-HistoryRows $database $d), (Get-HistoryTotalRows $database), $strays)
        Write-Host ("R4 evidence: saved={0} attempted={1}" -f $first.Status['saved'], $first.Status['attempted'])

        $second = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'R4 with D: unavailable as well' $c 4 $t.AddHours(1) (31 * $HistoryGiB) $database
        Check 'R4: every drive that was not recorded is listed in drive order' ($second.Status['saved'] -eq '1' -and $second.Status['attempted'] -eq '4' -and
            $second.Text -match "^$([regex]::Escape((Format-HistorySaved $c $t.AddHours(1) (31 * $HistoryGiB)))) . 1 of 4 drives saved\. Fixture USB was not recorded \(unavailable: could not be located: .*\)\. D: was not recorded \(unavailable: the device is not ready\)\. Fixture backup was not recorded \(unavailable: not connected\)\.$") $second.Text
        Check 'R4: unavailable drives stored no row and no zero' ((Get-HistoryRows $database $d) -eq 2 -and (Get-HistoryTotalRows $database) -eq 6 -and
            [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements WHERE free_bytes <= 2')[0] -eq 0)
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# R1, R2 and R3 together: a stale refresh, a failed reload and a slow drive in one request, with
# Retry display used while the request is still running.
function Invoke-StaleSlowAndFailedReloadTogether {
    $c = 'C:\'; $d = 'D:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $capC = 500 * $HistoryGiB; $capD = 1000 * $HistoryGiB
        Invoke-SqliteFixture $database @((New-HistorySeed $c $t.AddDays(-2) (20 * $HistoryGiB) $capC), (New-HistorySeed $c $t.AddDays(-1) (21 * $HistoryGiB) $capC), (New-HistorySeed $d $t.AddDays(-1) (300 * $HistoryGiB) $capD))
        $locked = 'database is locked (fixture)'
        Write-HistoryFixture $sandbox @($c, $d) @(
            (New-HistoryStep $t @{ 'C:\' = @{ free = 30 * $HistoryGiB; capacity = $capC; reloadError = 'history read failed (fixture)' }; 'D:\' = @{ free = 310 * $HistoryGiB; capacity = $capD } }),
            (New-HistoryStep $t.AddHours(1) @{ 'C:\' = @{ free = 1; capacity = $capC; writeError = $locked }; 'D:\' = @{ free = 1; capacity = $capD; writeError = $locked } }))
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        Open-HistoryReadings $window
        $savedC = Format-HistorySaved $c $t (30 * $HistoryGiB)

        Set-HistoryGate $sandbox 'refresh-read'
        (FindName $window 'Refresh').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-HistoryGate $sandbox 'refresh-read'
        $seq = [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq']
        Set-HistoryGate $sandbox 'write-D'
        Invoke-HistoryButton $window 'RecordButton'
        Wait-HistoryGate $sandbox 'write-D'
        Wait-History { (Get-HistoryStatus $window 'RecordFeedbackText')['unshown'] -eq 'm:4' } 'the failed reload after the C: commit'
        $pending = Get-HistoryFeedback $window
        $chart = (FindId $window 'ChartCanvas').Current.ItemStatus
        Check 'Combined: C: is saved but not shown while D: is held' ($pending.Status['state'] -eq 'Recording' -and (Get-HistoryRows $database $c) -eq 3 -and (Get-HistoryRows $database $d) -eq 1 -and
            (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '2' -and -not (Test-HistoryHidden $window 'RetryDisplayButton') -and
            $pending.Text -eq "$savedC. A saved reading is not shown yet because history could not reload. Still recording other drives$HistoryEllipsis") "$($pending.Text) | $($pending.Raw)"

        $handled = Complete-StaleRead $window $sandbox
        $still = Get-HistoryFeedback $window
        Check 'Combined: the stale refresh is ignored and resolves nothing' ($handled.Ignored -eq 1 -and $handled.Applied -eq 0 -and $still.Raw -ceq $pending.Raw -and $still.Text -ceq $pending.Text -and
            (FindId $window 'ChartCanvas').Current.ItemStatus -ceq $chart -and -not (Test-HistoryHidden $window 'RetryDisplayButton')) "$($still.Text) | $($still.Raw)"

        # Retry display while the request is still running: it reads, shows C: and inserts nothing.
        Invoke-HistoryButton $window 'RetryDisplayButton'
        Wait-History { (Get-HistoryStatus $window 'RecordFeedbackText')['shown'] -eq 'm:4' } 'Retry display to show the C: reading'
        $null = Test-HistoryView $window 'Combined: Retry display during the request' $c 3 $t (30 * $HistoryGiB) $database
        $during = Get-HistoryFeedback $window
        Check 'Combined: the request is still running and has announced nothing' ($during.Status['state'] -eq 'Recording' -and [int]$during.Status['seq'] -eq $seq -and $during.Status['unshown'] -eq '' -and
            (Test-HistoryHidden $window 'RetryDisplayButton') -and (Get-HistoryRows $database $d) -eq 1 -and (Get-HistoryTotalRows $database) -eq 4 -and
            $during.Text -eq "$savedC. Still recording other drives$HistoryEllipsis") "$($during.Text) | $($during.Raw)"

        Clear-HistoryGate $sandbox 'write-D'
        Wait-History { [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq'] -gt $seq } 'the recording to finish'
        $final = Get-HistoryFeedback $window
        Check 'Combined: one final feedback names the saved reading and that it was reloaded' ($final.Status['state'] -eq 'Displayed' -and $final.Status['saved'] -eq '2' -and $final.Status['attempted'] -eq '2' -and
            [int]$final.Status['seq'] -eq $seq + 1 -and $final.Status['recovered'] -eq 'm:4' -and $final.Status['unshown'] -eq '' -and
            $final.Text -eq "$savedC $HistoryDot 2 of 2 drives saved. History reloaded.") "$($final.Text) | $($final.Raw)"
        $null = Test-HistoryView $window 'Combined: after the slow drive finished' $c 3 $t (30 * $HistoryGiB) $database
        Check 'Combined: one row per drive' ((Get-HistoryRows $database $d) -eq 2 -and (Get-HistoryTotalRows $database) -eq 5)

        # The next attempt fails outright. Nothing earlier is pending, so nothing earlier is mentioned.
        $chart = (FindId $window 'ChartCanvas').Current.ItemStatus
        $failed = Invoke-HistoryRecord $window
        Check 'Combined: a following failed attempt reports only its own failure' ($failed.Status['state'] -eq 'NotSaved' -and $failed.Status['unshown'] -eq '' -and $failed.Status['recovered'] -eq '' -and
            $failed.Text -eq "Nothing was recorded. C: was not recorded (could not be saved: $locked) $HistoryDot 0 of 2 drives saved. D: was not recorded (could not be saved: $locked). The history shown is from before this attempt." -and
            (FindId $window 'ChartCanvas').Current.ItemStatus -ceq $chart -and (Get-HistoryTotalRows $database) -eq 5 -and (Test-HistoryHidden $window 'RetryDisplayButton')) $failed.Text
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
