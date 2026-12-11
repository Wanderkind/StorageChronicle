#Requires -Version 5.1
<#
UI smoke test for snapshot history maintenance. Launches the built app with an isolated sandbox
and a temporary database, scans a disposable fixture folder twice, compares the snapshots, then
protects one snapshot and removes the other from history through the Snapshot manager. Verifies
that selectors refresh and that the scanned fixture files are untouched. Exit code = failures.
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
1..5 | ForEach-Object { [IO.File]::WriteAllBytes((Join-Path $fixture "file$_.bin"), [byte[]]::new(1024 * $_)) }
$failures = 0
$process = $null

function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name $Detail" }
}
function Find($Root, [string]$Id, [int]$Seconds = 15) {
    $condition = [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id)
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do { $found = $Root.FindFirst($Tree::Descendants, $condition); if ($found) { return $found }; Start-Sleep -Milliseconds 200 }
    while ([DateTime]::UtcNow -lt $deadline)
    throw "UI element '$Id' was not found."
}
function FindName($Root, [string]$Name) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name)) }
function Invoke-Element($Element) { $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Wait-Text($Element, [string]$Pattern, [int]$Seconds = 60) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $deadline) { if ($Element.Current.Name -match $Pattern) { return $true }; Start-Sleep -Milliseconds 300 }
    return $false
}
function Rows($Grid) {
    $Grid.FindAll($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::DataItem))
}
function Select-Row($Row) { $Row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Click-Dialog([string]$Button) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($window in $A::RootElement.FindAll($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::ProcessIdProperty, $process.Id))) {
            $target = FindName $window $Button
            if ($target) { Invoke-Element $target; return }
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Dialog button '$Button' did not appear."
}

try {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $process = [Diagnostics.Process]::Start($start)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ($process.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $process.Refresh() }
    $window = $A::FromHandle($process.MainWindowHandle)
    $status = Find $window 'StatusText'
    Check 'app opens the sandbox database' (Wait-Text $status '^Ready' 30) $status.Current.Name

    $input = Find $window 'RootPathInput'
    $input.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($fixture)
    Invoke-Element (Find $window 'ScanButton')
    Check 'first scan saved' (Wait-Text $status 'Saved snapshot #1') $status.Current.Name
    [IO.File]::WriteAllBytes((Join-Path $fixture 'file6.bin'), [byte[]]::new(4096))
    Start-Sleep -Milliseconds 500
    Invoke-Element (Find $window 'ScanButton')
    Check 'second scan saved' (Wait-Text $status 'Saved snapshot #2') $status.Current.Name
    Start-Sleep -Milliseconds 500
    Invoke-Element (Find $window 'CompareButton')
    Check 'comparison stored' (Wait-Text $status 'Comparison #1') $status.Current.Name

    $managerTab = FindName $window 'Snapshot manager'
    $managerTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $grid = Find $window 'SnapshotsGrid'
    Start-Sleep -Seconds 1
    $rows = Rows $grid
    Check 'manager lists both snapshots' ($rows.Count -eq 2) "rows=$($rows.Count)"
    Select-Row $rows[1] # snapshot #1 (newest first)
    Invoke-Element (Find $window 'ProtectButton')
    $managerStatus = Find $window 'StatusText'
    Start-Sleep -Seconds 1
    $text = (Rows $grid)[1].Current.Name
    $protected = $false
    foreach ($cell in (Rows $grid)[1].FindAll($Tree::Descendants, [Windows.Automation.Condition]::TrueCondition)) { if ($cell.Current.Name -eq 'Protected') { $protected = $true } }
    Check 'snapshot #1 is protected' $protected

    Select-Row (Rows $grid)[0] # snapshot #2
    Invoke-Element (Find $window 'RemoveButton')
    if ($ScreenshotDirectory) { Start-Sleep -Milliseconds 500 }
    Click-Dialog 'Remove from history'
    Start-Sleep -Seconds 2
    $remaining = Rows (Find $window 'SnapshotsGrid')
    Check 'only the removed snapshot left history' ($remaining.Count -eq 1) "rows=$($remaining.Count)"
    $reports = Rows (Find $window 'ReportsGrid')
    Check 'dependent report was removed' ($reports.Count -eq 0) "reports=$($reports.Count)"
    Check 'scanned files were not touched' (@(Get-ChildItem -LiteralPath $fixture).Count -eq 6)

    $fileTab = FindName $window 'File changes'
    $fileTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    $current = Find $window 'CurrentChoice'
    $hint = Find $window 'ComparisonHintText'
    Check 'selectors refreshed without the removed snapshot' ($hint.Current.Name -match 'No earlier snapshot') $hint.Current.Name
    if ($ScreenshotDirectory) {
        $managerTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 700
        Add-Type -AssemblyName System.Drawing
        $rect = $window.Current.BoundingRectangle
        $bitmap = [Drawing.Bitmap]::new([int]$rect.Width, [int]$rect.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, $bitmap.Size)
        $null = [IO.Directory]::CreateDirectory($ScreenshotDirectory)
        $bitmap.Save((Join-Path $ScreenshotDirectory 'snapshot-manager.png'))
        $graphics.Dispose(); $bitmap.Dispose()
    }
} catch {
    $failures++
    Write-Host "FAIL harness :: $($_.Exception.Message)"
} finally {
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Snapshot manager UI checks failed: $failures"
exit $failures
