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
$registryPath = 'HKCU:\Software\StorageChronicle\DiskJanitor'
$legacy = Get-ScheduledTask -TaskName $taskName -TaskPath '\DiskJanitor\' -ErrorAction SilentlyContinue
if ($legacy -and (Resolve-TaskSid $legacy.Principal.UserId) -eq $sid -and
    $legacy.Actions.Count -eq 1 -and $legacy.Actions[0].Arguments -match 'Invoke-DiskJanitor\.ps1"\s+-Scheduled$') {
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
$dataModule = 'DataDriveCleanup.ps1'
$includeDataModule = '# DiskJanitor capability: data-drive-cleanup-v1' -cin
    @(Get-Content -LiteralPath (Join-Path $sourceDirectory $scriptName) -TotalCount 8)
if ($includeDataModule) { Confirm-RegularScript (Join-Path $sourceDirectory $dataModule) }
$escapedScript = [Security.SecurityElement]::Escape($scriptPath)
$escapedDirectory = [Security.SecurityElement]::Escape($workingDirectory)
$windows = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
if (-not $windows) { throw 'Could not resolve the Windows directory.' }
$powershellPath = [Security.SecurityElement]::Escape((Join-Path $windows 'System32\WindowsPowerShell\v1.0\powershell.exe'))
$taskXml = @"
<?xml version="1.0"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Check the Windows volume 30 minutes after sign-in and every 30 minutes thereafter.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Repetition><Interval>PT30M</Interval></Repetition>
      <UserId>$sid</UserId>
      <Delay>PT30M</Delay>
    </LogonTrigger>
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
      <Command>$powershellPath</Command>
      <Arguments>-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "$escapedScript" -Scheduled</Arguments>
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
if ($registered -and ($registered.Actions.Count -ne 1 -or
        -not ([string]$registered.Actions[0].Arguments).EndsWith(('"' + $scriptPath + '" -Scheduled'), [StringComparison]::OrdinalIgnoreCase))) {
    throw "Task $taskFullName does not point to this DiskJanitor installation."
}
if (-not $PSCmdlet.ShouldProcess($taskFullName, "Install DiskJanitor in $workingDirectory")) { return }

[void][IO.Directory]::CreateDirectory($workingDirectory)
$null = Confirm-InstallDirectory $workingDirectory
if ($includeDataModule) { Copy-InstalledScript (Join-Path $sourceDirectory $dataModule) (Join-Path $workingDirectory $dataModule) }
Copy-InstalledScript (Join-Path $sourceDirectory $scriptName) $scriptPath
$installerName = 'Install-DiskJanitor.ps1'
Copy-InstalledScript (Join-Path $sourceDirectory $installerName) (Join-Path $workingDirectory $installerName)

if ($registered) {
    $registered
} else {
    try {
        $null = $service.GetFolder($taskFolder)
    } catch {
        if ($_.Exception.GetBaseException().HResult -notin @(-2147024894, -2147024893)) { throw }
        $rootFolder = $service.GetFolder('\')
        $null = $rootFolder.CreateFolder($taskFolder.TrimStart('\'), $null)
    }
    Register-ScheduledTask -TaskName $taskName -TaskPath $taskPath -Xml $definition.XmlText
}
if (-not (Test-Path -LiteralPath $registryPath)) { New-Item -Path $registryPath -Force | Out-Null }
Set-ItemProperty -LiteralPath $registryPath -Name InstallDirectory -Value $workingDirectory
