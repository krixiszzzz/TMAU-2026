[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/full-demo'), [switch]$Offline)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $repository 'tools/InstallerBuilder.DemoPack/InstallerBuilder.DemoPack.csproj'
if (!(Test-Path -LiteralPath $project)) { throw 'Run this script from a source checkout of InstallerBuilder.' }
$build = Join-Path $repository 'artifacts/full-demo-tool-build'
$toolArguments = @($repository, [IO.Path]::GetFullPath($OutputDirectory))
if ($Offline) { $toolArguments += '--offline' }
& dotnet run --project $project --configuration Release --artifacts-path $build -- @toolArguments
if ($LASTEXITCODE -ne 0) { throw "Demo installer build failed ($LASTEXITCODE)." }
