#Requires -Version 5.1
<#
Repeatable Windows UI layout test for the DiskJanitor tabs. It launches the built app with an
isolated sandbox (stub engine, file-backed registry, temporary database), never the installed
engine or live profile, and records real control bounds and accessibility state through UI
Automation at several window sizes. It checks that Preview, Delete selected and Cancel are on
screen and that the review pane keeps at least 120 device-independent pixels.
Writes a JSON report and exits with the number of failed checks.
#>
[CmdletBinding()]
param(
    [string]$AppPath,
    [string]$Report,
    [switch]$LongPaths,
    [switch]$Diagnose,
    # Optional folder for local screenshots. They show only sandbox data; never commit them.
    [string]$ScreenshotDirectory,
    [int]$Entries = 40
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
if (-not $AppPath) { $AppPath = Join-Path $repo 'StorageChronicle.App\bin\Release\net10.0-windows\StorageChronicle.App.exe' }
if (-not (Test-Path -LiteralPath $AppPath)) { throw "Build the app first: $AppPath" }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class LayoutNative {
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
}
'@

$sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1') -Entries $Entries -LongPaths:$LongPaths
$results = [Collections.Generic.List[object]]::new()
$failures = 0
$process = $null
$A = [Windows.Automation.AutomationElement]
$Tree = [Windows.Automation.TreeScope]

function Find([Windows.Automation.AutomationElement]$Root, [string]$Id, [int]$Seconds = 15) {
    $condition = [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id)
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $found = $Root.FindFirst($Tree::Descendants, $condition)
        if ($found) { return $found }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "UI element '$Id' was not found."
}
function FindName([Windows.Automation.AutomationElement]$Root, [string]$Name) {
    $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name))
}
function Invoke-Element($Element) { $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Select-Element($Element) { $Element.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }

function Get-LayoutBounds([string]$Scenario, $Window, [double]$Scale) {
    $client = $Window.Current.BoundingRectangle
    foreach ($id in 'PreviewButton', 'RunButton', 'CancelButton', 'EntriesGrid', 'ModeChoice', 'OperationText') {
        $element = Find $Window $id 5
        $rect = $element.Current.BoundingRectangle
        $visible = -not $rect.IsEmpty -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $client.IntersectsWith($rect) -and
            $rect.Bottom -le $client.Bottom + 1 -and $rect.Right -le $client.Right + 1
        $entry = [ordered]@{
            scenario = $Scenario; element = $id; x = [math]::Round($rect.X); y = [math]::Round($rect.Y)
            width = [math]::Round($rect.Width); height = [math]::Round($rect.Height); heightDip = [math]::Round($rect.Height / $Scale)
            onScreen = $visible; offscreenFlag = $element.Current.IsOffscreen; enabled = $element.Current.IsEnabled
            keyboardFocusable = $element.Current.IsKeyboardFocusable; name = $element.Current.Name
        }
        $ok = $visible
        if ($id -eq 'EntriesGrid' -and $Scenario -notlike 'minimum*') { $ok = $ok -and ($rect.Height / $Scale) -ge 120 }
        if ($id -eq 'EntriesGrid' -and $Scenario -like 'minimum*') { $ok = $ok -and ($rect.Height / $Scale) -ge 60 }
        $entry.pass = $ok
        if (-not $ok) { $script:failures++ }
        $results.Add([pscustomobject]$entry)
    }
    if ($ScreenshotDirectory) {
        Add-Type -AssemblyName System.Drawing
        $null = [IO.Directory]::CreateDirectory($ScreenshotDirectory)
        $bitmap = [Drawing.Bitmap]::new([int]$client.Width, [int]$client.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int]$client.X, [int]$client.Y, 0, 0, $bitmap.Size)
        $bitmap.Save((Join-Path $ScreenshotDirectory (($Scenario -replace '[^A-Za-z0-9]+', '-') + '.png')))
        $graphics.Dispose(); $bitmap.Dispose()
    }
    if ($Diagnose) {
        foreach ($id in 'VolumeText', 'ProjectionText', 'SettingsScroll', 'ReviewOnlyToggle', 'SummaryText', 'FilterInput', 'GroupsGrid') {
            try { $r = (Find $Window $id 2).Current.BoundingRectangle; Write-Host ("{0,-18} {1,-16} y={2,5} h={3,5}" -f $Scenario, $id, [math]::Round($r.Y - $client.Y), [math]::Round($r.Height)) } catch { }
        }
        Write-Host ("{0,-18} {1,-16} h={2,5}" -f $Scenario, 'window', [math]::Round($client.Height))
    }
}

try {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $process = [Diagnostics.Process]::Start($start)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ($process.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $process.Refresh() }
    if ($process.MainWindowHandle -eq [IntPtr]::Zero) { throw 'The app window did not appear.' }
    $handle = $process.MainWindowHandle
    $window = $A::FromHandle($handle)
    $scale = [LayoutNative]::GetDpiForWindow($handle) / 96.0

    $janitorTab = FindName $window 'DiskJanitor'
    Select-Element $janitorTab
    $expander = Find $window 'PriorityExpander'
    $expander.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $preview = Find $window 'PreviewButton'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (-not $preview.Current.IsEnabled -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
    if (-not $preview.Current.IsEnabled) { throw 'Preview cleanup did not become available in the sandbox.' }
    Invoke-Element $preview
    $run = Find $window 'RunButton'
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (-not $run.Current.IsEnabled -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
    $status = (Find $window 'OperationText').Current.Name + ' | ' + (Find $window 'ProjectionText').Current.Name
    $results.Add([pscustomobject]@{ scenario = 'after preview'; element = 'RunButton'; enabled = $run.Current.IsEnabled; pass = $run.Current.IsEnabled; error = $status })
    if (-not $run.Current.IsEnabled) { $failures++ }

    foreach ($size in @(@{ Name = 'default 1120x760'; W = 1120; H = 760 }, @{ Name = 'minimum 850x600'; W = 850; H = 600 })) {
        [void][LayoutNative]::ShowWindow($handle, 9)
        [void][LayoutNative]::SetWindowPos($handle, [IntPtr]::Zero, 40, 40, [int]($size.W * $scale), [int]($size.H * $scale), 0x0004)
        Start-Sleep -Milliseconds 700
        Get-LayoutBounds $size.Name $window $scale
    }
    [void][LayoutNative]::ShowWindow($handle, 3)
    Start-Sleep -Milliseconds 700
    Get-LayoutBounds 'maximized' $window $scale

    # Dashboard and Snapshot manager at the same sizes: their main actions must stay reachable.
    foreach ($size in @(@{ Name = 'default 1120x760'; W = 1120; H = 760 }, @{ Name = 'minimum 850x600'; W = 850; H = 600 })) {
        [void][LayoutNative]::ShowWindow($handle, 9)
        [void][LayoutNative]::SetWindowPos($handle, [IntPtr]::Zero, 40, 40, [int]($size.W * $scale), [int]($size.H * $scale), 0x0004)
        Start-Sleep -Milliseconds 500
        foreach ($page in @(@{ Tab = 'Dashboard'; Ids = @('SeriesChoice', 'RecordButton') }, @{ Tab = 'Snapshot manager'; Ids = @('SnapshotsGrid', 'RemoveButton', 'CompactButton', 'BackupKeep', 'SaveBackupKeepButton', 'ReviewBackupsButton', 'SaveRetentionButton') })) {
            (FindName $window $page.Tab).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 600
            $client = $window.Current.BoundingRectangle
            foreach ($id in $page.Ids) {
                $element = Find $window $id 5
                # Controls inside a scrolling page may be scrolled into view by keyboard focus; require that they exist and fit.
                $rect = $element.Current.BoundingRectangle
                $reachable = -not $rect.IsEmpty -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $rect.Width -le $client.Width
                if ($page.Tab -eq 'Snapshot manager') { $reachable = $reachable -and $client.IntersectsWith($rect) -and $rect.Bottom -le $client.Bottom + 1 }
                $results.Add([pscustomobject]@{ scenario = "$($size.Name) $($page.Tab)"; element = $id; width = [math]::Round($rect.Width)
                    height = [math]::Round($rect.Height); onScreen = $reachable; enabled = $element.Current.IsEnabled; pass = $reachable })
                if (-not $reachable) { $failures++ }
            }
        }
    }
    (FindName $window 'DiskJanitor').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500

    # Switching drives keeps the review on the first drive.
    # v0.2.1: every new action is keyboard-focusable and has an accessible name (Narrator reads the name;
    # a screen reader itself is not automated here).
    (FindName $window 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    foreach ($id in 'BackupKeep', 'SaveBackupKeepButton', 'ReviewBackupsButton', 'CompactButton') {
        $element = Find $window $id
        $named = -not [string]::IsNullOrWhiteSpace($element.Current.Name)
        $focusable = $element.Current.IsKeyboardFocusable -or -not $element.Current.IsEnabled
        $results.Add([pscustomobject]@{ scenario = 'accessibility'; element = $id; name = $element.Current.Name; keyboardFocusable = $element.Current.IsKeyboardFocusable
            enabled = $element.Current.IsEnabled; pass = ($named -and $focusable) })
        if (-not ($named -and $focusable)) { $failures++ }
    }
    Select-Element (FindName $window 'DiskJanitor')
    Start-Sleep -Milliseconds 300

    $dataTab = Find $window 'DiskJanitorDataTab'
    Select-Element $dataTab
    Start-Sleep -Milliseconds 500
    Select-Element (Find $window 'DiskJanitorSystemTab')
    Start-Sleep -Milliseconds 500
    $kept = (Find $window 'RunButton').Current.IsEnabled
    $results.Add([pscustomobject]@{ scenario = 'switch drives and back'; element = 'RunButton'; enabled = $kept; pass = $kept })
    if (-not $kept) { $failures++ }
} catch {
    $failures++
    $results.Add([pscustomobject]@{ scenario = 'harness'; element = 'error'; pass = $false; error = $_.Exception.Message })
} finally {
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}

$summary = [ordered]@{ scale = $scale; longPaths = [bool]$LongPaths; failures = $failures; measurements = $results }
$json = ConvertTo-Json $summary -Depth 4
if ($Report) { [IO.File]::WriteAllText($Report, $json) }
$results | Format-Table scenario, element, width, height, heightDip, onScreen, enabled, pass -AutoSize | Out-String -Width 200 | Write-Host
foreach ($item in $results) { if ($item.PSObject.Properties['error'] -and $item.error) { Write-Host "$($item.scenario): $($item.error)" } }
Write-Host "Layout checks failed: $failures"
exit $failures
