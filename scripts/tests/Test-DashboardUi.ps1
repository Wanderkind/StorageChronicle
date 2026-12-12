#Requires -Version 5.1
<#
Dashboard UI test in an isolated sandbox with a temporary database. Checks that the app opens on
the dashboard without scanning, previewing or cleaning, that panels describe missing evidence,
that two scans fill the free-space readings table, and that the Compare link selects the right
snapshot pair without running the comparison. Exit code = failures.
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
} catch {
    $failures++
    Write-Host "FAIL harness :: $($_.Exception.Message)"
} finally {
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Dashboard UI checks failed: $failures"
exit $failures
