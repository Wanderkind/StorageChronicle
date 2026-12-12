#Requires -Version 5.1
<#
Closing the window during DiskJanitor work, in an isolated sandbox with a slow stub engine that
honors the stop signal. Keep window open must keep the work running; Cancel and close must stop the
engine at its next safe point, wait for its final report and then close. Exit code = failures.
#>
[CmdletBinding()]
param([string]$AppPath)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
if (-not $AppPath) { $AppPath = Join-Path $repo 'StorageChronicle.App\bin\Release\net10.0-windows\StorageChronicle.App.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [Windows.Automation.AutomationElement]
$Tree = [Windows.Automation.TreeScope]
$sandbox = & (Join-Path $PSScriptRoot 'New-JanitorSandbox.ps1') -SlowSeconds 60
$failures = 0
$process = $null
function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name $Detail" }
}
function FindId($Root, [string]$Id) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $Id)) }
function FindName($Root, [string]$Name) { $Root.FindFirst($Tree::Descendants, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name)) }
function Click-DialogButton($Window, [string]$Name) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        $button = FindName $Window $Name
        if ($button) { $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); return $true }
        Start-Sleep -Milliseconds 200
    }
    return $false
}
function Stubs { @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like "*$sandbox*" }) }

try {
    $start = [Diagnostics.ProcessStartInfo]::new($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['STORAGECHRONICLE_JANITOR_SANDBOX'] = $sandbox
    $start.EnvironmentVariables['STORAGECHRONICLE_DB'] = Join-Path $sandbox 'snapshots.db'
    $process = [Diagnostics.Process]::Start($start)
    while ($process.MainWindowHandle -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 100; $process.Refresh() }
    $window = $A::FromHandle($process.MainWindowHandle)
    Start-Sleep -Seconds 2
    (FindName $window 'DiskJanitor').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    do { Start-Sleep -Milliseconds 200; $preview = FindId $window 'PreviewButton' } while (-not $preview -or -not $preview.Current.IsEnabled)
    $preview.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Seconds 2
    Check 'the slow engine is running' (@(Stubs).Count -eq 1)

    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    Check 'closing offers Keep window open' (Click-DialogButton $window 'Keep window open')
    Start-Sleep -Seconds 1
    Check 'keeping the window leaves the app and engine running' (-not $process.HasExited -and @(Stubs).Count -eq 1)

    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    $watch = [Diagnostics.Stopwatch]::StartNew()
    Check 'closing offers Cancel and close' (Click-DialogButton $window 'Cancel and close')
    $exited = $process.WaitForExit(30000)
    Check 'Cancel and close stops the engine and closes the window' $exited ("after {0:N1} s" -f $watch.Elapsed.TotalSeconds)
    Check 'no engine process is left behind' (@(Stubs).Count -eq 0)
    Write-Host ("Closed {0:N1} s after Cancel and close (the stub stops within 0.1 s of the signal)." -f $watch.Elapsed.TotalSeconds)
} catch {
    $failures++
    Write-Host "FAIL harness :: $($_.Exception.Message)"
} finally {
    if ($process -and -not $process.HasExited) { $process.Kill() }
    foreach ($stub in (Stubs)) { Stop-Process -Id $stub.ProcessId -Force -ErrorAction SilentlyContinue } # only this sandbox's stub
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Close-during-run checks failed: $failures"
exit $failures
