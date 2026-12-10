[CmdletBinding()]
param([string]$OutputFile = (Join-Path $PSScriptRoot '../../artifacts/full-demo/full-demo.installer.json'))
$ErrorActionPreference = 'Stop'
$demo = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'session.template.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$demo.sourceDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'payload'))
$demo.appearance.bannerPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'branding/banner.png'))
$demo.appearance.headerImagePath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'branding/logo.png'))
$demo.installation.iconPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'branding/setup.ico'))
foreach ($required in @('Program/DemoApp.exe', 'Program/DemoCom64.dll', 'Program/DemoCom32.dll', 'Program/Fonts/Abel-Regular.ttf')) {
    if (!(Test-Path -LiteralPath (Join-Path $demo.sourceDirectory $required) -PathType Leaf)) { throw "Missing demo file: $required" }
}
$output = [IO.Path]::GetFullPath($OutputFile)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
[IO.File]::WriteAllText($output, ($demo | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
Write-Output "Ready session: $output"
