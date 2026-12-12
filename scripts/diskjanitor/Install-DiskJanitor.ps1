#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Install')]
param(
    [Parameter(ParameterSetName = 'Install')]
    [Parameter(ParameterSetName = 'Preview')][string]$InstallDirectory,
    [Parameter(ParameterSetName = 'Uninstall', Mandatory)][switch]$Uninstall,
    [Parameter(ParameterSetName = 'Preview', Mandatory)][switch]$Preview
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this installer from non-elevated Windows PowerShell as the user who will run DiskJanitor.'
}
$sid = $identity.User.Value
$localData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if (-not $localData) { throw 'Could not resolve local application data for the current Windows user.' }

function Resolve-TaskSid([string]$Account) {
    if ($Account -match '^S-1-') { return $Account }
    try { [Security.Principal.NTAccount]::new($Account).Translate([Security.Principal.SecurityIdentifier]).Value }
    catch [Security.Principal.IdentityNotMappedException] { Write-Verbose 'Task principal could not be resolved.' }
}

function Confirm-InstallDirectory([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:[\\/]') { throw 'Provide an absolute path on a local fixed drive.' }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $root = [IO.Path]::GetPathRoot($Path)
    if ($full -eq $root.TrimEnd('\') -or [IO.DriveInfo]::new($root).DriveType -ne 'Fixed') {
        throw 'Use a directory on a local fixed drive.'
    }
    for ($dir = [IO.DirectoryInfo]::new($full); $dir; $dir = $dir.Parent) {
        $entry = Get-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
        if ($entry -and (-not $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
            throw "Installation path is not a regular directory: $($dir.FullName)"
        }
    }
    $full
}

function Confirm-RegularScript([string]$Path) {
    $entry = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "DiskJanitor requires a regular file: $Path"
    }
}

function Copy-InstalledScript([string]$Source, [string]$Destination) {
    Confirm-RegularScript $Source
    if ($Source -eq $Destination) { return }
    $entry = Get-Item -LiteralPath $Destination -Force -ErrorAction SilentlyContinue
    if ($entry) { Confirm-RegularScript $Destination }
    $temp = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ("install-" + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::Copy($Source, $temp)
        if ($entry) {
            Confirm-RegularScript $Destination
            [IO.File]::Replace($temp, $Destination, [NullString]::Value)
        } else {
            [IO.File]::Move($temp, $Destination)
        }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

$taskName = 'Invoke-DiskJanitor'
$taskFolder = "\DiskJanitor-$sid"
$launcherName = 'DiskJanitorLauncher.exe'
$registryPath = 'HKCU:\Software\StorageChronicle\DiskJanitor'
$registryName = 'HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor'
$legacy = Get-ScheduledTask -TaskName $taskName -TaskPath '\DiskJanitor\' -ErrorAction SilentlyContinue
if ($legacy -and (Resolve-TaskSid $legacy.Principal.UserId) -eq $sid -and
    $legacy.Actions.Count -eq 1 -and
    ($legacy.Actions[0].Arguments -match '(Invoke-DiskJanitor\.ps1"\s+-Scheduled|DiskJanitorSchedule\.ps1"\s+-Dispatch)$' -or
        [IO.Path]::GetFileName($legacy.Actions[0].Execute) -eq $launcherName)) {
    $taskFolder = '\DiskJanitor'
} else {
    $legacy = $null
}
$taskPath = $taskFolder + '\'
$taskFullName = $taskPath + $taskName
$registered = Get-ScheduledTask -TaskName $taskName -TaskPath $taskPath -ErrorAction SilentlyContinue
if ($registered -and (Resolve-TaskSid $registered.Principal.UserId) -ne $sid) {
    throw "Task $taskFullName belongs to another user."
}
if ($Uninstall) {
    if ($registered -and $PSCmdlet.ShouldProcess($taskFullName, 'Unregister scheduled task')) {
        Unregister-ScheduledTask -TaskName $taskName -TaskPath $taskPath -Confirm:$false
        Remove-ItemProperty -LiteralPath $registryPath -Name ScheduleVersion -ErrorAction SilentlyContinue
    }
    return
}

$existingDirectory = (Get-ItemProperty -LiteralPath $registryPath -Name InstallDirectory -ErrorAction SilentlyContinue).InstallDirectory
if ($registered -and $registered.Actions.Count -eq 1 -and $registered.Actions[0].WorkingDirectory) {
    $taskDirectory = Confirm-InstallDirectory $registered.Actions[0].WorkingDirectory
    if ($existingDirectory -and (Confirm-InstallDirectory $existingDirectory) -ne $taskDirectory) {
        throw 'The existing task and app registration disagree about the DiskJanitor location.'
    }
    $existingDirectory = $taskDirectory
}
if (-not $InstallDirectory) {
    $InstallDirectory = if ($existingDirectory) { $existingDirectory } else { Join-Path $localData 'DiskJanitor' }
}
$workingDirectory = Confirm-InstallDirectory $InstallDirectory
if ($workingDirectory -match '%[^%]+%') {
    throw 'Task Scheduler expands percent-delimited variables. Choose a directory with a literal path.'
}
$userFolders = @(
    [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile),
    $localData,
    [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData)
)
foreach ($folder in $userFolders) {
    if ($folder -and ($folder.TrimEnd('\') -eq $workingDirectory -or
            $folder.StartsWith($workingDirectory + '\', [StringComparison]::OrdinalIgnoreCase))) {
        throw 'Choose a dedicated DiskJanitor directory that does not contain the profile or application-data roots.'
    }
}
if (-not $Preview -and $existingDirectory -and $workingDirectory -ne (Confirm-InstallDirectory $existingDirectory)) {
    throw 'DiskJanitor upgrades keep the existing directory, settings, logs and cooldowns. Rerun without -InstallDirectory.'
}
$sourceDirectory = Confirm-InstallDirectory $PSScriptRoot
$scriptName = 'Invoke-DiskJanitor.ps1'
$scriptPath = Join-Path $workingDirectory $scriptName
Confirm-RegularScript (Join-Path $sourceDirectory $scriptName)
$scheduleName = 'DiskJanitorSchedule.ps1'
$schedulePath = Join-Path $workingDirectory $scheduleName
Confirm-RegularScript (Join-Path $sourceDirectory $scheduleName)
$launcherPath = Join-Path $workingDirectory $launcherName
$launcherSource = Join-Path $sourceDirectory 'DiskJanitorLauncher.cs'
Confirm-RegularScript $launcherSource
$dataModule = 'DataDriveCleanup.ps1'
$includeDataModule = '# DiskJanitor capability: data-drive-cleanup-v1' -cin
    @(Get-Content -LiteralPath (Join-Path $sourceDirectory $scriptName) -TotalCount 8)
if ($includeDataModule) { Confirm-RegularScript (Join-Path $sourceDirectory $dataModule) }
$cleanupEngine = 'CleanupEngine.ps1'
$includeCleanupEngine = '# DiskJanitor capability: cleanup-plan-v1' -cin
    @(Get-Content -LiteralPath (Join-Path $sourceDirectory $scriptName) -TotalCount 16)
if ($includeCleanupEngine) { Confirm-RegularScript (Join-Path $sourceDirectory $cleanupEngine) }
$escapedLauncher = [Security.SecurityElement]::Escape($launcherPath)
$escapedDirectory = [Security.SecurityElement]::Escape($workingDirectory)
$startAt = [DateTimeOffset]::UtcNow.AddMinutes(1).ToString('yyyy-MM-ddTHH:mm:sszzz', [Globalization.CultureInfo]::InvariantCulture)
$taskXml = @"
<?xml version="1.0"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Check each DiskJanitor drive at its saved interval after Windows sign-in.</Description>
  </RegistrationInfo>
  <Triggers>
    <TimeTrigger>
      <Repetition><Interval>PT1M</Interval></Repetition>
      <StartBoundary>$startAt</StartBoundary>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id="DiskJanitorUser">
      <UserId>$sid</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
  </Settings>
  <Actions Context="DiskJanitorUser">
    <Exec>
      <Command>$escapedLauncher</Command>
      <WorkingDirectory>$escapedDirectory</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@

$service = New-Object -ComObject 'Schedule.Service'
$service.Connect()
$definition = $service.NewTask(0)
$definition.XmlText = $taskXml
if ($Preview) {
    $definition.XmlText
    return
}
$oldAction = '"' + $scriptPath + '" -Scheduled'
$dispatcherAction = '"' + $schedulePath + '" -Dispatch'
$arguments = if ($registered -and $registered.Actions.Count -eq 1) { [string]$registered.Actions[0].Arguments } else { '' }
$currentTask = $registered -and $registered.Actions.Count -eq 1 -and -not $arguments -and
    [string]::Equals($registered.Actions[0].Execute, $launcherPath, [StringComparison]::OrdinalIgnoreCase)
if ($registered -and -not $currentTask -and -not $arguments.EndsWith($oldAction, [StringComparison]::OrdinalIgnoreCase) -and
    -not $arguments.EndsWith($dispatcherAction, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Task $taskFullName does not point to this DiskJanitor installation."
}
if (-not $PSCmdlet.ShouldProcess($taskFullName, "Install DiskJanitor in $workingDirectory")) { return }

$mutex = [Threading.Mutex]::new($false, ('Global\DiskJanitor-' + $sid))
$entered = $false
try {
    try { $entered = $mutex.WaitOne([TimeSpan]::FromSeconds(15)) } catch [Threading.AbandonedMutexException] { $entered = $true }
    if (-not $entered) { throw 'DiskJanitor is busy. Retry installation after it finishes.' }
    [void][IO.Directory]::CreateDirectory($workingDirectory)
    $null = Confirm-InstallDirectory $workingDirectory
    $stage = Join-Path $workingDirectory ("diskjanitor-launch-" + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        Add-Type -Path $launcherSource -OutputType WindowsApplication -OutputAssembly $stage
        Copy-InstalledScript $stage $launcherPath
    } finally {
        if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) }
    }
    Copy-InstalledScript $launcherSource (Join-Path $workingDirectory 'DiskJanitorLauncher.cs')
    # Dependencies first, the main engine last, so a partly copied upgrade never runs a new engine with old modules.
    if ($includeCleanupEngine) { Copy-InstalledScript (Join-Path $sourceDirectory $cleanupEngine) (Join-Path $workingDirectory $cleanupEngine) }
    if ($includeDataModule) { Copy-InstalledScript (Join-Path $sourceDirectory $dataModule) (Join-Path $workingDirectory $dataModule) }
    Copy-InstalledScript (Join-Path $sourceDirectory $scheduleName) $schedulePath
    Copy-InstalledScript (Join-Path $sourceDirectory $scriptName) $scriptPath
    $installerName = 'Install-DiskJanitor.ps1'
    Copy-InstalledScript (Join-Path $sourceDirectory $installerName) (Join-Path $workingDirectory $installerName)

    if (-not (Test-Path -LiteralPath $registryPath)) { New-Item -Path $registryPath -Force | Out-Null }
    Set-ItemProperty -LiteralPath $registryPath -Name InstallDirectory -Value $workingDirectory
    # A missing schedule never grants permission, and neither does a registered or enabled task. Fresh
    # installs and upgrades record missing System and Data schedules as off ('0:30'); explicit values,
    # including invalid ones (shown as paused until saved again), are never overwritten.
    . (Join-Path $sourceDirectory $scheduleName) # defines functions only; its entry point needs -Dispatch or -Status
    $scheduleKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\StorageChronicle\DiskJanitor', $true)
    try { $null = Initialize-DiskJanitorScheduleDefaults $scheduleKey } finally { $scheduleKey.Dispose() }
    if ($currentTask) { $registered }
    else {
        foreach ($drive in 'System','Data') {
            $name = "${drive}LastAutomaticCheck"
            if ($null -eq [Microsoft.Win32.Registry]::GetValue($registryName, $name, $null)) {
                New-ItemProperty -LiteralPath $registryPath -Name $name -PropertyType QWord -Value ([datetime]::UtcNow.ToFileTimeUtc()) | Out-Null
            }
        }
        try { $null = $service.GetFolder($taskFolder) }
        catch {
            if ($_.Exception.GetBaseException().HResult -notin @(-2147024894, -2147024893)) { throw }
            $rootFolder = $service.GetFolder('\')
            $null = $rootFolder.CreateFolder($taskFolder.TrimStart('\'), $null)
        }
        Register-ScheduledTask -TaskName $taskName -TaskPath $taskPath -Xml $definition.XmlText -Force
    }
    New-ItemProperty -LiteralPath $registryPath -Name ScheduleVersion -PropertyType DWord -Value 1 -Force | Out-Null
} finally {
    if ($entered) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
