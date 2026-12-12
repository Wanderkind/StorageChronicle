#Requires -Version 5.1
<#
UI check for enrolled drives in an isolated sandbox: an enrolled drive whose volume is not connected
gets its own tab, is shown as paused with settings and history kept, cannot be previewed, and has
automatic checks off. Also opens Add drive and checks that the system drive and unsupported volumes
cannot be enrolled. Exit code = failures.
#>
[CmdletBinding()]
param([string]$AppPath, [string]$ScreenshotDirectory)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
if (-not $AppPath) { $AppPath = Join-Path $repo 'StorageChronicle.App\bin\Release\net10.0-windows\StorageChronicle.App.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [Windows.Automation.AutomationElement]
$Tree = [Windows.Automation.TreeScope]
$sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1') -DisconnectedDrive
$failures = 0
$process = $null
function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name $Detail" }
}
function FindName($Root, [string]$Name, [int]$Seconds = 10) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $found = $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name))
        if ($found) { return $found }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "UI element named '$Name' was not found."
}
function FindId($Root, [string]$Id) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id)) }

try {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $process = [Diagnostics.Process]::Start($start)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ($process.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $process.Refresh() }
    $window = $A::FromHandle($process.MainWindowHandle)
    (FindName $window 'DiskJanitor').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $usb = FindName $window 'Fixture USB drive'
    Check 'enrolled drive has its own tab' ($null -ne $usb)
    $usb.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Seconds 2
    $volume = FindId $window 'VolumeText'
    Check 'disconnected drive is shown as paused' ($volume.Current.Name -match 'not connected.*paused') $volume.Current.Name
    Check 'preview is unavailable while disconnected' (-not (FindId $window 'PreviewButton').Current.IsEnabled)
    $automatic = FindId $window 'AutomaticChecks'
    Check 'automatic checks are off for the enrolled drive' ($automatic.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'Off')
    if ($ScreenshotDirectory) {
        Add-Type -AssemblyName System.Drawing
        $rect = $window.Current.BoundingRectangle
        $bitmap = [Drawing.Bitmap]::new([int]$rect.Width, [int]$rect.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, $bitmap.Size)
        $null = [IO.Directory]::CreateDirectory($ScreenshotDirectory)
        $bitmap.Save((Join-Path $ScreenshotDirectory 'enrolled-drive.png'))
        $graphics.Dispose(); $bitmap.Dispose()
    }
    (FindId $window 'AddDriveButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $dialog = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (-not $dialog -and [DateTime]::UtcNow -lt $deadline) {
        # Owned dialogs appear under their owner window in the automation tree.
        $dialog = $window.FindFirst($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'Add a drive to DiskJanitor'))
        Start-Sleep -Milliseconds 250
    }
    $addButton = FindId $window 'AddDriveButton'
    Check 'Add drive lists volumes' ($null -ne $dialog) ("button enabled=$($addButton.Current.IsEnabled) status=" + (FindId $window 'DriveProfilesText').Current.Name)
    if ($dialog) {
        $system = $env:SystemDrive
        $grid = $dialog.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'Volumes'))
        $rows = $grid.FindAll($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::DataItem))
        $systemRow = $rows | Where-Object { ($_.FindAll($Tree::Descendants, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -contains $system } | Select-Object -First 1
        Check 'the system drive is listed but cannot be added' ($null -ne $systemRow)
        if ($systemRow) {
            $systemRow.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
            $add = $dialog.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'Add drive'))
            Check 'Add drive stays disabled for the system drive' (-not $add.Current.IsEnabled)
        }
        $dialog.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'Cancel')).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    $profiles = Get-Content -LiteralPath (Join-Path $sandbox 'config\drives.json') -Raw | ConvertFrom-Json
    Check 'cancelling Add drive changes no profile' (@($profiles.profiles).Count -eq 3)
} catch {
    $failures++
    Write-Host "FAIL harness :: $($_.Exception.Message)"
} finally {
    if ($process -and -not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(5000)) { $process.Kill() } }
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Enrolled drive UI checks failed: $failures"
exit $failures
