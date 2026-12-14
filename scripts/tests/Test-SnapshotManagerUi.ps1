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
    # Owned dialogs appear under the main window; never enumerate other applications' windows.
    $main = $A::FromHandle($process.MainWindowHandle)
    while ([DateTime]::UtcNow -lt $deadline) {
        $target = FindName $main $Button
        if ($target) { Invoke-Element $target; return }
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
    $managerStatus = Find $window 'ManagerStatusText'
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

    # v0.2.1 task 1: backups are owned only through the catalog, and removal is a separate reviewed action.
    $backups = Join-Path $sandbox 'backups'
    $null = [IO.Directory]::CreateDirectory($backups)
    $manual = Join-Path $backups 'snapshots-backup-20200101-000000-0123456789abcdef0123456789abcdef.db'
    [IO.File]::WriteAllText($manual, 'a manual copy that only looks like a generated backup')
    $manualHash = (Get-FileHash -LiteralPath $manual -Algorithm SHA256).Hash
    $review = Find $window 'ReviewBackupsButton'
    Check 'backup removal is off by default' (-not $review.Current.IsEnabled)
    foreach ($run in 1..2) {
        Invoke-Element (Find $window 'CompactButton')
        Click-Dialog 'Back up and compact'
        Check "compaction $run keeps older backups" (Wait-Text $managerStatus 'No older backup was removed') $managerStatus.Current.Name
        Start-Sleep -Milliseconds 700
    }
    $files = @(Get-ChildItem -LiteralPath $backups -File)
    Check 'compaction deleted no backup' ($files.Count -eq 3) "files=$($files.Count)"
    Check 'manual look-alike unchanged after compaction' ((Get-FileHash -LiteralPath $manual -Algorithm SHA256).Hash -eq $manualHash)

    $keep = Find $window 'BackupKeep'
    $keep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
    Invoke-Element (Find $window 'SaveBackupKeepButton')
    Check 'keep count saved without deleting' (Wait-Text $managerStatus 'Nothing was deleted') $managerStatus.Current.Name
    Start-Sleep -Milliseconds 700
    Check 'saving a keep count deleted nothing' (@(Get-ChildItem -LiteralPath $backups -File).Count -eq 3)
    Invoke-Element (Find $window 'ReviewBackupsButton')
    $main = $A::FromHandle($process.MainWindowHandle)
    $dialog = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (-not $dialog -and [DateTime]::UtcNow -lt $deadline) {
        $dialog = $main.FindFirst($Tree::Children, [Windows.Automation.PropertyCondition]::new($A::NameProperty, 'Delete old backups?'))
        if (-not $dialog) { Start-Sleep -Milliseconds 200 }
    }
    # Activate the dialog (another app may own the foreground); WPF then restores its focused element.
    if ($dialog) { $dialog.SetFocus(); Start-Sleep -Milliseconds 400 }
    $focused = $A::FocusedElement
    Check 'review dialog focuses Cancel' ($focused.Current.Name -eq 'Cancel') $focused.Current.Name
    $dialogMessage = if ($dialog) { $dialog.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::Text)).Current.Name } else { '' }
    Check 'review lists exact files, total and newest recovery point' ($dialogMessage -match 'Delete 1 old backup' -and $dialogMessage -match 'Total:' -and $dialogMessage -match 'newest recovery point' -and $dialogMessage -notmatch [regex]::Escape((Split-Path -Leaf $manual))) $dialogMessage
    Click-Dialog 'Cancel'
    $backupsText = Find $window 'BackupsText'
    Check 'cancel deletes nothing' ((Wait-Text $backupsText 'Cancelled') -and @(Get-ChildItem -LiteralPath $backups -File).Count -eq 3)
    Invoke-Element (Find $window 'ReviewBackupsButton')
    Click-Dialog 'Delete 1 backup(s)'
    Check 'confirmed review deletes exactly one managed backup' (Wait-Text $managerStatus 'Deleted 1 of 1') $managerStatus.Current.Name
    Start-Sleep -Milliseconds 700
    $left = @(Get-ChildItem -LiteralPath $backups -File)
    Check 'newest backup and manual copy remain' ($left.Count -eq 2 -and (Test-Path -LiteralPath $manual)) "files=$($left.Count)"
    Check 'manual copy unchanged after review' ((Get-FileHash -LiteralPath $manual -Algorithm SHA256).Hash -eq $manualHash)

    # v0.2.2 task 1: an incomplete or damaged retention policy displays as paused, does not auto-enable
    # or repair on refresh, keeps manual snapshot actions available, and requires preview + explicit save to enable again.
    $retentionEnabled = Find $window 'RetentionEnabled'
    $retentionDays = Find $window 'RetentionDays'
    $retentionKeep = Find $window 'RetentionKeep'
    $previewRetention = Find $window 'PreviewRetentionButton'
    $saveRetention = Find $window 'SaveRetentionButton'
    $retentionText = Find $window 'RetentionText'
    $toggle = $retentionEnabled.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    $retentionDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('30')
    $retentionKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('10')
    Start-Sleep -Milliseconds 300
    Check 'enabling retention requires preview before save' (-not $saveRetention.Current.IsEnabled)
    Invoke-Element $previewRetention
    Check 'retention preview enables save' (Wait-Text $retentionText 'would remove nothing' 15) $retentionText.Current.Name
    Start-Sleep -Milliseconds 300
    Invoke-Element $saveRetention
    Check 'valid retention policy saved' (Wait-Text $managerStatus 'Automatic retention is on' 15) $managerStatus.Current.Name
    Start-Sleep -Milliseconds 500

    # Corrupt the sandbox database only (never a user database): delete retention.minimumPerRoot.
    $sandboxDb = Join-Path $sandbox 'snapshots.db'
    $pyCmd = Get-Command python -ErrorAction SilentlyContinue
    if ($pyCmd) {
        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2]); c.commit(); c.close()' $sandboxDb "DELETE FROM maintenance_settings WHERE key='retention.minimumPerRoot';"
        if ($LASTEXITCODE -ne 0) { throw 'Failed to mutate sandbox database for paused-retention check.' }
        Invoke-Element (FindName $window 'Refresh')
        Check 'damaged retention policy displays as paused' (Wait-Text $retentionText 'paused' 15) $retentionText.Current.Name
        Start-Sleep -Milliseconds 400
        $pausedState = $retentionEnabled.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
        Check 'paused retention does not check the enabled box' ($pausedState -eq [Windows.Automation.ToggleState]::Off) "state=$pausedState"
        Check 'paused retention preserves valid saved age limit' ($retentionDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq '30')
        $stillMissing = & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); row = c.execute(sys.argv[2]).fetchone(); c.close(); print(row[0] if row else sys.argv[3])' $sandboxDb "SELECT value FROM maintenance_settings WHERE key='retention.minimumPerRoot';" 'MISSING'
        Check 'refresh did not auto-repair damaged retention row' ($stillMissing.Trim() -eq 'MISSING') "row=$stillMissing"

        # Re-enabling requires preview + explicit save.
        $retentionEnabled.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 300
        Check 're-enabling paused retention requires preview before save' (-not $saveRetention.Current.IsEnabled)
        Invoke-Element $previewRetention
        Check 'recovery preview succeeds' (Wait-Text $retentionText 'would remove nothing' 15) $retentionText.Current.Name
        Start-Sleep -Milliseconds 300
        Invoke-Element $saveRetention
        Check 'explicit recovery saves valid policy' (Wait-Text $managerStatus 'Automatic retention is on' 15) $managerStatus.Current.Name
        Start-Sleep -Milliseconds 500
        $repaired = & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); row = c.execute(sys.argv[2]).fetchone(); c.close(); print(row[0] if row else sys.argv[3])' $sandboxDb "SELECT value FROM maintenance_settings WHERE key='retention.minimumPerRoot';" 'MISSING'
        Check 'explicit recovery restored minimumPerRoot in database' ($repaired.Trim() -eq '2') "row=$repaired"
    } else {
        throw 'python is required for the damaged-retention UI check.'
    }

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
