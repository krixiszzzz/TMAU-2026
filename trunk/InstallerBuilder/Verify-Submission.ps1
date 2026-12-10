[CmdletBinding()]
param([string]$BundleDirectory)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($BundleDirectory)) { $BundleDirectory = $PSScriptRoot }
$root = [IO.Path]::GetFullPath($BundleDirectory).TrimEnd('\','/')
$prefix = $root + [IO.Path]::DirectorySeparatorChar
$count = 0
foreach ($line in Get-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt') -Encoding UTF8) {
    if (!$line.Trim()) { continue }
    if ($line -notmatch '^(?<hash>[A-Fa-f0-9]{64})  (?<path>.+)$') { throw "Invalid checksum entry: $line" }
    $expected = $Matches.hash
    $path = [IO.Path]::GetFullPath((Join-Path $root $Matches.path))
    if (!$path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Checksum path escapes the bundle directory.' }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $expected) { throw "SHA-256 mismatch: $path" }
    $count++
}
if (!$count) { throw 'Empty checksum list.' }
Write-Output "Verified $count files. All SHA-256 checks passed."
