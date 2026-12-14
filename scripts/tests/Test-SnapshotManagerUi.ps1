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

        # v0.2.2 T01 follow-up (P1): a 1-character or deleted token on a newly saved modern policy pauses retention in the UI without auto-repair.
        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2]); c.commit(); c.close()' $sandboxDb "UPDATE maintenance_settings SET value='a' WHERE key='retention.token';"
        Invoke-Element (FindName $window 'Refresh')
        Check 'one-char token displays as paused' (Wait-Text $retentionText 'paused.*authorization token is invalid' 15) $retentionText.Current.Name
        Start-Sleep -Milliseconds 300
        Check 'one-char token leaves enabled box unchecked' ($retentionEnabled.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off)
        $badTokenStill = & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); row = c.execute(sys.argv[2]).fetchone(); c.close(); print(row[0] if row else sys.argv[3])' $sandboxDb "SELECT value FROM maintenance_settings WHERE key='retention.token';" 'MISSING'
        Check 'refresh did not auto-repair one-char token' ($badTokenStill.Trim() -eq 'a') "token=$badTokenStill"

        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2]); c.commit(); c.close()' $sandboxDb "DELETE FROM maintenance_settings WHERE key='retention.token';"
        Invoke-Element (FindName $window 'Refresh')
        Check 'deleted token displays as paused' (Wait-Text $retentionText 'paused.*authorization token is missing' 15) $retentionText.Current.Name
        Start-Sleep -Milliseconds 300
        Check 'deleted token leaves enabled box unchecked' ($retentionEnabled.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off)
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

    # Close the first sandbox app cleanly before running the dedicated stale-preview regression on a fresh disposable DB.
    if ($process -and -not $process.HasExited) {
        $process.CloseMainWindow() | Out-Null
        if (-not $process.WaitForExit(5000)) { $process.Kill() }
        $process = $null
    }

    # v0.2.2 T01 follow-up (P0): a stale asynchronous retention preview for 30 days / keep 10 must never
    # enable saving a modified 1 day / keep 1 policy or allow the next scan to delete snapshot #1.
    $staleSandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $staleFixture = Join-Path $staleSandbox 'stale-scan-fixture'
    $staleDb = Join-Path $staleSandbox 'snapshots.db'
    $lockProcess = $null
    $staleProcess = $null
    try {
        $null = [IO.Directory]::CreateDirectory($staleFixture)
        1..3 | ForEach-Object { [IO.File]::WriteAllBytes((Join-Path $staleFixture "stale$_.bin"), [byte[]]::new(1024 * $_)) }
        $pyCmd = Get-Command python -ErrorAction SilentlyContinue
        if (-not $pyCmd) { throw 'python is required for the stale-preview UI regression.' }

        $start2 = [Diagnostics.ProcessStartInfo]::new($AppPath)
        $start2.UseShellExecute = $false
        $start2.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $staleSandbox
        $start2.EnvironmentVariables['STORAGECHRONICLE_DB'] = $staleDb
        $staleProcess = [Diagnostics.Process]::Start($start2)
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ($staleProcess.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $staleProcess.Refresh() }
        $w2 = $A::FromHandle($staleProcess.MainWindowHandle)
        $s2 = Find $w2 'StatusText'
        Check 'stale-preview fixture app opens' (Wait-Text $s2 '^Ready' 30) $s2.Current.Name

        # Create two unprotected snapshots of the same root and a comparison, then backdate snapshot #1 by several years.
        (FindName $w2 'File changes').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 300
        (Find $w2 'RootPathInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($staleFixture)
        Invoke-Element (Find $w2 'ScanButton')
        Check 'stale-preview scan #1 saved' (Wait-Text $s2 'Saved snapshot #1') $s2.Current.Name
        [IO.File]::WriteAllBytes((Join-Path $staleFixture 'stale4.bin'), [byte[]]::new(2048))
        Start-Sleep -Milliseconds 400
        Invoke-Element (Find $w2 'ScanButton')
        Check 'stale-preview scan #2 saved' (Wait-Text $s2 'Saved snapshot #2') $s2.Current.Name
        Start-Sleep -Milliseconds 400
        Invoke-Element (Find $w2 'CompareButton')
        Check 'stale-preview comparison #1 stored' (Wait-Text $s2 'Comparison #1') $s2.Current.Name

        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2], (sys.argv[3], sys.argv[4])); c.commit(); c.close()' $staleDb 'UPDATE snapshots SET started_utc=?, finished_utc=? WHERE id=1' '2020-01-01T00:00:00.0000000+00:00' '2020-01-01T00:01:00.0000000+00:00'
        if ($LASTEXITCODE -ne 0) { throw 'Failed to backdate snapshot #1 in disposable database.' }

        (FindName $w2 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 800
        $rEn = Find $w2 'RetentionEnabled'
        $rDays = Find $w2 'RetentionDays'
        $rKeep = Find $w2 'RetentionKeep'
        $rPrev = Find $w2 'PreviewRetentionButton'
        $rSave = Find $w2 'SaveRetentionButton'
        $rText = Find $w2 'RetentionText'

        # Start with retention off; check Enable and enter 30 days / keep 10.
        $rToggle = $rEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        Check 'stale-preview fixture starts with retention off' ($rToggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::Off)
        $rToggle.Toggle()
        $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('30')
        $rKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('10')
        Start-Sleep -Milliseconds 300
        Check 'save disabled before preview' (-not $rSave.Current.IsEnabled)

        # Hold SQLite with BEGIN EXCLUSIVE (bounded 15s timeout, always released) while starting Preview for 30 / 10.
        $lockScriptFile = Join-Path $staleSandbox 'lock-barrier.py'
        [IO.File]::WriteAllText($lockScriptFile, @"
import os, sqlite3, sys, time
db, ready, rel = sys.argv[1], sys.argv[2], sys.argv[3]
c = sqlite3.connect(db, isolation_level=None, timeout=10)
c.execute("BEGIN EXCLUSIVE")
with open(ready, "w", encoding="utf-8") as f:
    f.write("1")
end = time.time() + 15.0
while not os.path.exists(rel) and time.time() < end:
    time.sleep(0.05)
c.execute("ROLLBACK")
c.close()
"@)
        $readyFile = Join-Path $staleSandbox 'lock-ready.txt'
        $releaseFile = Join-Path $staleSandbox 'lock-release.txt'
        $lpInfo = [Diagnostics.ProcessStartInfo]::new($pyCmd.Source)
        $lpInfo.Arguments = "`"$lockScriptFile`" `"$staleDb`" `"$readyFile`" `"$releaseFile`""
        $lpInfo.UseShellExecute = $false
        $lpInfo.CreateNoWindow = $true
        $lockProcess = [Diagnostics.Process]::Start($lpInfo)
        $lockDeadline = [DateTime]::UtcNow.AddSeconds(10)
        while (-not (Test-Path -LiteralPath $readyFile) -and [DateTime]::UtcNow -lt $lockDeadline) { Start-Sleep -Milliseconds 50 }
        if (-not (Test-Path -LiteralPath $readyFile)) { throw 'SQLite lock barrier did not engage.' }

        try {
            # Kick off async preview for 30 days / keep 10 while blocked on the SQLite lock.
            Invoke-Element $rPrev
            Start-Sleep -Milliseconds 600
            # Change both limits to 1 while the 30 / 10 preview is still pending.
            $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
            $rKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
            Start-Sleep -Milliseconds 300
        } finally {
            [IO.File]::WriteAllText($releaseFile, '1')
            if ($lockProcess -and -not $lockProcess.HasExited) { $null = $lockProcess.WaitForExit(5000) }
        }
        # Allow the released stale 30 / 10 query to complete on the UI thread.
        Start-Sleep -Seconds 2

        Check 'stale preview leaves Save disabled for modified 1/1 draft' (-not $rSave.Current.IsEnabled) "text=$($rText.Current.Name)"
        Check 'stale preview does not overwrite feedback with remove-nothing' ($rText.Current.Name -notmatch 'would remove nothing') "text=$($rText.Current.Name)"
        if ($rSave.Current.IsEnabled) {
            # On vulnerable code, prove the stale preview actually allows saving 1/1 and deleting snapshot #1 on the next scan.
            Invoke-Element $rSave
            Start-Sleep -Seconds 1
        }

        $savedEnabled = & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); row = c.execute(sys.argv[2]).fetchone(); c.close(); print(row[0] if row else sys.argv[3])' $staleDb "SELECT value FROM maintenance_settings WHERE key='retention.enabled';" 'NONE'
        Check 'stale preview did not save retention policy' ($savedEnabled.Trim() -eq 'NONE') "savedEnabled=$savedEnabled"

        # Take a third scan: all 3 snapshots and comparison #1 must survive.
        (FindName $w2 'File changes').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 300
        [IO.File]::WriteAllBytes((Join-Path $staleFixture 'stale5.bin'), [byte[]]::new(3072))
        Invoke-Element (Find $w2 'ScanButton')
        Check 'stale-preview scan #3 saved' (Wait-Text $s2 'Saved snapshot #3') $s2.Current.Name
        Start-Sleep -Milliseconds 600

        $survivingIds = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); rows = [str(r[0]) for r in c.execute(sys.argv[2]).fetchall()]; c.close(); print(sys.argv[3].join(rows))' $staleDb "SELECT id FROM snapshots ORDER BY id;" ',').Trim()
        $survivingReports = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); n = c.execute(sys.argv[2]).fetchone()[0]; c.close(); print(n)' $staleDb "SELECT count(*) FROM comparisons WHERE id=1;").Trim()
        Check 'all three snapshots survived after stale preview and third scan' ($survivingIds -eq '1,2,3') "ids=$survivingIds"
        Check 'original comparison #1 survived after stale preview and third scan' ($survivingReports -eq '1') "comparisons=$survivingReports"

        # Editing back to original 30/10 values while a 30/10 preview is pending must also keep Save disabled.
        (FindName $w2 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 600
        $rToggle = $rEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        if ($rToggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $rToggle.Toggle() }
        $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('30')
        $rKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('10')
        Start-Sleep -Milliseconds 200
        $readyFile2 = Join-Path $staleSandbox 'lock-ready-2.txt'
        $releaseFile2 = Join-Path $staleSandbox 'lock-release-2.txt'
        $lpInfo2 = [Diagnostics.ProcessStartInfo]::new($pyCmd.Source)
        $lpInfo2.Arguments = "`"$lockScriptFile`" `"$staleDb`" `"$readyFile2`" `"$releaseFile2`""
        $lpInfo2.UseShellExecute = $false
        $lpInfo2.CreateNoWindow = $true
        $lockProcess = [Diagnostics.Process]::Start($lpInfo2)
        $lockDeadline = [DateTime]::UtcNow.AddSeconds(10)
        while (-not (Test-Path -LiteralPath $readyFile2) -and [DateTime]::UtcNow -lt $lockDeadline) { Start-Sleep -Milliseconds 50 }
        try {
            Invoke-Element $rPrev
            Start-Sleep -Milliseconds 500
            $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
            Start-Sleep -Milliseconds 150
            $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('30')
            Start-Sleep -Milliseconds 200
        } finally {
            [IO.File]::WriteAllText($releaseFile2, '1')
            if ($lockProcess -and -not $lockProcess.HasExited) { $null = $lockProcess.WaitForExit(5000) }
        }
        Start-Sleep -Seconds 2
        Check 'editing away and back to 30/10 invalidates pending preview' (-not $rSave.Current.IsEnabled) "text=$($rText.Current.Name)"

        # Positive control: a fresh preview of 1 day / keep 1 shows its actual impact (#1) and allows explicit save.
        $rDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
        $rKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
        Start-Sleep -Milliseconds 200
        Invoke-Element $rPrev
        Check 'fresh preview of 1/1 reports removal of snapshot #1' (Wait-Text $rText 'remove 1 snapshot.*#1' 15) $rText.Current.Name
        Start-Sleep -Milliseconds 300
        Check 'fresh matching preview enables Save' $rSave.Current.IsEnabled
        Invoke-Element $rSave
        Check 'explicit save of reviewed 1/1 succeeds' (Wait-Text (Find $w2 'ManagerStatusText') 'Automatic retention is on' 15)

        # Disabling retention works without requiring a preview.
        Start-Sleep -Milliseconds 500
        $rEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 300
        Check 'disabling retention remains available without a preview' $rSave.Current.IsEnabled
        Invoke-Element $rSave
        Check 'explicit disable saves cleanly' (Wait-Text (Find $w2 'ManagerStatusText') 'Automatic retention is off' 15)
    } finally {
        if ($lockProcess -and -not $lockProcess.HasExited) { try { $lockProcess.Kill() } catch { } }
        if ($staleProcess -and -not $staleProcess.HasExited) { $staleProcess.CloseMainWindow() | Out-Null; if (-not $staleProcess.WaitForExit(5000)) { $staleProcess.Kill() } }
        if ([IO.Directory]::Exists($staleSandbox)) { Remove-Item -LiteralPath $staleSandbox -Recurse -Force -ErrorAction SilentlyContinue }
    }

    # v0.2.2 T01 follow-up (P1): removing retention.formatVersion, retention.token and retention.revisionFloor
    # together from a valid modern policy must keep retention paused after reopening the app, perform no automatic
    # repair, preserve snapshots 1, 2 and 3, the original comparison and lastAppliedUtc across a third scan, and
    # allow explicit recovery via fresh preview and save.
    $downgradeSandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1')
    $downgradeFixture = Join-Path $downgradeSandbox 'downgrade-scan-fixture'
    $downgradeDb = Join-Path $downgradeSandbox 'snapshots.db'
    $downgradeProcess = $null
    try {
        $null = [IO.Directory]::CreateDirectory($downgradeFixture)
        1..3 | ForEach-Object { [IO.File]::WriteAllBytes((Join-Path $downgradeFixture "dg$_.bin"), [byte[]]::new(1024 * $_)) }
        $pyCmd = Get-Command python -ErrorAction SilentlyContinue
        if (-not $pyCmd) { throw 'python is required for the legacy-downgrade UI regression.' }

        $start3 = [Diagnostics.ProcessStartInfo]::new($AppPath)
        $start3.UseShellExecute = $false
        $start3.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $downgradeSandbox
        $start3.EnvironmentVariables['STORAGECHRONICLE_DB'] = $downgradeDb
        $downgradeProcess = [Diagnostics.Process]::Start($start3)
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ($downgradeProcess.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $downgradeProcess.Refresh() }
        $w3 = $A::FromHandle($downgradeProcess.MainWindowHandle)
        $s3 = Find $w3 'StatusText'
        Check 'downgrade-guard fixture app opens' (Wait-Text $s3 '^Ready' 30) $s3.Current.Name

        (FindName $w3 'File changes').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 300
        (Find $w3 'RootPathInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($downgradeFixture)
        Invoke-Element (Find $w3 'ScanButton')
        Check 'downgrade-guard scan #1 saved' (Wait-Text $s3 'Saved snapshot #1') $s3.Current.Name
        [IO.File]::WriteAllBytes((Join-Path $downgradeFixture 'dg4.bin'), [byte[]]::new(2048))
        Start-Sleep -Milliseconds 400
        Invoke-Element (Find $w3 'ScanButton')
        Check 'downgrade-guard scan #2 saved' (Wait-Text $s3 'Saved snapshot #2') $s3.Current.Name
        Start-Sleep -Milliseconds 400
        Invoke-Element (Find $w3 'CompareButton')
        Check 'downgrade-guard comparison #1 stored' (Wait-Text $s3 'Comparison #1') $s3.Current.Name

        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2], (sys.argv[3], sys.argv[4])); c.commit(); c.close()' $downgradeDb 'UPDATE snapshots SET started_utc=?, finished_utc=? WHERE id=1' '2020-01-01T00:00:00.0000000+00:00' '2020-01-01T00:01:00.0000000+00:00'
        if ($LASTEXITCODE -ne 0) { throw 'Failed to backdate snapshot #1 in downgrade-guard database.' }

        # Save an enabled modern policy (1 day / keep 1) through Preview + Save.
        (FindName $w3 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 800
        $dEn = Find $w3 'RetentionEnabled'
        $dDays = Find $w3 'RetentionDays'
        $dKeep = Find $w3 'RetentionKeep'
        $dPrev = Find $w3 'PreviewRetentionButton'
        $dSave = Find $w3 'SaveRetentionButton'
        $dText = Find $w3 'RetentionText'
        $dEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        $dDays.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
        $dKeep.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('1')
        Start-Sleep -Milliseconds 200
        Invoke-Element $dPrev
        Check 'downgrade-guard initial preview sees snapshot #1' (Wait-Text $dText 'remove 1 snapshot.*#1' 15) $dText.Current.Name
        Start-Sleep -Milliseconds 300
        Invoke-Element $dSave
        Check 'downgrade-guard modern policy saved' (Wait-Text (Find $w3 'ManagerStatusText') 'Automatic retention is on' 15)
        Start-Sleep -Milliseconds 500

        # Close the app, remove all three modern metadata fields together, and reopen the app.
        $downgradeProcess.CloseMainWindow() | Out-Null
        if (-not $downgradeProcess.WaitForExit(5000)) { $downgradeProcess.Kill() }
        $downgradeProcess = $null

        & $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); c.execute(sys.argv[2]); c.commit(); c.close()' $downgradeDb "DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor');"
        if ($LASTEXITCODE -ne 0) { throw 'Failed to remove modern retention metadata fields.' }

        $downgradeProcess = [Diagnostics.Process]::Start($start3)
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ($downgradeProcess.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250; $downgradeProcess.Refresh() }
        $w3 = $A::FromHandle($downgradeProcess.MainWindowHandle)
        $s3 = Find $w3 'StatusText'
        Check 'downgrade-guard app reopens' (Wait-Text $s3 '^Ready' 30) $s3.Current.Name

        (FindName $w3 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 800
        $dEn = Find $w3 'RetentionEnabled'
        $dPrev = Find $w3 'PreviewRetentionButton'
        $dSave = Find $w3 'SaveRetentionButton'
        $dText = Find $w3 'RetentionText'
        Check 'all-three-markers-deleted policy displays as paused after reopen' (Wait-Text $dText 'paused' 15) $dText.Current.Name
        $dState = $dEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
        Check 'all-three-markers-deleted policy leaves enabled box unchecked' ($dState -eq [Windows.Automation.ToggleState]::Off) "state=$dState"
        $missingCount = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); n = c.execute(sys.argv[2]).fetchone()[0]; c.close(); print(n)' $downgradeDb "SELECT count(*) FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor');").Trim()
        Check 'reopen did not auto-repair deleted modern retention markers' ($missingCount -eq '0') "present=$missingCount"

        # Take a third scan: all 3 snapshots, comparison #1, and absent lastAppliedUtc must remain intact.
        (FindName $w3 'File changes').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 300
        (Find $w3 'RootPathInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($downgradeFixture)
        [IO.File]::WriteAllBytes((Join-Path $downgradeFixture 'dg5.bin'), [byte[]]::new(3072))
        Invoke-Element (Find $w3 'ScanButton')
        Check 'downgrade-guard scan #3 saved' (Wait-Text $s3 'Saved snapshot #3') $s3.Current.Name
        Start-Sleep -Milliseconds 600

        $dgIds = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); rows = [str(r[0]) for r in c.execute(sys.argv[2]).fetchall()]; c.close(); print(sys.argv[3].join(rows))' $downgradeDb "SELECT id FROM snapshots ORDER BY id;" ',').Trim()
        $dgReports = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); n = c.execute(sys.argv[2]).fetchone()[0]; c.close(); print(n)' $downgradeDb "SELECT count(*) FROM comparisons WHERE id=1;").Trim()
        $dgApplied = (& $pyCmd.Source -c 'import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); row = c.execute(sys.argv[2]).fetchone(); c.close(); print(row[0] if row else sys.argv[3])' $downgradeDb "SELECT value FROM maintenance_settings WHERE key='retention.lastAppliedUtc';" 'NONE').Trim()
        Check 'all three snapshots survived after 3-marker deletion and third scan' ($dgIds -eq '1,2,3') "ids=$dgIds"
        Check 'original comparison #1 survived after 3-marker deletion and third scan' ($dgReports -eq '1') "comparisons=$dgReports"
        Check 'lastAppliedUtc remained unchanged after paused third scan' ($dgApplied -eq 'NONE') "applied=$dgApplied"

        # Explicit recovery via fresh preview and save restores valid modern retention.
        (FindName $w3 'Snapshot manager').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 600
        $dEn = Find $w3 'RetentionEnabled'
        $dPrev = Find $w3 'PreviewRetentionButton'
        $dSave = Find $w3 'SaveRetentionButton'
        $dText = Find $w3 'RetentionText'
        $dEn.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 200
        Check 'recovery after 3-marker deletion requires preview before save' (-not $dSave.Current.IsEnabled)
        Invoke-Element $dPrev
        Check 'recovery preview after 3-marker deletion sees snapshot #1' (Wait-Text $dText 'remove 1 snapshot.*#1' 15) $dText.Current.Name
        Start-Sleep -Milliseconds 300
        Invoke-Element $dSave
        Check 'explicit recovery after 3-marker deletion saves valid policy' (Wait-Text (Find $w3 'ManagerStatusText') 'Automatic retention is on' 15)
    } finally {
        if ($downgradeProcess -and -not $downgradeProcess.HasExited) { $downgradeProcess.CloseMainWindow() | Out-Null; if (-not $downgradeProcess.WaitForExit(5000)) { $downgradeProcess.Kill() } }
        if ([IO.Directory]::Exists($downgradeSandbox)) { Remove-Item -LiteralPath $downgradeSandbox -Recurse -Force -ErrorAction SilentlyContinue }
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
