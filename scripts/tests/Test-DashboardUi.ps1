#Requires -Version 5.1
<#
Dashboard UI test in an isolated sandbox with a temporary database. Checks that the app opens on
the dashboard without scanning, previewing or cleaning, that panels describe missing evidence,
that two scans fill the free-space readings table, and that the Compare link selects the right
snapshot pair without running the comparison. It then runs the same-window recording cases in
DashboardHistoryCases.ps1 (RecordSameDriveUpdatesHistoryWithoutRestart). Exit code = failures.
#>
[CmdletBinding()]
param([string]$AppPath, [string]$ScreenshotDirectory)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
if (-not $AppPath) { $AppPath = Join-Path $repo 'StorageChronicle.App\bin\Release\net10.0-windows\StorageChronicle.App.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [Windows.Automation.AutomationElement]
$Tree = [Windows.Automation.TreeScope]
$sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
$fixture = Join-Path $sandbox 'scan-fixture'
$null = [IO.Directory]::CreateDirectory($fixture)
1..3 | ForEach-Object { [IO.File]::WriteAllBytes((Join-Path $fixture "file$_.bin"), [byte[]]::new(2048 * $_)) }
$failures = 0
$process = $null
function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name $Detail" }
}
function FindId($Root, [string]$Id, [int]$Seconds = 15) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $found = $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id))
        if ($found) { return $found }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "UI element '$Id' was not found."
}
function FindName($Root, [string]$Name) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name)) }
function Select-Tab($Window, [string]$Name) { (FindName $Window $Name).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Wait-Text($Element, [string]$Pattern, [int]$Seconds = 60) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $deadline) { if ($Element.Current.Name -match $Pattern) { return $true }; Start-Sleep -Milliseconds 300 }
    return $false
}
function Texts($Root) { ($Root.FindAll($Tree::Descendants, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join "`n" }

try {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watch.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
    $window = $A::FromHandle($process.MainWindowHandle)
    $dashboardStatus = FindId $window 'DashboardStatusText'
    Check 'the dashboard is the opening view' ((FindName $window 'Dashboard').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected)
    Check 'the dashboard finishes loading' (Wait-Text $dashboardStatus 'Nothing was scanned or cleaned' 30) $dashboardStatus.Current.Name
    Write-Host ("Time to a loaded dashboard: {0:N1} s" -f $watch.Elapsed.TotalSeconds)
    $text = Texts $window
    Check 'missing preview evidence says Preview needed' ($text -match 'Preview needed')
    Check 'empty history is explained' ($text -match 'No snapshot has been taken yet')
    Check 'startup ran no cleanup' (-not (Test-Path -LiteralPath (Join-Path $sandbox 'config\runs')))
    Check 'startup created no snapshot' ($text -notmatch 'Last snapshot: #')

    Select-Tab $window 'File changes'
    $status = FindId $window 'StatusText'
    (FindId $window 'RootPathInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($fixture)
    (FindId $window 'ScanButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-Text $status 'Saved snapshot #1'
    Start-Sleep -Milliseconds 500
    (FindId $window 'ScanButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-Text $status 'Saved snapshot #2'

    Select-Tab $window 'Dashboard'
    $dashboardStatus = FindId $window 'DashboardStatusText'
    $null = Wait-Text $dashboardStatus 'Updated' 30
    Start-Sleep -Seconds 1
    # The readings table is the keyboard-readable form of the chart; expand it like a user would.
    (FindId $window 'ReadingsExpander').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 500
    $readings = (FindName $window 'Free-space readings')
    $rows = $readings.FindAll($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::DataItem))
    Check 'scans fill the readings table (start and end of each scan)' ($rows.Count -eq 4) "rows=$($rows.Count)"
    $compare = FindId $window 'ComparePairButton'
    Check 'an uncompared pair offers Compare instead of computing it' ($compare.Current.Name -match 'Compare #1 . #2') $compare.Current.Name
    if ($ScreenshotDirectory) {
        Add-Type -AssemblyName System.Drawing
        $rect = $window.Current.BoundingRectangle
        $bitmap = [Drawing.Bitmap]::new([int]$rect.Width, [int]$rect.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, $bitmap.Size)
        $null = [IO.Directory]::CreateDirectory($ScreenshotDirectory)
        $bitmap.Save((Join-Path $ScreenshotDirectory 'dashboard.png'))
        $graphics.Dispose(); $bitmap.Dispose()
    }
    $compare.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Seconds 1
    Check 'Compare opens File changes' ((FindName $window 'File changes').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected)
    $hint = FindId $window 'ComparisonHintText'
    Check 'the pair is selected and not compared automatically' ($hint.Current.Name -match '#1 and #2 are selected') $hint.Current.Name
    Check 'no comparison ran' ((FindId $window 'PageIndicatorText').Current.Name -match 'No comparison loaded')
    Select-Tab $window 'DiskJanitor'
    Start-Sleep -Seconds 2
    Check 'opening DiskJanitor from the dashboard does not preview' ((FindId $window 'RunButton').Current.IsEnabled -eq $false)

    # T02 UI regression: a previous-session overdue retry must not show as overdue or upcoming retry on
    # either Dashboard or DiskJanitor NextRunText, and saving a schedule must write version-2 ScheduleState
    # with a fresh generation while leaving Data untouched.
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    $process = $null
    $sandbox2 = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    try {
        $regPath = Join-Path $sandbox2 'registry.json'
        $regData = Get-Content -LiteralPath $regPath -Raw | ConvertFrom-Json
        $nowUtc = [DateTime]::UtcNow
        $oldSessionFt = [DateTime]::new(2024, 1, 1, 8, 0, 0, [DateTimeKind]::Utc).ToFileTimeUtc()
        $anchorFt = $nowUtc.AddMinutes(-10).ToFileTimeUtc()
        $staleAttemptFt = $nowUtc.AddMinutes(-20).ToFileTimeUtc()
        $staleRetryFt = $nowUtc.AddMinutes(-5).ToFileTimeUtc()
        $staleState = [ordered]@{
            version = 2; drive = 'System'; scheduleBound = $true; enabled = $true; minutes = 480; generation = 'ui-prev-gen-1'
            anchorFileTimeUtc = $anchorFt; lastSuccessFileTimeUtc = $null; lastOutcome = 'Failed: transient timeout'
            lastOutcomeAttemptFileTimeUtc = $staleAttemptFt
            attempt = [ordered]@{
                id = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'; drive = 'System'; reason = 'Regular'; startedFileTimeUtc = $staleAttemptFt
                completedFileTimeUtc = $staleAttemptFt; generation = 'ui-prev-gen-1'; sessionFileTimeUtc = $oldSessionFt
                state = 'Completed'; retryOrdinal = 0; outcome = 'Failed'; reasonText = 'transient timeout'; retryEligible = $true
            }
            retry = [ordered]@{
                dueFileTimeUtc = $staleRetryFt; ordinal = 1; issuingAttemptId = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
                generation = 'ui-prev-gen-1'; sessionFileTimeUtc = $oldSessionFt; drive = 'System'
            }
        }
        $regMap = [ordered]@{}
        foreach ($p in $regData.PSObject.Properties) { $regMap[$p.Name] = $p.Value }
        $regMap['SystemSchedule'] = @{ kind = 'String'; value = '1:480' }
        $regMap['SystemScheduleState'] = @{ kind = 'String'; value = ($staleState | ConvertTo-Json -Compress -Depth 6) }
        $regMap['SystemLastAutomaticCheck'] = @{ kind = 'QWord'; value = $anchorFt }
        $regMap['SystemNextRetry'] = @{ kind = 'QWord'; value = $staleRetryFt }
        $regMap['SystemRetryCount'] = @{ kind = 'DWord'; value = 1 }
        [IO.File]::WriteAllText($regPath, ($regMap | ConvertTo-Json -Depth 4))

        $start2 = [Diagnostics.ProcessStartInfo]::new($AppPath)
        $start2.UseShellExecute = $false
        $start2.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox2
        $start2.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox2 'snapshots.db'
        $process = [Diagnostics.Process]::Start($start2)
        $watch2 = [Diagnostics.Stopwatch]::StartNew()
        while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watch2.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
        $window2 = $A::FromHandle($process.MainWindowHandle)
        $dash2 = FindId $window2 'DashboardStatusText'
        $null = Wait-Text $dash2 'Nothing was scanned or cleaned' 30
        Start-Sleep -Milliseconds 500
        $dashText2 = Texts $window2
        Check 'T02 UI: Dashboard ignores previous-session overdue retry (not Overdue and no Retry about)' ($dashText2 -notmatch 'Overdue:' -and $dashText2 -notmatch 'Retry about') $dashText2

        Select-Tab $window2 'DiskJanitor'
        Start-Sleep -Seconds 2
        $nextRun = FindId $window2 'NextRunText'
        Check 'T02 UI: Schedule tab NextRunText ignores previous-session retry and shows ~8 h wait' ($nextRun.Current.Name -match 'Next automatic check: about .*in [78] h' -and $nextRun.Current.Name -notmatch 'due now|due since|Retry about') $nextRun.Current.Name

        # Save a new interval (720 min) from the UI and verify coherent v2 state record + fresh generation.
        (FindId $window2 'CheckMinutes').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('720')
        Start-Sleep -Milliseconds 300
        (FindId $window2 'SaveSchedule').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Text $nextRun 'in 1[12] h' 15
        Check 'T02 UI: saving 720 min updates NextRunText to ~12 h wait' ($nextRun.Current.Name -match 'Next automatic check: about .*in 1[12] h') $nextRun.Current.Name

        $savedReg = Get-Content -LiteralPath $regPath -Raw | ConvertFrom-Json
        $savedState = $savedReg.SystemScheduleState.value | ConvertFrom-Json
        Check 'T02 UI: saving writes version-2 ScheduleState with rotated generation, clears retry, keeps Data untouched' (
            $savedReg.SystemSchedule.value -eq '1:720' -and
            $savedState.version -eq 2 -and $savedState.scheduleBound -eq $true -and
            $savedState.enabled -eq $true -and $savedState.minutes -eq 720 -and
            $savedState.generation -cne 'ui-prev-gen-1' -and $null -eq $savedState.retry -and
            $null -eq $savedReg.PSObject.Properties['SystemNextRetry'] -and
            $savedReg.DataSchedule.value -eq '0:480'
        )
    } finally {
        if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
        $process = $null
        if ([IO.Directory]::Exists($sandbox2)) { Remove-Item -LiteralPath $sandbox2 -Recurse -Force -ErrorAction SilentlyContinue }
    }

    # R4 UI regression: InProgress check #2 after completed check #1 must show in-progress (never completed)
    # on both Dashboard and DiskJanitor NextRunText; saving a new schedule during it must not show check #2
    # as completed or active, and must instead show check #1's completion timestamp.
    $sandboxR4 = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    try {
        $regPathR4 = Join-Path $sandboxR4 'registry.json'
        $regDataR4 = Get-Content -LiteralPath $regPathR4 -Raw | ConvertFrom-Json
        $nowR4 = [DateTime]::UtcNow
        $t1R4 = $nowR4.AddHours(-6)
        $t2R4 = $nowR4.AddMinutes(-10)
        $t1LocalStr = $t1R4.ToLocalTime().ToString('g')
        $t2LocalStr = $t2R4.ToLocalTime().ToString('g')
        $r4State = [ordered]@{
            version = 2; drive = 'System'; scheduleBound = $true; enabled = $true; minutes = 480; generation = 'ui-r4-gen-1'
            anchorFileTimeUtc = $t1R4.ToFileTimeUtc(); lastSuccessFileTimeUtc = $t1R4.ToFileTimeUtc()
            lastOutcome = 'NoAction: ok'; lastOutcomeAttemptFileTimeUtc = $t1R4.ToFileTimeUtc()
            attempt = [ordered]@{
                id = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'; drive = 'System'; reason = 'Regular'
                startedFileTimeUtc = $t2R4.ToFileTimeUtc(); completedFileTimeUtc = $null
                generation = 'ui-r4-gen-1'; sessionFileTimeUtc = $t1R4.AddHours(-2).ToFileTimeUtc()
                state = 'InProgress'; retryOrdinal = 0; outcome = $null; reasonText = $null; retryEligible = $false
            }
            retry = $null
        }
        $regMapR4 = [ordered]@{}
        foreach ($p in $regDataR4.PSObject.Properties) { $regMapR4[$p.Name] = $p.Value }
        $regMapR4['SystemSchedule'] = @{ kind = 'String'; value = '1:480' }
        $regMapR4['SystemScheduleState'] = @{ kind = 'String'; value = ($r4State | ConvertTo-Json -Compress -Depth 6) }
        $regMapR4['SystemLastAutomaticCheck'] = @{ kind = 'QWord'; value = $t1R4.ToFileTimeUtc() }
        $regMapR4['SystemLastOutcome'] = @{ kind = 'String'; value = 'NoAction: ok' }
        [IO.File]::WriteAllText($regPathR4, ($regMapR4 | ConvertTo-Json -Depth 4))

        $startR4 = [Diagnostics.ProcessStartInfo]::new($AppPath)
        $startR4.UseShellExecute = $false
        $startR4.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandboxR4
        $startR4.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandboxR4 'snapshots.db'
        $process = [Diagnostics.Process]::Start($startR4)
        $watchR4 = [Diagnostics.Stopwatch]::StartNew()
        while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watchR4.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
        $winR4 = $A::FromHandle($process.MainWindowHandle)
        $null = Wait-Text (FindId $winR4 'DashboardStatusText') 'Nothing was scanned or cleaned' 30
        Start-Sleep -Milliseconds 500
        $dashR4Text = Texts $winR4
        Check 'R4 UI: Dashboard shows active InProgress attempt as unfinished (never completed)' (
            $dashR4Text.Contains($t2LocalStr) -and $dashR4Text -match 'in progress or did not finish' -and $dashR4Text -notmatch ([regex]::Escape($t2LocalStr) + ' completed')
        ) $dashR4Text

        Select-Tab $winR4 'DiskJanitor'
        Start-Sleep -Seconds 2
        $nextR4 = FindId $winR4 'NextRunText'
        Check 'R4 UI: Schedule tab NextRunText shows active InProgress attempt as unfinished (never completed)' (
            $nextR4.Current.Name.Contains($t2LocalStr) -and $nextR4.Current.Name -match 'in progress or did not finish' -and $nextR4.Current.Name -notmatch 'completed\.'
        ) $nextR4.Current.Name

        # Save a new schedule (720m) during the InProgress attempt: superseded check #2 must not appear as active or completed.
        (FindId $winR4 'CheckMinutes').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('720')
        Start-Sleep -Milliseconds 300
        (FindId $winR4 'SaveSchedule').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Text $nextR4 'completed\.' 15
        Check 'R4 UI: after saving new schedule, NextRunText shows prior check #1 completion (never superseded check #2)' (
            $nextR4.Current.Name.Contains($t1LocalStr) -and $nextR4.Current.Name -match 'completed\.' -and
            -not $nextR4.Current.Name.Contains($t2LocalStr) -and $nextR4.Current.Name -notmatch 'in progress'
        ) $nextR4.Current.Name
    } finally {
        if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
        $process = $null
        if ([IO.Directory]::Exists($sandboxR4)) { Remove-Item -LiteralPath $sandboxR4 -Recurse -Force -ErrorAction SilentlyContinue }
    }

    # R6 UI regression: legacy schedule with LastAttempt + LastSuccessfulCheck + LastOutcome (no ScheduleState).
    # Save a new interval, reopen, and verify both Dashboard and Schedule tab NextRunText preserve legacy attempt time & outcome.
    $sandboxR6 = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    try {
        $regPathR6 = Join-Path $sandboxR6 'registry.json'
        $regDataR6 = Get-Content -LiteralPath $regPathR6 -Raw | ConvertFrom-Json
        $nowR6 = [DateTime]::UtcNow
        $tLegSuccess = $nowR6.AddHours(-8)
        $tLegAttempt = $nowR6.AddHours(-3)
        $tLegLocalStr = $tLegAttempt.ToLocalTime().ToString('g')
        $regMapR6 = [ordered]@{}
        foreach ($p in $regDataR6.PSObject.Properties) { $regMapR6[$p.Name] = $p.Value }
        $regMapR6['SystemSchedule'] = @{ kind = 'String'; value = '1:480' }
        $regMapR6['SystemLastAutomaticCheck'] = @{ kind = 'QWord'; value = $tLegAttempt.ToFileTimeUtc() }
        $regMapR6['SystemLastAttempt'] = @{ kind = 'QWord'; value = $tLegAttempt.ToFileTimeUtc() }
        $regMapR6['SystemLastSuccessfulCheck'] = @{ kind = 'QWord'; value = $tLegSuccess.ToFileTimeUtc() }
        $regMapR6['SystemLastOutcome'] = @{ kind = 'String'; value = 'Failed: legacy transient' }
        [IO.File]::WriteAllText($regPathR6, ($regMapR6 | ConvertTo-Json -Depth 4))

        $startR6 = [Diagnostics.ProcessStartInfo]::new($AppPath)
        $startR6.UseShellExecute = $false
        $startR6.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandboxR6
        $startR6.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandboxR6 'snapshots.db'
        $process = [Diagnostics.Process]::Start($startR6)
        $watchR6 = [Diagnostics.Stopwatch]::StartNew()
        while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watchR6.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
        $winR6 = $A::FromHandle($process.MainWindowHandle)
        $null = Wait-Text (FindId $winR6 'DashboardStatusText') 'Nothing was scanned or cleaned' 30
        Select-Tab $winR6 'DiskJanitor'
        Start-Sleep -Seconds 2
        (FindId $winR6 'CheckMinutes').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('720')
        Start-Sleep -Milliseconds 300
        (FindId $winR6 'SaveSchedule').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 1
        # Close and reopen the app to verify persistence across reload.
        $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() }
        $process = $null

        $process = [Diagnostics.Process]::Start($startR6)
        $watchR6b = [Diagnostics.Stopwatch]::StartNew()
        while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watchR6b.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
        $winR6b = $A::FromHandle($process.MainWindowHandle)
        $null = Wait-Text (FindId $winR6b 'DashboardStatusText') 'Nothing was scanned or cleaned' 30
        Start-Sleep -Milliseconds 500
        $dashR6Text = Texts $winR6b
        Check 'R6 UI: Dashboard preserves legacy attempt timestamp and outcome after save and reopen' (
            $dashR6Text.Contains($tLegLocalStr) -and $dashR6Text -match 'did not complete \(Failed: legacy transient\)' -and $dashR6Text -notmatch 'Retry about'
        ) $dashR6Text

        Select-Tab $winR6b 'DiskJanitor'
        Start-Sleep -Seconds 2
        $nextR6 = FindId $winR6b 'NextRunText'
        Check 'R6 UI: Schedule tab NextRunText preserves legacy attempt timestamp and outcome after save and reopen' (
            $nextR6.Current.Name.Contains($tLegLocalStr) -and $nextR6.Current.Name -match 'did not complete \(Failed: legacy transient\)' -and $nextR6.Current.Name -notmatch 'Retry about'
        ) $nextR6.Current.Name
    } finally {
        if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
        $process = $null
        if ([IO.Directory]::Exists($sandboxR6)) { Remove-Item -LiteralPath $sandboxR6 -Recurse -Force -ErrorAction SilentlyContinue }
    }

    # R8 & R9 UI regressions: ambiguous JSON (duplicate root property / invalid state type) must show Paused
    # without modifying stored bytes, and extreme overflowing timestamps (MaxFileTime) must show Unavailable
    # without crashing on either Dashboard or DiskJanitor NextRunText.
    foreach ($scenario in 'R8/R9', 'R11/R12', 'R14 depth', 'R14 positive', 'R14 negative') {
        $sandboxR89 = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
        try {
            $regPathR89 = Join-Path $sandboxR89 'registry.json'
            $regDataR89 = Get-Content -LiteralPath $regPathR89 -Raw | ConvertFrom-Json
            $maxFt = 2650467743999999999L
            $nowR89 = [DateTime]::UtcNow
            $r8AmbiguousJson = '{"version":2,"drive":"Data","drive":"System","scheduleBound":true,"enabled":true,"minutes":480,"generation":"ui-r8-dup","anchorFileTimeUtc":' + $nowR89.AddMinutes(-10).ToFileTimeUtc() + ',"lastSuccessFileTimeUtc":null,"lastOutcome":"Failed: timeout","lastOutcomeAttemptFileTimeUtc":' + $nowR89.AddMinutes(-20).ToFileTimeUtc() + ',"attempt":{"id":"dddddddddddddddddddddddddddddddd","drive":"System","reason":"Regular","startedFileTimeUtc":' + $nowR89.AddMinutes(-20).ToFileTimeUtc() + ',"completedFileTimeUtc":' + $nowR89.AddMinutes(-20).ToFileTimeUtc() + ',"generation":"ui-r8-dup","sessionFileTimeUtc":' + $nowR89.AddHours(-1).ToFileTimeUtc() + ',"state":"Completed","retryOrdinal":0,"outcome":"Failed","reasonText":"timeout","retryEligible":true},"retry":{"dueFileTimeUtc":' + $nowR89.AddMinutes(-15).ToFileTimeUtc() + ',"ordinal":1,"issuingAttemptId":"dddddddddddddddddddddddddddddddd","generation":"ui-r8-dup","sessionFileTimeUtc":' + $nowR89.AddHours(-1).ToFileTimeUtc() + ',"drive":"System"}}'
            $r9ExtremeJson = '{"version":2,"drive":"Data","scheduleBound":true,"enabled":true,"minutes":480,"generation":"ui-r9-max","anchorFileTimeUtc":' + $nowR89.AddHours(-10).ToFileTimeUtc() + ',"lastSuccessFileTimeUtc":null,"lastOutcome":"Failed: timeout","lastOutcomeAttemptFileTimeUtc":' + $maxFt + ',"attempt":{"id":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","drive":"Data","reason":"Regular","startedFileTimeUtc":' + $maxFt + ',"completedFileTimeUtc":' + $maxFt + ',"generation":"ui-r9-max","sessionFileTimeUtc":' + $nowR89.AddHours(-1).ToFileTimeUtc() + ',"state":"Completed","retryOrdinal":0,"outcome":"Failed","reasonText":"timeout","retryEligible":true},"retry":{"dueFileTimeUtc":' + $maxFt + ',"ordinal":1,"issuingAttemptId":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","generation":"ui-r9-max","sessionFileTimeUtc":' + $nowR89.AddHours(-1).ToFileTimeUtc() + ',"drive":"Data"}}'
            if ($scenario -eq 'R11/R12') {
                # Keep the malformed escape inside the stored JSON string. No duplicate key
                # should cause an earlier rejection and mask the Unicode decoding path.
                $r8AmbiguousJson = $r8AmbiguousJson.Replace('"drive":"Data",','').Replace('timeout','\ud800')
                # Use the same sign-in as the UI so an otherwise valid retry cannot be
                # rejected just because it came from a different session.
                $session = & {
                    . (Join-Path $repo 'scripts\diskjanitor\DiskJanitorSchedule.ps1')
                    Get-DiskJanitorSignIn
                }
                $dataState = $r9ExtremeJson | ConvertFrom-Json
                $startUtc = [DateTime]::UtcNow
                $dataState.anchorFileTimeUtc = $maxFt
                $dataState.lastOutcomeAttemptFileTimeUtc = $startUtc.ToFileTimeUtc()
                $dataState.attempt.startedFileTimeUtc = $startUtc.ToFileTimeUtc()
                $dataState.attempt.completedFileTimeUtc = $startUtc.ToFileTimeUtc()
                $dataState.attempt.sessionFileTimeUtc = $session.ToFileTimeUtc()
                $dataState.retry.sessionFileTimeUtc = $session.ToFileTimeUtc()
                $dataState.retry.dueFileTimeUtc = $startUtc.AddMinutes(5).ToFileTimeUtc()
                $r9ExtremeJson = $dataState | ConvertTo-Json -Compress -Depth 6
            }
            if ($scenario -like 'R14 *') {
                $extraValue = switch ($scenario) {
                    'R14 depth' { ('[' * 32) + (']' * 32) }
                    'R14 positive' { '1e400' }
                    'R14 negative' { '-1e400' }
                }
                # Remove the R8 duplicate key so only the added field can pause System.
                $baseJson = $r8AmbiguousJson.Replace('"drive":"Data",','')
                $r8AmbiguousJson = '{"extra":' + $extraValue + ',' + $baseJson.Substring(1)
            }
            $regMapR89 = [ordered]@{}
            foreach ($p in $regDataR89.PSObject.Properties) { $regMapR89[$p.Name] = $p.Value }
            $regMapR89['SystemSchedule'] = @{ kind = 'String'; value = '1:480' }
            $regMapR89['SystemScheduleState'] = @{ kind = 'String'; value = $r8AmbiguousJson }
            $regMapR89['DataSchedule'] = @{ kind = 'String'; value = '1:480' }
            $regMapR89['DataScheduleState'] = @{ kind = 'String'; value = $r9ExtremeJson }
            [IO.File]::WriteAllText($regPathR89, ($regMapR89 | ConvertTo-Json -Depth 4))

            $startR89 = [Diagnostics.ProcessStartInfo]::new($AppPath)
            $startR89.UseShellExecute = $false
            $startR89.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandboxR89
            $startR89.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandboxR89 'snapshots.db'
            $process = [Diagnostics.Process]::Start($startR89)
            $watchR89 = [Diagnostics.Stopwatch]::StartNew()
            while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watchR89.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 100; $process.Refresh() }
            $winR89 = $A::FromHandle($process.MainWindowHandle)
            $null = Wait-Text (FindId $winR89 'DashboardStatusText') 'Nothing was scanned or cleaned' 30
            Start-Sleep -Milliseconds 500
            $dashR89Text = Texts $winR89
            Check "$scenario UI: Dashboard shows System paused and Data unavailable without advertising a retry" (
                $dashR89Text -match 'Automatic checks are paused' -and
                $dashR89Text -match 'cannot be represented' -and
                $dashR89Text -notmatch 'Overdue:' -and $dashR89Text -notmatch 'Retry about'
            ) $dashR89Text

            Select-Tab $winR89 'DiskJanitor'
            Start-Sleep -Seconds 2
            $nextSysR8 = FindId $winR89 'NextRunText'
            Check "$scenario UI: Schedule tab shows invalid System state as paused" (
                $nextSysR8.Current.Name -match 'Next automatic check: paused'
            ) $nextSysR8.Current.Name

            (FindId $winR89 'DiskJanitorDataTab').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Seconds 2
            $nextDataR9 = FindId $winR89 'NextRunText'
            Check "$scenario UI: Schedule tab shows Data timing unavailable without advertising a retry" (
                $nextDataR9.Current.Name -match 'Next automatic check: unavailable' -and
                $nextDataR9.Current.Name -notmatch 'Retry about'
            ) $nextDataR9.Current.Name

            $afterR89Reg = Get-Content -LiteralPath $regPathR89 -Raw | ConvertFrom-Json
            Check "$scenario UI: read-only inspection leaves stored ScheduleState bytes unchanged" (
                $afterR89Reg.SystemScheduleState.value -ceq $r8AmbiguousJson -and
                $afterR89Reg.DataScheduleState.value -ceq $r9ExtremeJson
            )
        } finally {
            if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
            $process = $null
            if ([IO.Directory]::Exists($sandboxR89)) { Remove-Item -LiteralPath $sandboxR89 -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
} catch {
    $failures++
    Write-Host "FAIL harness :: $($_.Exception.Message)"
} finally {
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}

# T03: a recorded reading appears in the same window. Runs in its own sandboxes with scripted readings,
# and in its own try block so that an earlier harness error can never skip it silently.
try {
    . (Join-Path $PSScriptRoot 'DashboardHistoryCases.ps1')
    Invoke-RecordSameDriveUpdatesHistoryWithoutRestart
    Invoke-RecordFirstReadingOnOneDrive
    # T03 review findings R1-R4. Each case has its own sandbox; a case that throws is reported and the rest still run.
    . (Join-Path $PSScriptRoot 'DashboardHistoryReviewCases.ps1')
    . (Join-Path $PSScriptRoot 'DashboardHistoryDriveCases.ps1')
    foreach ($case in @(
            { Invoke-StaleReadCannotResolvePendingSave 'success' }, { Invoke-StaleReadCannotResolvePendingSave 'error' },
            { Invoke-SelectedDriveShownBeforeSlowDrive }, { Invoke-RetryDisplayKeepsAttemptIdentity },
            { Invoke-UnavailableEnrolledDrivesAreNamed }, { Invoke-StaleSlowAndFailedReloadTogether },
            # T03 review findings R5-R6.
            { Invoke-ReassignedDriveLettersKeepPriority }, { Invoke-DriveSettingsFailuresAreVisible },
            # T03 review finding R8.
            { Invoke-QueuedWritersFollowLatestSelection })) {
        try { & $case }
        catch {
            $failures++
            Write-Host "FAIL T03 review case {$("$case".Trim())} :: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)"
        }
    }
} catch {
    $failures++
    Write-Host "FAIL T03 history harness :: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)"
}
Write-Host "Dashboard UI checks failed: $failures"
exit $failures
