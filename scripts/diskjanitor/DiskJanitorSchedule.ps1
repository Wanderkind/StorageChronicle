#Requires -Version 5.1
param([switch]$Dispatch, [switch]$Status)

function ConvertFrom-DiskJanitorSchedule([string]$Value) {
    if ($Value -cnotmatch '\A([01]):([1-9][0-9]{0,3})\z' -or [int]$Matches[2] -gt 1440) {
        throw 'DiskJanitor check interval must be between 1 and 1,440 minutes.'
    }
    @{ Enabled = $Matches[1] -eq '1'; Minutes = [int]$Matches[2] }
}

function Test-DiskJanitorInterval([datetime]$Now, $Schedule, $Last) {
    $Schedule.Enabled -and ($null -eq $Last -or ($Now - $Last).TotalSeconds -ge ($Schedule.Minutes * 60 - 5))
}

function Test-DiskJanitorDue([datetime]$SignIn, [datetime]$Now, $Schedule, $Last) {
    # A delayed check must not cause another run moments later at the next sign-in slot.
    if (-not (Test-DiskJanitorInterval $Now $Schedule $Last)) { return $false }
    $slot = [Math]::Floor(($Now - $SignIn).TotalMinutes / $Schedule.Minutes)
    if ($slot -lt 1) { return $false }
    if ($null -eq $Last -or $Last -lt $SignIn) { return $true }
    $Last -lt $SignIn.AddMinutes($slot * $Schedule.Minutes)
}

# System and Data, then every enrolled drive with a schedule value, in a stable order.
function Get-DiskJanitorDriveKeys($Key) {
    $keys = [Collections.Generic.List[string]]::new()
    $keys.Add('System')
    $keys.Add('Data')
    foreach ($name in @($Key.GetValueNames() | Sort-Object)) {
        if ($name -cmatch '\A(Volume[0-9a-f]{16})Schedule\z') { $keys.Add($Matches[1]) }
    }
    return ,$keys
}

<#
One poll of the scheduled task. Each due drive gets its checkpoint before its check runs, so a slow
or failing check never repeats in the same poll, and drives never write each other's values.
$Registry needs GetValue(name, default), SetValue(name, value, kind) and GetValueNames().
#>
# Parameter names are deliberately unusual: PowerShell names are case-insensitive, and a caller's
# script block such as { $signIn } must still find the caller's variable, not a parameter here.
function Invoke-DiskJanitorDispatch($Registry, [scriptblock]$UtcClock, [scriptblock]$SignInSource, [scriptblock]$RunDrive, [switch]$Quick) {
    $drives = Get-DiskJanitorDriveKeys $Registry
    $schedules = @{}
    foreach ($drive in $drives) { $schedules[$drive] = Read-DiskJanitorSchedule $Registry $drive }
    if ($Quick) {
        $pollTime = & $UtcClock
        $any = $false
        foreach ($drive in $drives) {
            if (Test-DiskJanitorInterval $pollTime $schedules[$drive] (Read-DiskJanitorScheduleLast $Registry $drive)) { $any = $true; break }
        }
        if (-not $any) { return @() }
    }
    $signInTime = [datetime](& $SignInSource)
    $ran = [Collections.Generic.List[string]]::new()
    foreach ($drive in $drives) {
        $schedule = Read-DiskJanitorSchedule $Registry $drive
        $checkTime = & $UtcClock
        if (-not (Test-DiskJanitorDue $signInTime $checkTime $schedule (Read-DiskJanitorScheduleLast $Registry $drive))) { continue }
        $Registry.SetValue("${drive}LastAutomaticCheck", $checkTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
        $ran.Add($drive)
        try { & $RunDrive $drive }
        catch { Write-Error -ErrorAction Continue "$drive automatic check failed. $($_.Exception.Message)" }
    }
    return ,$ran
}

function Get-DiskJanitorDueDrives([datetime]$SignIn, [datetime]$Now, $System, $Data, $LastSystem, $LastData) {
    $systemDue = Test-DiskJanitorDue $SignIn $Now $System $LastSystem
    $dataDue = Test-DiskJanitorDue $SignIn $Now $Data $LastData
    if ($systemDue -and $dataDue) { return 'Both' }
    if ($systemDue) { return 'System' }
    if ($dataDue) { return 'Data' }
    return ''
}

function Get-DiskJanitorSignIn {
    if (-not ('DiskJanitor.Session' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiskJanitor
{
    public static class Session
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WtsInfo
        {
            public int State;
            public uint SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames;
            public uint IncomingCompressedBytes, OutgoingCompressedBytes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Station;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
            public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int kind,
            out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr buffer);

        public static DateTime SignInUtc()
        {
            const int CurrentSession = -1;
            const int SessionInformation = 24;
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInformation, out buffer, out bytes))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (bytes < Marshal.SizeOf(typeof(WtsInfo)))
                    throw new InvalidOperationException("Windows returned incomplete session information.");
                var info = (WtsInfo)Marshal.PtrToStructure(buffer, typeof(WtsInfo));
                if (info.SessionId == 0 || info.LogonTime <= 0)
                    throw new InvalidOperationException("DiskJanitor needs an interactive Windows sign-in.");
                return DateTime.FromFileTimeUtc(info.LogonTime);
            }
            finally { WTSFreeMemory(buffer); }
        }
    }
}
'@
    }
    [DiskJanitor.Session]::SignInUtc()
}

function Read-DiskJanitorSchedule($Key, [string]$Drive) {
    # System and Data keep their historical default (on, 30 minutes). Enrolled drives default to off.
    $default = if ($Drive -in 'System', 'Data') { '1:30' } else { '0:30' }
    try { ConvertFrom-DiskJanitorSchedule ($Key.GetValue("${Drive}Schedule", $default)) }
    catch { Write-Warning "$Drive automatic checks paused. $($_.Exception.Message)"; @{ Enabled=$false; Minutes=30 } }
}

function Read-DiskJanitorScheduleLast($Key, [string]$Drive) {
    $last = $Key.GetValue("${Drive}LastAutomaticCheck", $null)
    if ($last -is [long] -and $last -gt 0 -and $last -le 2650467743999999999L) { [datetime]::FromFileTimeUtc($last) }
}

# The task discards console output, so dispatch problems are written to logs\dispatcher.log
# (kept under 256 KiB). The engine's own history ignores this file.
function Write-DispatchLog([string]$Message) {
    try {
        $logs = Join-Path $PSScriptRoot 'logs'
        $item = Get-Item -LiteralPath $logs -Force -ErrorAction SilentlyContinue
        if ($item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) { return }
        $null = [IO.Directory]::CreateDirectory($logs)
        $path = Join-Path $logs 'dispatcher.log'
        if ([IO.File]::Exists($path) -and (Get-Item -LiteralPath $path).Length -gt 256KB) { [IO.File]::Delete($path) }
        Add-Content -LiteralPath $path -Value ('[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'), $Message) -Encoding UTF8
    } catch { }
}

if ($Dispatch -or $Status) {
    $ErrorActionPreference = 'Stop'
    $registry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\StorageChronicle\DiskJanitor', [bool]$Dispatch)
    if (-not $registry) { throw 'DiskJanitor is not registered for this Windows user.' }
    $mutex = $null
    $entered = $false
    try {
        $system = Read-DiskJanitorSchedule $registry 'System'
        $data = Read-DiskJanitorSchedule $registry 'Data'
        $now = [datetime]::UtcNow
        $lastSystem = Read-DiskJanitorScheduleLast $registry 'System'
        $lastData = Read-DiskJanitorScheduleLast $registry 'Data'
        $anyInterval = $false
        foreach ($drive in (Get-DiskJanitorDriveKeys $registry)) {
            if (Test-DiskJanitorInterval $now (Read-DiskJanitorSchedule $registry $drive) (Read-DiskJanitorScheduleLast $registry $drive)) { $anyInterval = $true }
        }
        if (-not $Status -and -not $anyInterval) { return }
        $signIn = Get-DiskJanitorSignIn
        if ($Status) {
            [pscustomobject]@{ SignInUtc=$signIn; System=$system; Data=$data;
                Due=(Get-DiskJanitorDueDrives $signIn $now $system $data $lastSystem $lastData) } |
                ConvertTo-Json -Compress
            return
        }

        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $mutex = [Threading.Mutex]::new($false, ('Global\DiskJanitor-' + $sid))
        try { $entered = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $entered = $true }
        if (-not $entered) { Write-DispatchLog 'Skipped this poll: another DiskJanitor session is running.'; return }
        $engine = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-DiskJanitor.ps1') -Force
        if ($engine.PSIsContainer -or ($engine.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'DiskJanitor requires a regular engine file.'
        }
        $ran = Invoke-DiskJanitorDispatch $registry { [datetime]::UtcNow } { $signIn } {
            param($Drive)
            & $engine.FullName -Scheduled -ScheduledDrive $Drive
        }
        if ($ran.Count) { Write-DispatchLog "Checked: $($ran -join ', ')." }
    } catch {
        if ($Dispatch) { Write-DispatchLog "Dispatch failed: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)" }
        throw
    } finally {
        if ($entered) { $mutex.ReleaseMutex() }
        if ($mutex) { $mutex.Dispose() }
        $registry.Dispose()
    }
}
