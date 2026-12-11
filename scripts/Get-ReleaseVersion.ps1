# Validates a release tag and prints the versions used for build and packaging as JSON.
# Mirrors StorageChronicle.Core.ReleaseVersion; tests compare both.
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$Tag)

$ErrorActionPreference = 'Stop'
$pattern = '\Av?(?<major>0|[1-9][0-9]{0,4})\.(?<minor>0|[1-9][0-9]{0,4})\.(?<patch>0|[1-9][0-9]{0,4})(?:-(?<pre>[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*))?\z'
$match = [regex]::Match($Tag, $pattern)
if (-not $match.Success) { throw 'Use a release version such as v0.2.0 or 0.1.0-preview.8.' }
$major = [int]$match.Groups['major'].Value
$minor = [int]$match.Groups['minor'].Value
$patch = [int]$match.Groups['patch'].Value
$pre = $match.Groups['pre'].Value
$revision = 0
if ($pre) {
    $number = [regex]::Match($pre, '(?<n>[0-9]+)\z')
    if ($number.Success) { $revision = [int]$number.Groups['n'].Value }
}
foreach ($part in @($major, $minor, $patch, $revision)) {
    if ($part -gt 65534) { throw 'Each numeric version part must be at most 65534.' }
}
$semver = "$major.$minor.$patch" + $(if ($pre) { "-$pre" } else { '' })
[pscustomobject]@{ SemVer = $semver; FileVersion = "$major.$minor.$patch.$revision"; AssemblyVersion = "$major.$minor.0.0" } |
    ConvertTo-Json -Compress
