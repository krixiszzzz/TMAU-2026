#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repository ('artifacts/submission-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output. Choose a new directory." }
$work = Join-Path $repository ('artifacts/submission-work-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($output)
[void][IO.Directory]::CreateDirectory($work)
$log = Join-Path $output 'build.log'
function Invoke-Dotnet([string[]]$Arguments) {
    & $Dotnet @Arguments 2>&1 | Tee-Object -FilePath $log -Append | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE): $($Arguments -join ' ')" }
}
$oldDotnet = $env:INSTALLERBUILDER_DOTNET
$oldRoot = $env:DOTNET_ROOT
$oldRootX64 = $env:DOTNET_ROOT_X64
Push-Location $repository
try {
    $resolvedDotnet = (Get-Command $Dotnet -ErrorAction Stop).Source
    $env:INSTALLERBUILDER_DOTNET = $resolvedDotnet
    $env:DOTNET_ROOT = Split-Path $resolvedDotnet
    $env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
    Invoke-Dotnet -Arguments @('--version')
    Invoke-Dotnet -Arguments @('build', 'InstallerBuilder.sln', '-c', 'Release', '--artifacts-path', "$work/build")
    Invoke-Dotnet -Arguments @('run', '--project', 'tests/InstallerBuilder.Checks/InstallerBuilder.Checks.csproj', '-c', 'Release', '--artifacts-path', "$work/checks")
    $checks = Get-Content -LiteralPath $log -Raw
    if (!$checks.Contains('All checks passed.')) { throw 'Checks did not report success.' }
    $passCount = ([regex]::Matches($checks, '(?m)^PASS:')).Count
    Invoke-Dotnet -Arguments @('run', '--project', 'tools/InstallerBuilder.DemoPack/InstallerBuilder.DemoPack.csproj', '-c', 'Release', '--artifacts-path', "$work/tool", '--', $repository, "$work/demo")
    [IO.Directory]::CreateDirectory("$output/Installer") | Out-Null
    Copy-Item -LiteralPath "$work/demo/Setup.exe", "$work/demo/Setup.exe.sha256" -Destination "$output/Installer"
    $publish = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false')
    Invoke-Dotnet -Arguments (@('publish', 'src/InstallerBuilder.App/InstallerBuilder.App.csproj') + $publish + @('--artifacts-path', "$work/app", '-o', "$output/Builder"))
    # DemoProjectService opens these files by path. Native EXE/DLL payload must
    # remain beside the app rather than being absorbed into the single-file host.
    $demoRoot = Join-Path $repository 'examples/full-demo'
    foreach ($asset in Get-ChildItem -LiteralPath $demoRoot -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($demoRoot, $asset.FullName)
        $published = Join-Path "$output/Builder/DemoAssets/FullDemo" $relative
        if (!(Test-Path -LiteralPath $published) -or
            (Get-FileHash -LiteralPath $published).Hash -ne (Get-FileHash -LiteralPath $asset.FullName).Hash) {
            throw "Published demo asset is missing or stale: $relative"
        }
    }
    Write-Output 'Published demo assets match the source, including native EXE/DLL.'
    Invoke-Dotnet -Arguments (@('publish', 'src/InstallerBuilder.SetupStub/InstallerBuilder.SetupStub.csproj') + $publish + @('--artifacts-path', "$work/stub", '-o', "$output/Builder/SetupStub"))
    Copy-Item -LiteralPath (Join-Path $repository 'examples/full-demo') -Destination "$output/Demo" -Recurse
    & "$output/Demo/New-Session.ps1" -OutputFile "$output/Demo/full-demo.installer.json"
    # A session generated in the build directory contains absolute paths. Generate
    # it again on the receiving PC after unpacking; do not ship stale build paths.
    Remove-Item -LiteralPath "$output/Demo/full-demo.installer.json"
    [IO.Directory]::CreateDirectory("$output/Documentation") | Out-Null
    foreach ($file in @('README.md','CONTRIBUTING.md','SPECIFICATION.md','TEAM_START.txt')) { Copy-Item -LiteralPath (Join-Path $repository $file) -Destination "$output/Documentation" }
    Copy-Item -LiteralPath (Join-Path $repository 'docs') -Destination "$output/Documentation/docs" -Recurse
    Copy-Item -LiteralPath (Join-Path $repository 'docs/SUBMISSION.md') -Destination "$output/README.md"
    Copy-Item -LiteralPath (Join-Path $repository 'scripts/Verify-Submission.ps1') -Destination "$output/Verify-Submission.ps1"
    $sourceZip = "$output/Source.zip"
    & git archive --format=zip "--output=$sourceZip" HEAD
    if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
    $dirty = @(& git status --porcelain --untracked-files=normal)
    if ($dirty.Count) { throw 'Commit source changes before packaging: Source.zip must match the build.' }
    $commit = (& git rev-parse HEAD).Trim()
    $sdk = (& $Dotnet --version).Trim()
    $runtime = ([xml](Get-Content src/InstallerBuilder.SetupStub/InstallerBuilder.SetupStub.csproj -Raw)).Project.PropertyGroup.RuntimeFrameworkVersion
    [ordered]@{ commit=$commit; sdk=$sdk; runtime=[string]$runtime; platform='win-x64'; automatedChecks=$passCount; buildTimeUtc=[DateTime]::UtcNow.ToString('o'); systemAcceptance='See Documentation/SPECIFICATION.md: Maxim reported VM acceptance on the previous .NET 9 build. This new .NET 10 artifact requires a new VM acceptance run.' } | ConvertTo-Json | Set-Content -LiteralPath "$output/BUILD-INFO.json" -Encoding utf8
    @'
@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Demo\New-Session.ps1" -OutputFile "%~dp0Demo\full-demo.installer.json"
if errorlevel 1 exit /b 1
start "" "%~dp0Builder\InstallerBuilder.App.exe"
'@ | Set-Content -LiteralPath "$output/Open-Demo.cmd" -Encoding ascii
    $files = Get-ChildItem -LiteralPath $output -File -Recurse | Sort-Object FullName
    $sums = foreach ($file in $files) { (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetRelativePath($output, $file.FullName).Replace('\','/') }
    $sums | Set-Content -LiteralPath "$output/SHA256SUMS.txt" -Encoding utf8
    & "$output/Verify-Submission.ps1"
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$output/Verify-Submission.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'Windows PowerShell checksum verification failed.' }
    Compress-Archive -LiteralPath $output -DestinationPath "$output.zip" -CompressionLevel Optimal
    (Get-FileHash -LiteralPath "$output.zip" -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetFileName("$output.zip") | Set-Content -LiteralPath "$output.zip.sha256" -Encoding ascii
    Write-Output "Submission ready: $output.zip ($passCount checks)"
}
finally {
    Pop-Location
    $env:INSTALLERBUILDER_DOTNET = $oldDotnet
    $env:DOTNET_ROOT = $oldRoot
    $env:DOTNET_ROOT_X64 = $oldRootX64
}
