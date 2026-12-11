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
    try { ConvertFrom-DiskJanitorSchedule ($Key.GetValue("${Drive}Schedule", '1:30')) }
    catch { Write-Warning "$Drive automatic checks paused. $($_.Exception.Message)"; @{ Enabled=$false; Minutes=30 } }
}

function Read-DiskJanitorScheduleLast($Key, [string]$Drive) {
    $last = $Key.GetValue("${Drive}LastAutomaticCheck", $null)
    if ($last -is [long] -and $last -gt 0 -and $last -le 2650467743999999999L) { [datetime]::FromFileTimeUtc($last) }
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
        if (-not $Status -and -not ((Test-DiskJanitorInterval $now $system $lastSystem) -or
                (Test-DiskJanitorInterval $now $data $lastData))) { return }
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
        if (-not $entered) { return }
        $engine = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-DiskJanitor.ps1') -Force
        if ($engine.PSIsContainer -or ($engine.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'DiskJanitor requires a regular engine file.'
        }
        foreach ($drive in 'System','Data') {
            $schedule = Read-DiskJanitorSchedule $registry $drive
            $now = [datetime]::UtcNow
            if (-not (Test-DiskJanitorDue $signIn $now $schedule (Read-DiskJanitorScheduleLast $registry $drive))) { continue }
            $registry.SetValue("${drive}LastAutomaticCheck", $now.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
            try { & $engine.FullName -Scheduled -ScheduledDrive $drive }
            catch { Write-Error -ErrorAction Continue "$drive automatic check failed. $($_.Exception.Message)" }
        }
    } finally {
        if ($entered) { $mutex.ReleaseMutex() }
        if ($mutex) { $mutex.Dispose() }
        $registry.Dispose()
    }
}
