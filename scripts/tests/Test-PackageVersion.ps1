#Requires -Version 5.1
<#
Inspects a published or extracted StorageChronicle package: the executable's product and file
versions must match the intended release and commit, and the engine manifest must list the
matching version and files with correct hashes. Exit code = number of failed checks.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackageDirectory,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$Commit
)

$ErrorActionPreference = 'Stop'
$release = & (Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'Get-ReleaseVersion.ps1') -Tag $Version | ConvertFrom-Json
$failures = 0
function Check([string]$Name, [bool]$Condition, [string]$Detail) {
    if ($Condition) { Write-Host "PASS $Name" } else { $script:failures++; Write-Host "FAIL $Name :: $Detail" }
}

$exe = Join-Path $PackageDirectory 'StorageChronicle.App.exe'
$info = (Get-Item -LiteralPath $exe).VersionInfo
$expected = "$($release.SemVer)+$Commit"
Check 'product version names the release and commit once' ($info.ProductVersion -ceq $expected) "got '$($info.ProductVersion)', expected '$expected'"
Check 'file version is numeric and matches' ($info.FileVersion -ceq $release.FileVersion) "got '$($info.FileVersion)', expected '$($release.FileVersion)'"
Check 'product name' ($info.ProductName -ceq 'StorageChronicle') "got '$($info.ProductName)'"

$manifestPath = Join-Path $PackageDirectory 'engine-manifest.json'
if (Test-Path -LiteralPath $manifestPath) {
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    Check 'manifest app version' ($manifest.appVersion -ceq $release.SemVer) "got '$($manifest.appVersion)'"
    Check 'manifest commit' ($manifest.commit -ceq $Commit) "got '$($manifest.commit)'"
    Check 'manifest protocol' ($manifest.protocol -ceq 'cleanup-plan-v1') "got '$($manifest.protocol)'"
    foreach ($file in $manifest.files) {
        $path = Join-Path $PackageDirectory ($file.name -replace '/', '\')
        $hash = if (Test-Path -LiteralPath $path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() } else { 'missing' }
        Check "engine file $($file.name)" ($hash -ceq $file.sha256) "hash $hash"
    }
} else { Check 'engine manifest present' $false 'engine-manifest.json is missing' }
Write-Host "Package checks failed: $failures"
exit $failures
