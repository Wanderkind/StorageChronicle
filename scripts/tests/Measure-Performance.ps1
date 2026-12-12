#Requires -Version 5.1
<#
Measures startup and responsiveness with small and large synthetic databases. For each app build
it records the time until the window reports "Ready.", the time until the dashboard has loaded
(when the build has one) and the working set at that point. It also times a 20,000-file cleanup
review in the sandbox (display and scrolling to the end). Uses isolated sandboxes and invented
data; prints a table and optionally writes JSON. Run on an otherwise idle machine.
#>
[CmdletBinding()]
param(
    [string]$AppPath,
    [string]$BaselineAppPath,
    [string]$WorkDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('sc-perf-' + [guid]::NewGuid().ToString('N'))),
    [int]$LargeSnapshots = 12,
    [int]$LargeFiles = 150000,
    [string]$Report
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
if (-not $AppPath) { $AppPath = Join-Path $repo 'StorageChronicle.App\bin\Release\net10.0-windows\StorageChronicle.App.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [Windows.Automation.AutomationElement]
$Tree = [Windows.Automation.TreeScope]
$null = [IO.Directory]::CreateDirectory($WorkDirectory)
$results = [Collections.Generic.List[object]]::new()

function FindId($Root, [string]$Id) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id)) }
function New-Database([string]$Name, [int]$Snapshots, [int]$Files) {
    $path = Join-Path $WorkDirectory "$Name.db"
    & python -I (Join-Path $PSScriptRoot 'New-SyntheticDatabase.py') $path $Snapshots $Files
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the synthetic database.' }
    return $path
}

function Measure-Launch([string]$Build, [string]$Exe, [string]$Database, [string]$Label) {
    $copy = Join-Path $WorkDirectory "$Label-$Build.db"
    Copy-Item -LiteralPath $Database -Destination $copy -Force
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = $copy
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        while ($process.MainWindowHandle -eq [IntPtr]::Zero -and $watch.Elapsed.TotalSeconds -lt 60) { Start-Sleep -Milliseconds 50; $process.Refresh() }
        $window = $A::FromHandle($process.MainWindowHandle)
        $shown = $watch.Elapsed.TotalSeconds
        $ready = $null
        $dashboard = $null
        while ($watch.Elapsed.TotalSeconds -lt 300 -and (-not $ready -or ($dashboard -eq $null -and $Build -ne 'baseline'))) {
            $status = $window.FindFirst($Tree::Descendants, [Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, 'StatusText'),
                [Windows.Automation.PropertyCondition]::new($A::ClassNameProperty, 'TextBlock')))
            $all = @($window.FindAll($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, 'StatusText'))) +
                @($window.FindAll($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, 'DashboardStatusText')))
            foreach ($item in $all) {
                if (-not $ready -and $item.Current.Name -eq 'Ready.') { $ready = $watch.Elapsed.TotalSeconds }
                if ($dashboard -eq $null -and $item.Current.Name -match 'Nothing was scanned or cleaned') { $dashboard = $watch.Elapsed.TotalSeconds }
            }
            Start-Sleep -Milliseconds 100
        }
        $process.Refresh()
        $results.Add([pscustomobject]@{ Build = $Build; Database = $Label; WindowShownSeconds = [math]::Round($shown, 2)
            ReadySeconds = if ($ready) { [math]::Round($ready, 2) } else { $null }
            DashboardSeconds = if ($dashboard) { [math]::Round($dashboard, 2) } else { $null }
            WorkingSetMiB = [math]::Round($process.WorkingSet64 / 1MB, 1) })
    } finally {
        if (-not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $copy -Force -ErrorAction SilentlyContinue
    }
}

function Measure-Review([string]$Exe, [int]$Entries) {
    $sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1') -Entries $Entries
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $process = [Diagnostics.Process]::Start($start)
    try {
        while ($process.MainWindowHandle -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 100; $process.Refresh() }
        $window = $A::FromHandle($process.MainWindowHandle)
        Start-Sleep -Seconds 2
        $window.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'DiskJanitor')).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $preview = $null
        while (-not $preview -or -not $preview.Current.IsEnabled) { Start-Sleep -Milliseconds 200; $preview = FindId $window 'PreviewButton' }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $preview.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $run = FindId $window 'RunButton'
        while (-not $run.Current.IsEnabled -and $watch.Elapsed.TotalSeconds -lt 180) { Start-Sleep -Milliseconds 100 }
        $displayed = $watch.Elapsed.TotalSeconds
        $grid = FindId $window 'EntriesGrid'
        $scroll = $grid.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        $watch.Restart()
        $scroll.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, 100)
        $null = (FindId $window 'EntriesGrid').Current.BoundingRectangle # waits for the UI thread
        $scrolled = $watch.Elapsed.TotalMilliseconds
        $process.Refresh()
        $results.Add([pscustomobject]@{ Build = 'current'; Database = "review of $Entries files"; WindowShownSeconds = $null
            ReadySeconds = [math]::Round($displayed, 2); DashboardSeconds = $null; WorkingSetMiB = [math]::Round($process.WorkingSet64 / 1MB, 1)
            ScrollToEndMilliseconds = [math]::Round($scrolled) })
    } finally {
        if (-not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }
}

try {
    $small = New-Database 'small' 3 2000
    $large = New-Database 'large' $LargeSnapshots $LargeFiles
    foreach ($label in 'small', 'large') {
        $database = if ($label -eq 'small') { $small } else { $large }
        Measure-Launch 'current' $AppPath $database $label
        if ($BaselineAppPath) { Measure-Launch 'baseline' $BaselineAppPath $database $label }
    }
    Measure-Review $AppPath 20000
} finally {
    Remove-Item -LiteralPath $WorkDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
$results | Select-Object Build, Database, WindowShownSeconds, ReadySeconds, DashboardSeconds, WorkingSetMiB, ScrollToEndMilliseconds |
    Format-Table -AutoSize | Out-String -Width 220 | Write-Host
if ($Report) { $results | ConvertTo-Json | Set-Content -LiteralPath $Report -Encoding UTF8 }
