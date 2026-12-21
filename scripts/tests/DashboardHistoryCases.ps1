#Requires -Version 5.1
<#
T03 same-window free-space history cases for Test-DashboardUi.ps1 (dot-sourced; uses its Check, FindId,
FindName, Select-Tab, $A and $Tree). Everything runs in a New-JanitorSandbox sandbox with a temporary
database, seeded and inspected through SqliteFixture.ps1. Drive readings and times come from
dashboard-fixture.json in the sandbox, which the app reads only in sandbox mode, so no real drive is
measured and nothing outside the sandbox is written.
#>
. (Join-Path $PSScriptRoot 'SqliteFixture.ps1')

# Diagnostics only: keyboard focus can be observed only while the app's window is the foreground window.
if (-not ('StorageChronicleTests.HistoryNative' -as [type])) {
    Add-Type -Namespace StorageChronicleTests -Name HistoryNative -MemberDefinition '[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();'
}
function Test-HistoryForeground($App) {
    $App.Process.Refresh()
    return [StorageChronicleTests.HistoryNative]::GetForegroundWindow() -eq $App.Process.MainWindowHandle
}

$HistoryInvariant = [Globalization.CultureInfo]::InvariantCulture
$HistoryGiB = 1073741824L
$HistoryDot = [string][char]0x00B7 # the app's separator; this file stays ASCII for Windows PowerShell 5.1

function Start-HistoryApp([string]$Sandbox) {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $Sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $Sandbox 'snapshots.db'
    $app = [Diagnostics.Process]::Start($start)
    try {
        # The first window handle can be a transient one without content, so look again until the dashboard is there.
        $window = $null; $status = $null
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while (-not $status -and [DateTime]::UtcNow -lt $deadline -and -not $app.HasExited) {
            Start-Sleep -Milliseconds 200
            $app.Refresh()
            if ($app.MainWindowHandle -eq [IntPtr]::Zero) { continue }
            try {
                $window = $A::FromHandle($app.MainWindowHandle)
                $status = $window.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, 'DashboardStatusText'))
            } catch [Windows.Automation.ElementNotAvailableException] { $status = $null }
        }
        if (-not $status) { throw 'The app window did not appear.' }
        if (-not (Wait-Text $status 'Nothing was scanned or cleaned' 40)) { throw 'The dashboard did not finish loading.' }
        return [pscustomobject]@{ Process = $app; Window = $window }
    } catch {
        if (-not $app.HasExited) { try { $app.Kill() } catch { }; $null = $app.WaitForExit(5000) } # never leave a sandboxed app behind
        throw
    }
}

function Stop-HistoryApp($App) {
    if (-not $App -or $App.Process.HasExited) { return }
    $null = $App.Process.CloseMainWindow()
    if (-not $App.Process.WaitForExit(20000)) { try { $App.Process.Kill() } catch { }; $null = $App.Process.WaitForExit(5000) }
}

# The chart, table and feedback expose machine-readable state as "key=value;key=value" item status.
function Get-HistoryStatus($Window, [string]$Id) {
    $map = @{}
    foreach ($pair in ([string](FindId $Window $Id).Current.ItemStatus).Split(';')) {
        $at = $pair.IndexOf('=')
        if ($at -gt 0) { $map[$pair.Substring(0, $at)] = $pair.Substring($at + 1) }
    }
    return $map
}

# A collapsed element is absent from the automation tree; a scrolled-away one reports IsOffscreen.
function Test-HistoryHidden($Window, [string]$Id) {
    $found = $Window.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id))
    return (-not $found) -or $found.Current.IsOffscreen
}

function Get-HistoryTable($Window) {
    $grid = FindId $Window 'SeriesGrid'
    $pattern = $grid.GetCurrentPattern([Windows.Automation.GridPattern]::Pattern)
    $first = if ($pattern.Current.RowCount -gt 0) { 0..3 | ForEach-Object { $pattern.GetItem(0, $_).Current.Name } } else { @() }
    return [pscustomobject]@{ Rows = $pattern.Current.RowCount; First = @($first) }
}

function Get-HistoryRows([string]$Database, [string]$Volume) {
    return [int](Read-SqliteFixture $Database "SELECT count(*) FROM volume_measurements WHERE volume_root='$Volume'")[0]
}

function Get-SelectedHistoryDrive($Window) {
    $selection = (FindId $Window 'SeriesChoice').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($selection.Count -gt 0) { return $selection[0].Current.Name }
    return ''
}

function Select-HistoryDrive($Window, [string]$Drive) {
    $choice = FindId $Window 'SeriesChoice'
    $expand = $choice.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $wanted = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem),
        [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Drive))
    # The drop-down items exist for automation only while the list is open; wait for them instead of guessing a delay.
    $item = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (-not $item -and [DateTime]::UtcNow -lt $deadline) {
        if ($expand.Current.ExpandCollapseState -ne 'Expanded') { $expand.Expand() }
        Start-Sleep -Milliseconds 150
        $item = $choice.FindFirst($Tree::Descendants, $wanted)
    }
    if (-not $item) { throw "Drive '$Drive' is not offered." }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $expand.Collapse()
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ((Get-SelectedHistoryDrive $Window) -ne $Drive -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
}

# Clicks Record once and waits, without touching the window again, until that recording has finished.
function Invoke-HistoryRecord($Window, [int]$TimeoutSeconds = 20) {
    $before = [int](Get-HistoryStatus $Window 'RecordFeedbackText')['seq']
    $chartBefore = (FindId $Window 'ChartCanvas').Current.ItemStatus
    $watch = [Diagnostics.Stopwatch]::StartNew()
    (FindId $Window 'RecordButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $chartChangedMs = $null
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if ($null -eq $chartChangedMs -and (FindId $Window 'ChartCanvas').Current.ItemStatus -cne $chartBefore) { $chartChangedMs = $watch.ElapsedMilliseconds }
        $status = Get-HistoryStatus $Window 'RecordFeedbackText'
        if ([int]$status['seq'] -gt $before) {
            return [pscustomobject]@{ Status = $status; Text = (FindId $Window 'RecordFeedbackText').Current.Name
                ObservedMs = $(if ($null -ne $chartChangedMs) { $chartChangedMs } else { $watch.ElapsedMilliseconds }) }
        }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The recording did not finish in time.'
}

# $Drives, when given, replaces $Mounts: entries with a name, lookup or lookupError are enrolled added drives.
function Write-HistoryFixture([string]$Sandbox, [string[]]$Mounts, $Steps, [int]$RefreshReadDelayMs = 0, $Drives = $null) {
    $document = [ordered]@{ mounts = $Mounts; refreshReadDelayMs = $RefreshReadDelayMs; steps = @($Steps) }
    if ($Drives) { $document['drives'] = @($Drives) }
    [IO.File]::WriteAllText((Join-Path $Sandbox 'dashboard-fixture.json'), ($document | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
}

function New-HistoryStep([DateTimeOffset]$Utc, [hashtable]$Drives, [int]$WriteDelayMs = 0, [string]$ReloadError) {
    $step = [ordered]@{ utc = $Utc.ToString('O', $HistoryInvariant); writeDelayMs = $WriteDelayMs; drives = $Drives }
    if ($ReloadError) { $step['reloadError'] = $ReloadError }
    return $step
}

# Gates: while <sandbox>\dashboard-gates\NAME.hold exists, the app waits at that point after writing NAME.reached.
# Ordering is therefore observed, never timed. Points: resolve-X, probe-X, write-X (drive letter X) and refresh-read.
function Get-HistoryGatePath([string]$Sandbox, [string]$Name, [string]$Kind) { Join-Path (Join-Path $Sandbox 'dashboard-gates') "$Name.$Kind" }

function Set-HistoryGate([string]$Sandbox, [string]$Name, [string]$FailWith) {
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $Sandbox 'dashboard-gates')
    foreach ($kind in 'reached', 'fail') { Remove-Item -LiteralPath (Get-HistoryGatePath $Sandbox $Name $kind) -Force -ErrorAction SilentlyContinue }
    if ($FailWith) { [IO.File]::WriteAllText((Get-HistoryGatePath $Sandbox $Name 'fail'), $FailWith) }
    [IO.File]::WriteAllText((Get-HistoryGatePath $Sandbox $Name 'hold'), 'hold')
}

function Wait-HistoryGate([string]$Sandbox, [string]$Name, [int]$Seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (-not (Test-Path -LiteralPath (Get-HistoryGatePath $Sandbox $Name 'reached'))) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The app never reached the '$Name' gate." }
        Start-Sleep -Milliseconds 25
    }
}

function Test-HistoryGateReached([string]$Sandbox, [string]$Name) { Test-Path -LiteralPath (Get-HistoryGatePath $Sandbox $Name 'reached') }

function Clear-HistoryGate([string]$Sandbox, [string]$Name) { Remove-Item -LiteralPath (Get-HistoryGatePath $Sandbox $Name 'hold') -Force }

# Waits until a condition on live window state holds. Used only for state the app is certain to reach.
function Wait-History([scriptblock]$Condition, [string]$What, [int]$Seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (-not (& $Condition)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out waiting for: $What" }
        Start-Sleep -Milliseconds 25
    }
}

# History reads the dashboard has finished handling, including reads whose result was ignored.
function Get-HistoryReads($Window) { Get-HistoryStatus $Window 'SeriesText' }

function Get-HistoryFeedback($Window) {
    $element = FindId $Window 'RecordFeedbackText'
    return [pscustomobject]@{ Text = $element.Current.Name; Status = (Get-HistoryStatus $Window 'RecordFeedbackText'); Raw = $element.Current.ItemStatus }
}

function Invoke-HistoryButton($Window, [string]$Id) { (FindId $Window $Id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }

function Get-HistoryMaxRow([string]$Database, [string]$Volume) {
    return [string](Read-SqliteFixture $Database "SELECT coalesce(max(id), 0) FROM volume_measurements WHERE volume_root='$Volume'")[0]
}

function New-HistorySeed([string]$Volume, [DateTimeOffset]$Utc, [long]$Free, [long]$Capacity) {
    "INSERT INTO volume_measurements (volume_root, observed_utc, free_bytes, capacity_bytes, source) VALUES ('$Volume', '{0}', $Free, $Capacity, 'Recorded on dashboard');" -f $Utc.ToString('O', $HistoryInvariant)
}

function Format-HistoryLocal([DateTimeOffset]$Utc) { $Utc.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss', $HistoryInvariant) }
function Format-HistoryGiB([long]$Bytes) { ($Bytes / $HistoryGiB).ToString('N2') + ' GiB' }

# Asserts that the count, summary, latest label, table and rendered chart marker all show one reading.
function Test-HistoryView($Window, [string]$Label, [string]$Drive, [int]$Count, [DateTimeOffset]$Utc, [long]$Bytes, [string]$Database) {
    $chart = Get-HistoryStatus $Window 'ChartCanvas'
    $gridState = Get-HistoryStatus $Window 'SeriesGrid'
    $table = Get-HistoryTable $Window
    $summary = (FindId $Window 'SeriesText').Current.Name
    $latest = (FindId $Window 'LatestReadingText').Current.Name
    $row = [long](Read-SqliteFixture $Database "SELECT max(id) FROM volume_measurements WHERE volume_root='$Drive'")[0]
    $local = Format-HistoryLocal $Utc
    $free = Format-HistoryGiB $Bytes
    $name = $Drive.TrimEnd('\')
    Check "$Label`: the drive selection is still $name" ((Get-SelectedHistoryDrive $Window) -eq $Drive) (Get-SelectedHistoryDrive $Window)
    Check "$Label`: the summary shows $Count readings of $name" ($summary.StartsWith("$Count reading(s) of $name,")) $summary
    Check "$Label`: the table has $Count rows with the new time, value and source first" ($table.Rows -eq $Count -and
        $table.First[0] -eq $local -and $table.First[1] -eq $free -and $table.First[3] -eq 'Recorded on dashboard') "rows=$($table.Rows) first=$($table.First -join ' | ')"
    Check "$Label`: the latest label shows the new reading" ($latest -eq "Latest reading: $free free $HistoryDot $local $HistoryDot Recorded on dashboard") $latest
    Check "$Label`: the chart draws $Count markers and the last one is stored row m:$row" ($chart['markers'] -eq "$Count" -and $chart['latest'] -eq "m:$row" -and
        $chart['latestBytes'] -eq "$Bytes" -and $chart['latestUtc'] -eq $Utc.UtcDateTime.ToString('O', $HistoryInvariant) -and $chart['drive'] -eq $Drive) (FindId $Window 'ChartCanvas').Current.ItemStatus
    Check "$Label`: chart and table come from the same view" ($chart['view'] -eq $gridState['view'] -and $gridState['first'] -eq $chart['latest'] -and $gridState['rows'] -eq "$Count")
    Check "$Label`: the database holds $Count $name readings" ((Get-HistoryRows $Database $Drive) -eq $Count) "db=$(Get-HistoryRows $Database $Drive)"
    return $chart
}

function Invoke-RecordSameDriveUpdatesHistoryWithoutRestart {
    $c = 'C:\'; $d = 'D:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        # Let the app create the schema, then seed 26 C: readings over an uneven month and four D: readings.
        $app = Start-HistoryApp $sandbox
        Stop-HistoryApp $app
        $origin = [DateTimeOffset]::new(2026, 11, 1, 9, 0, 0, [TimeSpan]::Zero)
        $seed = @(for ($i = 0; $i -lt 26; $i++) {
            $when = if ($i -lt 6) { $origin.AddDays($i) } else { $origin.AddDays(20).AddHours(($i - 6) * 5) } # a long gap, then a dense recent cluster
            "INSERT INTO volume_measurements (volume_root, observed_utc, free_bytes, capacity_bytes, source) VALUES ('C:\', '{0}', {1}, {2}, 'Recorded on dashboard');" -f
                $when.ToString('O', $HistoryInvariant), (20 * $HistoryGiB + ($i % 7) * $HistoryGiB / 4), (500 * $HistoryGiB)
        })
        $seed += @(for ($i = 0; $i -lt 4; $i++) {
            "INSERT INTO volume_measurements (volume_root, observed_utc, free_bytes, capacity_bytes, source) VALUES ('D:\', '{0}', {1}, {2}, 'Recorded on dashboard');" -f
                $origin.AddDays($i * 6).ToString('O', $HistoryInvariant), ((300 + $i) * $HistoryGiB), (1000 * $HistoryGiB)
        })
        Invoke-SqliteFixture $database $seed

        $t = [DateTimeOffset]::new(2026, 11, 26, 10, 0, 0, [TimeSpan]::Zero)
        $cap = @{ c = 500 * $HistoryGiB; d = 1000 * $HistoryGiB }
        function Both([long]$FreeC, [long]$FreeD) { @{ 'C:\' = @{ free = $FreeC; capacity = $cap.c }; 'D:\' = @{ free = $FreeD; capacity = $cap.d } } }
        $v1 = [long](40.5 * $HistoryGiB); $v3 = 41 * $HistoryGiB; $v4 = 42 * $HistoryGiB; $v6 = 43 * $HistoryGiB; $v7 = 44 * $HistoryGiB; $v8 = 45 * $HistoryGiB
        $steps = @(
            (New-HistoryStep $t (Both $v1 ([long](300.25 * $HistoryGiB)))),                        # 1: a clearly different value
            (New-HistoryStep $t.AddMilliseconds(400) (Both $v1 ([long](300.25 * $HistoryGiB)))),   # 2: identical value, same second
            (New-HistoryStep $t.AddHours(1) (Both $v3 (310 * $HistoryGiB))),                       # 3: recorded with D: selected
            (New-HistoryStep $t.AddHours(2) @{ 'C:\' = @{ free = $v4; capacity = $cap.c }; 'D:\' = @{ unavailable = 'not connected' } }), # 4: partial
            (New-HistoryStep $t.AddHours(2.5) @{ 'C:\' = @{ free = $v4; capacity = $cap.c; writeError = 'database is locked (fixture)' }
                                                 'D:\' = @{ free = 1; capacity = $cap.d; writeError = 'database is locked (fixture)' } }),     # 5: every write fails
            (New-HistoryStep $t.AddHours(3) (Both $v6 (320 * $HistoryGiB)) 0 'history read failed (fixture)'),                              # 6: saved, reload fails
            (New-HistoryStep $t.AddHours(4) (Both $v7 (330 * $HistoryGiB))),                       # 7: races a slow earlier refresh
            (New-HistoryStep $t.AddHours(5) (Both $v8 (340 * $HistoryGiB)) 6000),                  # 8: slow write, clicked repeatedly
            (New-HistoryStep $t.AddHours(6) (Both 1 1))                                            # 9: must never be consumed
        )
        Write-HistoryFixture $sandbox @($c, $d) $steps

        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        (FindId $window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Start-Sleep -Milliseconds 600
        $before = Get-HistoryStatus $window 'ChartCanvas'
        Check 'RecordSameDriveUpdatesHistoryWithoutRestart: starts with 26 C: readings drawn and listed' ($before['markers'] -eq '26' -and (Get-HistoryTable $window).Rows -eq 26 -and
            (Get-SelectedHistoryDrive $window) -eq $c -and (Get-HistoryRows $database $c) -eq 26) (FindId $window 'ChartCanvas').Current.ItemStatus
        $retryHiddenAtStart = Test-HistoryHidden $window 'RetryDisplayButton'
        $record = FindId $window 'RecordButton'
        $record.SetFocus()
        Start-Sleep -Milliseconds 800 # let the expander and focus scrolling settle before measuring
        $buttonTop = $record.Current.BoundingRectangle.Top
        $focusBefore = "focus=$($record.Current.HasKeyboardFocus) foreground=$(Test-HistoryForeground $app)" # reported if the focus check fails

        # 1. One click, then only observe. 26 -> 27 in the same window.
        $first = Invoke-HistoryRecord $window
        $foregroundAfter = Test-HistoryForeground $app
        # Measure before reading table cells: asking UI Automation for a cell scrolls that row into view.
        $kept = [pscustomobject]@{ Focus = $record.Current.HasKeyboardFocus; Enabled = $record.Current.IsEnabled; Top = $record.Current.BoundingRectangle.Top
            Expanded = (FindId $window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState }
        $chart27 = Test-HistoryView $window 'Record 27' $c 27 $t $v1 $database
        Check 'Record 27: feedback names the drive, time, value and saved drives' ($first.Text -eq "C: recorded at $($t.ToLocalTime().ToString('HH:mm:ss')) $HistoryDot $(Format-HistoryGiB $v1) free $HistoryDot 2 of 2 drives saved." -and
            $first.Status['state'] -eq 'Displayed') $first.Text
        Check 'Record 27: the last marker moved to the new value' ($chart27['latestY'] -ne $before['latestY'] -and $chart27['latest'] -ne $before['latest']) "before=$($before['latestX']),$($before['latestY']) after=$($chart27['latestX']),$($chart27['latestY'])"
        Check 'Record 27: one row was stored per saved drive' ((Get-HistoryRows $database $d) -eq 5)
        Check 'Record 27: keyboard focus, the expander and the scroll position are kept' ($kept.Focus -and $kept.Enabled -and $kept.Expanded -eq 'Expanded' -and
            [Math]::Abs($kept.Top - $buttonTop) -le 2) "focus=$($kept.Focus) expanded=$($kept.Expanded) top=$($kept.Top) was=$buttonTop | before the click: $focusBefore | app window in the foreground afterwards: $foregroundAfter"
        Write-Host ("Record-to-display latency: {0} ms in the app; chart change observed {1} ms after the click. Rendered marker: {2} at ({3}, {4})." -f
            $first.Status['displayMs'], $first.ObservedMs, $chart27['latest'], $chart27['latestX'], $chart27['latestY'])

        # 2. Again without switching drives: identical value, 0.4 s later. 27 -> 28.
        $second = Invoke-HistoryRecord $window
        $chart28 = Test-HistoryView $window 'Record 28 (identical value, same second)' $c 28 $t.AddMilliseconds(400) $v1 $database
        Check 'Record 28: a new marker identity is drawn although the value is unchanged' ($chart28['latest'] -ne $chart27['latest'] -and $chart28['latestY'] -eq $chart27['latestY'] -and
            [int]$chart28['view'] -gt [int]$chart27['view']) "27=$($chart27['latest']) 28=$($chart28['latest'])"
        Check 'Record 28: both same-second readings are listed' ((Get-HistoryTable $window).Rows -eq 28 -and $second.Status['state'] -eq 'Displayed' -and (Get-HistoryRows $database $d) -eq 6)

        # 3. D: selected. The selected drive's history updates, and C: is current when shown again.
        Select-HistoryDrive $window $d
        $third = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'Record with D: selected' $d 7 $t.AddHours(1) (310 * $HistoryGiB) $database
        Check 'Record with D: selected: feedback leads with D:' ($third.Text.StartsWith("D: recorded at $($t.AddHours(1).ToLocalTime().ToString('HH:mm:ss')) $HistoryDot $(Format-HistoryGiB (310 * $HistoryGiB)) free $HistoryDot 2 of 2 drives saved.")) $third.Text
        Select-HistoryDrive $window $c
        $null = Test-HistoryView $window 'Back on C: after recording under D:' $c 29 $t.AddHours(1) $v3 $database

        # 4. Partial save: C: is stored, D: is unavailable. Both outcomes are named; D: gets no row and no zero.
        $partial = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'Partial save' $c 30 $t.AddHours(2) $v4 $database
        Check 'Partial save: both outcomes are named' ($partial.Text -match '1 of 2 drives saved\. D: was not recorded \(unavailable: not connected\)\.$' -and $partial.Text.StartsWith('C: recorded at')) $partial.Text
        Check 'Partial save: the unavailable drive stored nothing' ((Get-HistoryRows $database $d) -eq 7)

        # 5. Every write fails: nothing is stored and the previous history stays exactly as drawn.
        $chartBeforeFailure = (FindId $window 'ChartCanvas').Current.ItemStatus
        $failed = Invoke-HistoryRecord $window
        Check 'Write failure: says nothing was recorded and why' ($failed.Status['state'] -eq 'NotSaved' -and $failed.Text.StartsWith('Nothing was recorded.') -and
            $failed.Text -match 'could not be saved: database is locked \(fixture\)' -and $failed.Text.EndsWith('The history shown is from before this attempt.')) $failed.Text
        Check 'Write failure: the previous chart, table and rows are untouched' ((FindId $window 'ChartCanvas').Current.ItemStatus -ceq $chartBeforeFailure -and
            (Get-HistoryTable $window).Rows -eq 30 -and (Get-HistoryRows $database $c) -eq 30 -and (Get-HistoryRows $database $d) -eq 7)
        Check 'Write failure: the Record button works again' ((FindId $window 'RecordButton').Current.IsEnabled)

        # 6. Saved, but the reload fails: reported as saved, with a read-only Retry display.
        $unshown = Invoke-HistoryRecord $window
        $retry = FindId $window 'RetryDisplayButton'
        Check 'Before any failed reload, Retry display is not offered' $retryHiddenAtStart
        Check 'Saved but not shown: says Saved and that history could not reload' ($unshown.Status['state'] -eq 'SavedNotDisplayed' -and
            $unshown.Text.StartsWith('Saved. History could not reload. C: recorded at') -and $unshown.Text -match '2 of 2 drives saved') $unshown.Text
        Check 'Saved but not shown: the row is stored while the window still shows 30' ((Get-HistoryRows $database $c) -eq 31 -and (Get-HistoryTable $window).Rows -eq 30 -and
            (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '30' -and -not (Test-HistoryHidden $window 'RetryDisplayButton'))
        $rowsBeforeRetry = [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements')[0]
        $retry.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ((Get-HistoryStatus $window 'ChartCanvas')['markers'] -ne '31' -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
        $null = Test-HistoryView $window 'Retry display' $c 31 $t.AddHours(3) $v6 $database
        Check 'Retry display: inserts nothing' ([int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements')[0] -eq $rowsBeforeRetry)
        Check 'Retry display: feedback still reports the saved reading and the button is gone' ((FindId $window 'RecordFeedbackText').Current.Name -match '^C: recorded at .* 2 of 2 drives saved\. History reloaded\.$' -and
            (Test-HistoryHidden $window 'RetryDisplayButton')) (FindId $window 'RecordFeedbackText').Current.Name

        # 7. A slow refresh that read before the recording arrives afterwards. It must not win.
        Write-HistoryFixture $sandbox @($c, $d) $steps 3000
        (FindName $window 'Refresh').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 400 # the refresh has read 31 rows and is holding them
        $raced = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'Record during a slow refresh' $c 32 $t.AddHours(4) $v7 $database
        Start-Sleep -Milliseconds 4000 # the stale read has returned by now
        $null = Test-HistoryView $window 'After the stale refresh returned' $c 32 $t.AddHours(4) $v7 $database
        Check 'After the stale refresh returned: the record feedback is still shown' ((FindId $window 'RecordFeedbackText').Current.Name -ceq $raced.Text -and
            (Test-HistoryHidden $window 'HistoryNoticeText')) (FindId $window 'RecordFeedbackText').Current.Name
        Write-HistoryFixture $sandbox @($c, $d) $steps 0

        # 8. Repeated activation while a slow recording runs: exactly one reading per drive.
        $seq = [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq']
        $button = FindId $window 'RecordButton'
        $invoke = $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        # The scripted write takes 6 s. Every extra activation below must land while it is still running.
        $refused = 0; $disabledSeen = $false
        foreach ($again in 1..5) {
            Start-Sleep -Milliseconds 100
            if (-not $button.Current.IsEnabled) { $disabledSeen = $true }
            try { $invoke.Invoke() } catch { $refused++ }
        }
        $stillRunning = [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq'] -eq $seq
        Check 'Rapid repeated clicks: every extra activation arrived while the recording was running' $stillRunning
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([int](Get-HistoryStatus $window 'RecordFeedbackText')['seq'] -le $seq -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
        Start-Sleep -Milliseconds 1500 # a second recording, had one been accepted, would have finished by now
        $null = Test-HistoryView $window 'Rapid repeated clicks' $c 33 $t.AddHours(5) $v8 $database
        Check 'Rapid repeated clicks: the button was disabled meanwhile and one recording ran' ($disabledSeen -and $refused -ge 1 -and
            [int](Get-HistoryStatus $window 'RecordFeedbackText')['seq'] -eq $seq + 1 -and (Get-HistoryRows $database $d) -eq 10 -and $button.Current.IsEnabled) "refused=$refused seq=$((Get-HistoryStatus $window 'RecordFeedbackText')['seq']) was=$seq"

        # 9. Display actions never write, and a hidden then reopened dashboard draws the latest state.
        $rows = [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements')[0]
        (FindName $window 'Refresh').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Select-HistoryDrive $window $d
        Select-HistoryDrive $window $c
        Select-Tab $window 'File changes'
        Start-Sleep -Milliseconds 700
        Select-Tab $window 'Dashboard'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ((Get-HistoryStatus $window 'ChartCanvas')['markers'] -ne '33' -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        Start-Sleep -Milliseconds 800
        $null = Test-HistoryView $window 'Hidden and reopened dashboard' $c 33 $t.AddHours(5) $v8 $database
        Check 'Refresh, drive changes and tab changes insert nothing' ([int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements')[0] -eq $rows)

        # 10. Restart only now: everything persisted once, with no duplicates.
        Stop-HistoryApp $app
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        (FindId $window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Start-Sleep -Milliseconds 600
        $null = Test-HistoryView $window 'After restart' $c 33 $t.AddHours(5) $v8 $database
        $duplicates = [int](Read-SqliteFixture $database 'SELECT count(*) FROM (SELECT volume_root, observed_utc FROM volume_measurements GROUP BY 1, 2 HAVING count(*) > 1)')[0]
        Check 'After restart: 33 C: and 10 D: rows, none duplicated' ((Get-HistoryRows $database $c) -eq 33 -and (Get-HistoryRows $database $d) -eq 10 -and $duplicates -eq 0 -and
            [int](Read-SqliteFixture $database 'SELECT count(*) FROM volume_measurements')[0] -eq $rows) "duplicates=$duplicates"
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# One available drive, starting from an empty history: a genuine zero is a reading; unavailable is not.
function Invoke-RecordFirstReadingOnOneDrive {
    $c = 'C:\'
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $database = Join-Path $sandbox 'snapshots.db'
    $app = $null
    try {
        $t = [DateTimeOffset]::new(2026, 11, 27, 10, 0, 0, [TimeSpan]::Zero)
        $capacity = 500 * $HistoryGiB
        Write-HistoryFixture $sandbox @($c) @(
            (New-HistoryStep $t @{ 'C:\' = @{ free = 0; capacity = $capacity } }),                       # a genuine zero
            (New-HistoryStep $t.AddMinutes(1) @{ 'C:\' = @{ unavailable = 'the device is not ready' } }), # unavailable
            (New-HistoryStep $t.AddMinutes(2) @{ 'C:\' = @{ free = [long](12.25 * $HistoryGiB); capacity = $capacity } })
        )
        $app = Start-HistoryApp $sandbox
        $window = $app.Window
        (FindId $window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Start-Sleep -Milliseconds 600
        Check 'Empty history: no reading, no marker and an explanation' ((Get-HistoryStatus $window 'ChartCanvas')['empty'] -eq 'true' -and (Get-HistoryTable $window).Rows -eq 0 -and
            (FindId $window 'SeriesText').Current.Name.StartsWith('No free-space readings yet.') -and (Get-HistoryRows $database $c) -eq 0) (FindId $window 'ChartCanvas').Current.ItemStatus

        $zero = Invoke-HistoryRecord $window
        $chart = Test-HistoryView $window 'First reading (a real zero)' $c 1 $t 0 $database
        Check 'First reading: a real zero is plotted as zero and one drive is saved' ($chart['latestBytes'] -eq '0' -and $zero.Text.EndsWith("0.00 GiB free $HistoryDot 1 of 1 drives saved.") -and
            (FindId $window 'SeriesText').Current.Name -match 'Too few readings to show a trend') $zero.Text

        $offline = Invoke-HistoryRecord $window
        Check 'Unavailable drive: nothing is stored or plotted, and the zero reading stays' ($offline.Status['state'] -eq 'NotSaved' -and
            $offline.Text -match 'C: was not recorded \(unavailable: the device is not ready\)' -and (Get-HistoryRows $database $c) -eq 1 -and
            (Get-HistoryStatus $window 'ChartCanvas')['markers'] -eq '1' -and (Get-HistoryStatus $window 'ChartCanvas')['latestBytes'] -eq '0') $offline.Text

        $null = Invoke-HistoryRecord $window
        $null = Test-HistoryView $window 'Second reading on one drive' $c 2 $t.AddMinutes(2) ([long](12.25 * $HistoryGiB)) $database
    } finally {
        Stop-HistoryApp $app
        if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
