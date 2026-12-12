#Requires -Version 5.1
param([switch]$Dispatch, [switch]$Status)

function ConvertFrom-DiskJanitorSchedule([string]$Value) {
    if ($Value -cnotmatch '\A([01]):([1-9][0-9]{0,3})\z' -or [int]$Matches[2] -gt 1440) {
        throw 'DiskJanitor check interval must be between 1 and 1,440 minutes.'
    }
    @{ Enabled = $Matches[1] -eq '1'; Minutes = [int]$Matches[2] }
}

# --- Side-effect-free policy decisions, shared with Invoke-DiskJanitor.ps1 ------------------------

# Scheduled band. At or above the preventive trigger nothing runs; from the urgent trigger (inclusive) up
# to the preventive trigger cleanup waits for AC power and idle time; below the urgent trigger it runs at
# once. Equal triggers leave no preventive band. Mirrors ScheduledPolicy.Band in StorageChronicle.Core.
function Get-DiskJanitorBand([long]$Free, [long]$Urgent, [long]$Preventive) {
    if ($Free -ge $Preventive) { return 'AboveTrigger' }
    if ($Free -ge $Urgent) { return 'Preventive' }
    return 'Urgent'
}

# Preventive cleanup needs AC power and at least 10 minutes of verified idle time. Unknown power or idle
# state defers; an idle counter that wrapped is not trusted.
function Get-PowerDeferralReason([bool]$PowerKnown, [int]$AcLine, [bool]$IdleKnown, [uint32]$IdleMilliseconds) {
    if (-not $PowerKnown -or $AcLine -eq 255) { return 'AC power status unavailable' }
    if ($AcLine -ne 1) { return 'running on battery' }
    if (-not $IdleKnown) { return 'keyboard and mouse idle time unavailable' }
    if ($IdleMilliseconds -gt [int]::MaxValue -or $IdleMilliseconds -lt 600000) {
        return 'interactive session has less than 10 minutes of verified idle time'
    }
}

# Cache steps wait 24 hours after they last removed something, or 1 hour below the urgent threshold.
# The boundary itself is no longer cooling down.
function Get-CooldownReason([string]$LastRun, [DateTimeOffset]$Now, [long]$Available, [long]$UrgentThreshold) {
    if (-not $LastRun) { return }
    $hours = if ($Available -lt $UrgentThreshold) { 1 } else { 24 }
    $next = [DateTimeOffset]::Parse($LastRun, [Globalization.CultureInfo]::InvariantCulture).AddHours($hours)
    if ($next -gt $Now) { return "$hours-hour cooldown until $($next.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss zzz'))" }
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

# Per-drive dispatch state, kept apart from the schedule anchor that Save schedule writes:
#   <Drive>LastAutomaticCheck   QWord  timing anchor: settings save, or an attempt that observed normal cadence
#   <Drive>LastAttempt          QWord  when the last dispatch attempt started (written before it runs)
#   <Drive>LastAttemptId        String unique ID of that attempt
#   <Drive>LastSuccessfulCheck  QWord  when the last check completed successfully (never inferred)
#   <Drive>LastOutcome          String outcome: reason (bounded)
#   <Drive>NextRetry            QWord  bounded retry after a transient failure, absent otherwise
#   <Drive>RetryCount           DWord  retries used in the current failure streak
$DiskJanitorRetryMinutes = @(5, 15)

function Read-DiskJanitorFileTime($Key, [string]$Name) {
    $value = $Key.GetValue($Name, $null)
    if ($value -is [long] -and $value -gt 0 -and $value -le 2650467743999999999L) { [datetime]::FromFileTimeUtc($value) }
}

# The attempt that last started also anchors timing, so a crash mid-check never repeats on every poll.
function Get-DiskJanitorTimingAnchor($Key, [string]$Drive) {
    $anchor = Read-DiskJanitorScheduleLast $Key $Drive
    $attempt = Read-DiskJanitorFileTime $Key "${Drive}LastAttempt"
    if ($attempt -and (-not $anchor -or $attempt -gt $anchor)) { return $attempt }
    return $anchor
}

# Regular or retry due. A retry exists only for an enabled drive.
function Get-DiskJanitorDispatchReason([datetime]$SignIn, [datetime]$Now, $Schedule, $Key, [string]$Drive) {
    if (-not $Schedule.Enabled) { return $null }
    if (Test-DiskJanitorDue $SignIn $Now $Schedule (Get-DiskJanitorTimingAnchor $Key $Drive)) { return 'Regular' }
    $retry = Read-DiskJanitorFileTime $Key "${Drive}NextRetry"
    if ($retry -and $Now -ge $retry) { return 'Retry' }
    return $null
}

<#
Install and upgrade: records a missing System or Data schedule as off ('0:30'). Explicit values,
enabled or not and valid or not, are never changed; enrolled drives already default to off; and a
registered or enabled task grants nothing by itself. Returns the names that were written.
#>
function Initialize-DiskJanitorScheduleDefaults($Key) {
    $written = [Collections.Generic.List[string]]::new()
    foreach ($drive in 'System', 'Data') {
        $name = "${drive}Schedule"
        if ($null -eq $Key.GetValue($name, $null)) {
            $Key.SetValue($name, '0:30', [Microsoft.Win32.RegistryValueKind]::String)
            $written.Add($name)
        }
    }
    return ,$written
}

# Cheap pre-check without the sign-in time: could any drive be due now?
function Test-DiskJanitorAnyPollWork($Key, [datetime]$Now, $Drives) {
    foreach ($drive in $Drives) {
        $schedule = Read-DiskJanitorSchedule $Key $drive
        if (-not $schedule.Enabled) { continue }
        if (Test-DiskJanitorInterval $Now $schedule (Get-DiskJanitorTimingAnchor $Key $drive)) { return $true }
        $retry = Read-DiskJanitorFileTime $Key "${drive}NextRetry"
        if ($retry -and $Now -ge $retry) { return $true }
    }
    return $false
}

function Clear-DiskJanitorRetry($Key, [string]$Drive) {
    foreach ($name in "${Drive}NextRetry", "${Drive}RetryCount") {
        if ($null -ne $Key.GetValue($name, $null)) { $Key.DeleteValue($name, $false) }
    }
}

# A retry belongs to an enabled schedule only. Turning a drive off discards it, so turning it on again
# never inherits an old retry.
function Clear-DisabledDiskJanitorRetries($Key, $Drives) {
    foreach ($drive in $Drives) {
        if (-not (Read-DiskJanitorSchedule $Key $drive).Enabled) { Clear-DiskJanitorRetry $Key $drive }
    }
}

# Only a clearly transient problem before any deletion may be retried: a locked or briefly unavailable
# file, a timeout or a Windows API failure. Settings, permission and unknown errors are never replayed.
function Test-DiskJanitorTransient($Exception) {
    $base = if ($Exception) { $Exception.GetBaseException() } else { $null }
    if (-not $base) { return $false }
    if ($base -is [IO.FileNotFoundException] -or $base -is [IO.DirectoryNotFoundException] -or $base -is [UnauthorizedAccessException]) { return $false }
    return ($base -is [IO.IOException] -or $base -is [TimeoutException] -or $base -is [ComponentModel.Win32Exception])
}

<#
Turns what one drive's check returned (or threw) into a typed outcome. Success is never inferred from
the absence of an exception: the engine must report a terminal outcome. Kind is Success, Deferred
(policy deferral, normal cadence), Retry (transient, before any deletion) or Failure.
#>
function Get-DiskJanitorCheckOutcome($Result, $Exception, [int]$ExitCode) {
    $deleted = $Result -is [Collections.IDictionary] -and $Result['deleted'] -eq $true
    if ($Exception) {
        $retry = (-not $deleted) -and (Test-DiskJanitorTransient $Exception)
        return @{ Outcome = 'Failed'; Kind = $(if ($retry) { 'Retry' } else { 'Failure' }); Deleted = $deleted
            Reason = $Exception.GetBaseException().Message }
    }
    if ($ExitCode) { return @{ Outcome = 'Failed'; Kind = 'Failure'; Deleted = $deleted; Reason = "The check exited with code $ExitCode." } }
    $outcome = if ($Result -is [Collections.IDictionary]) { [string]$Result['outcome'] } else { '' }
    $reason = if ($Result -is [Collections.IDictionary]) { [string]$Result['reason'] } else { '' }
    switch -CaseSensitive ($outcome) {
        'NoAction' { return @{ Outcome = 'NoAction'; Kind = 'Success'; Deleted = $deleted; Reason = $reason } }
        'Cleaned' { return @{ Outcome = 'Cleaned'; Kind = 'Success'; Deleted = $deleted; Reason = $reason } }
        'Deferred' { return @{ Outcome = 'Deferred'; Kind = 'Deferred'; Deleted = $deleted; Reason = $reason } }
        'Partial' { return @{ Outcome = 'Partial'; Kind = 'Failure'; Deleted = $deleted; Reason = $reason } }
        'Failed' { return @{ Outcome = 'Failed'; Kind = 'Failure'; Deleted = $deleted; Reason = $reason } }
        default { return @{ Outcome = 'Unknown'; Kind = 'Failure'; Deleted = $deleted; Reason = 'The check ended without reporting an outcome. It is not counted as successful.' } }
    }
}

# Keeps reasons short and free of the profile path.
function Protect-DispatchText([string]$Text) {
    if (-not $Text) { return '' }
    $profile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    if ($profile) { $Text = $Text.Replace($profile, '%USERPROFILE%') }
    $Text = ($Text -replace '\s+', ' ').Trim()
    if ($Text.Length -gt 300) { $Text = $Text.Substring(0, 300) + '...' }
    return $Text
}

<#
One poll of the scheduled task. For each due drive the attempt is recorded before its check runs, so a
slow, failing or crashed check never repeats in the same poll or on every poll after a restart. The
check's result decides what is stored: a successful check, a policy deferral, a bounded retry for a
transient failure before any deletion, or a failure. Drives never write each other's values. Returns a
typed result per attempted drive.
$Registry needs GetValue(name, default), SetValue(name, value, kind), DeleteValue(name, throw) and GetValueNames().
#>
# Parameter names are deliberately unusual: PowerShell names are case-insensitive, and a caller's
# script block such as { $signIn } must still find the caller's variable, not a parameter here.
function Invoke-DiskJanitorDispatch($Registry, [scriptblock]$UtcClock, [scriptblock]$SignInSource, [scriptblock]$RunDrive, [switch]$Quick,
        [scriptblock]$WriteLog = { param($Line) Write-DispatchLog $Line }) {
    $drives = Get-DiskJanitorDriveKeys $Registry
    Clear-DisabledDiskJanitorRetries $Registry $drives
    if ($Quick -and -not (Test-DiskJanitorAnyPollWork $Registry (& $UtcClock) $drives)) { return @() }
    $signInTime = [datetime](& $SignInSource)
    $results = [Collections.Generic.List[object]]::new()
    foreach ($drive in $drives) {
        # Permission is reread immediately before each drive; a disabled drive keeps no retry.
        $schedule = Read-DiskJanitorSchedule $Registry $drive
        if (-not $schedule.Enabled) { Clear-DiskJanitorRetry $Registry $drive; continue }
        $attemptTime = & $UtcClock
        $why = Get-DiskJanitorDispatchReason $signInTime $attemptTime $schedule $Registry $drive
        if (-not $why) { continue }
        $attemptId = [guid]::NewGuid().ToString('N')
        $Registry.SetValue("${drive}LastAttempt", $attemptTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
        $Registry.SetValue("${drive}LastAttemptId", $attemptId, [Microsoft.Win32.RegistryValueKind]::String)
        # The check fills this table as it goes, so whether anything was deleted survives an exception.
        $table = @{ outcome = $null; reason = $null; deleted = $false }
        $value = $null
        $failure = $null
        $global:LASTEXITCODE = 0
        try { $value = & $RunDrive $drive $table } catch { $failure = $_.Exception }
        $exitCode = [int]$global:LASTEXITCODE
        $returned = @($value | Where-Object { $_ -is [Collections.IDictionary] }) | Select-Object -Last 1
        if (-not $returned -or $table['deleted']) {
            if ($returned) { $table['outcome'] = $returned['outcome']; $table['reason'] = $returned['reason'] }
            $returned = $table
        }
        $check = Get-DiskJanitorCheckOutcome $returned $failure $exitCode
        $completed = & $UtcClock
        $reason = Protect-DispatchText $check.Reason
        $retryAt = $null
        # The schedule may have changed during the attempt: never schedule a retry for a disabled drive.
        $stillEnabled = (Read-DiskJanitorSchedule $Registry $drive).Enabled
        switch ($check.Kind) {
            'Success' {
                $Registry.SetValue("${drive}LastSuccessfulCheck", $completed.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                $Registry.SetValue("${drive}LastAutomaticCheck", $attemptTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                Clear-DiskJanitorRetry $Registry $drive
            }
            'Retry' {
                $used = $Registry.GetValue("${drive}RetryCount", 0)
                $used = if ($used -is [int] -and $used -ge 0) { $used } else { 0 }
                if ($stillEnabled -and $used -lt $DiskJanitorRetryMinutes.Count) {
                    $retryAt = $attemptTime.AddMinutes($DiskJanitorRetryMinutes[$used])
                    $Registry.SetValue("${drive}NextRetry", $retryAt.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                    $Registry.SetValue("${drive}RetryCount", $used + 1, [Microsoft.Win32.RegistryValueKind]::DWord)
                } else {
                    # Retries exhausted (or the drive was turned off): resume the normal cadence.
                    $Registry.SetValue("${drive}LastAutomaticCheck", $attemptTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                    Clear-DiskJanitorRetry $Registry $drive
                }
            }
            default {
                # A deferral observes normal policy timing; a failure is never replayed early.
                $Registry.SetValue("${drive}LastAutomaticCheck", $attemptTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                Clear-DiskJanitorRetry $Registry $drive
            }
        }
        $outcomeText = if ($reason) { "$($check.Outcome): $reason" } else { $check.Outcome }
        $Registry.SetValue("${drive}LastOutcome", $outcomeText, [Microsoft.Win32.RegistryValueKind]::String)
        $retryText = if ($retryAt) { " Retry at $($retryAt.ToLocalTime().ToString('yyyy-MM-dd HH:mm'))." } elseif ($check.Kind -eq 'Retry') { ' Retries exhausted; next regular check as scheduled.' } else { '' }
        & $WriteLog "${drive}: $why attempt $attemptId $outcomeText$retryText"
        $results.Add([pscustomobject]@{ Drive = $drive; AttemptId = $attemptId; AttemptUtc = $attemptTime; CompletedUtc = $completed
            Outcome = $check.Outcome; Kind = $check.Kind; Reason = $reason; RetryEligible = ($check.Kind -eq 'Retry'); NextRetryUtc = $retryAt })
    }
    return ,$results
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
    # Only an explicitly saved, valid schedule grants permission. Every drive, System and Data included,
    # is off when its value is missing (State Off), and paused when it is malformed or unreadable.
    try { $value = $Key.GetValue("${Drive}Schedule", $null) }
    catch {
        Write-Warning "$Drive automatic checks paused. The saved schedule could not be read."
        return @{ Enabled = $false; Minutes = 30; State = 'Paused' }
    }
    if ($null -eq $value) { return @{ Enabled = $false; Minutes = 30; State = 'Off' } }
    try {
        if ($value -isnot [string]) { throw 'The saved schedule has the wrong type.' }
        $schedule = ConvertFrom-DiskJanitorSchedule $value
        $schedule.State = if ($schedule.Enabled) { 'On' } else { 'Off' }
        return $schedule
    } catch {
        Write-Warning "$Drive automatic checks paused. $($_.Exception.Message)"
        return @{ Enabled = $false; Minutes = 30; State = 'Paused' }
    }
}

function Read-DiskJanitorScheduleLast($Key, [string]$Drive) {
    $last = $Key.GetValue("${Drive}LastAutomaticCheck", $null)
    if ($last -is [long] -and $last -gt 0 -and $last -le 2650467743999999999L) { [datetime]::FromFileTimeUtc($last) }
}

# The task discards console output, so dispatch problems are written to logs\dispatcher.log
# (kept under 256 KiB). The engine's own history ignores this file.
function Write-DispatchLog([string]$Message) {
    try {
        $logs = if ($script:DispatchLogDirectory) { $script:DispatchLogDirectory } else { Join-Path $PSScriptRoot 'logs' }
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
        if ($Dispatch) { Clear-DisabledDiskJanitorRetries $registry (Get-DiskJanitorDriveKeys $registry) }
        if (-not $Status -and -not (Test-DiskJanitorAnyPollWork $registry $now (Get-DiskJanitorDriveKeys $registry))) { return }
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
        # Each drive's check fills its own result table; ordinary engine output is discarded and never
        # read as a result. Outcomes are written to the registry and logs\dispatcher.log per drive.
        $null = Invoke-DiskJanitorDispatch $registry { [datetime]::UtcNow } { $signIn } {
            param($Drive, $Result)
            $null = & $engine.FullName -Scheduled -ScheduledDrive $Drive -ScheduledResult $Result
        }
    } catch {
        if ($Dispatch) { Write-DispatchLog "Dispatch failed: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)" }
        throw
    } finally {
        if ($entered) { $mutex.ReleaseMutex() }
        if ($mutex) { $mutex.Dispose() }
        $registry.Dispose()
    }
}
