[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$demoRoot = $PSScriptRoot
$repoRoot = [IO.Path]::GetFullPath((Join-Path $demoRoot '../..'))
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio C++ desktop tools and Windows SDK to rebuild the native demo.' }
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$visualStudio) { throw 'Visual Studio C++ desktop tools were not found.' }
$toolset = Get-ChildItem -LiteralPath (Join-Path $visualStudio 'VC/Tools/MSVC') -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'Lib') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um/x64/kernel32.lib') } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (!$toolset -or !$sdk) { throw 'MSVC and Windows SDK libraries are required.' }
$work = Join-Path $repoRoot ('artifacts/full-demo-native-' + [guid]::NewGuid().ToString('N'))
$program = Join-Path $demoRoot 'payload/Program'
[void](New-Item -ItemType Directory -Path $work, $program -Force)
$oldExecutablePath = $env:PATH
try {
    foreach ($architecture in @('x64', 'x86')) {
        $compilerDirectory = Join-Path $toolset.FullName "bin/Hostx64/$architecture"
        $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + (Join-Path $sdkRoot "bin/$($sdk.Name)/x64") + [IO.Path]::PathSeparator + $oldExecutablePath
        $includes = @('/I' + (Join-Path $toolset.FullName 'include'))
        foreach ($part in @('ucrt', 'shared', 'um')) { $includes += '/I' + (Join-Path $sdkRoot "Include/$($sdk.Name)/$part") }
        $libraries = @('/LIBPATH:' + (Join-Path $toolset.FullName "lib/$architecture"))
        foreach ($part in @('ucrt', 'um')) { $libraries += '/LIBPATH:' + (Join-Path $sdk.FullName "$part/$architecture") }
        $compiler = Join-Path $compilerDirectory 'cl.exe'
        $common = @('/nologo', '/std:c++17', '/O2', '/MT', '/EHsc', '/W4', '/WX', '/utf-8', '/Brepro', '/DUNICODE', '/D_UNICODE', '/D_WIN32_WINNT=0x0A00') + $includes
        $name = if ($architecture -eq 'x64') { 'DemoCom64' } else { 'DemoCom32' }
        $dll = Join-Path $work "$name.dll"
        & $compiler @common /LD (Join-Path $demoRoot 'native/DemoCom.cpp') "/Fo$(Join-Path $work "$name.obj")" /link @libraries "/DEF:$(Join-Path $demoRoot 'native/DemoCom.def')" "/OUT:$dll" "/IMPLIB:$(Join-Path $work "$name.lib")" /Brepro /WX /INCREMENTAL:NO advapi32.lib ole32.lib uuid.lib
        if ($LASTEXITCODE -ne 0) { throw "$architecture demo DLL build failed ($LASTEXITCODE)." }
        Copy-Item -LiteralPath $dll -Destination (Join-Path $program "$name.dll") -Force
        if ($architecture -eq 'x64') {
            $resource = Join-Path $work 'DemoApp.rc'
            $icon = (Join-Path $demoRoot 'branding/setup.ico').Replace('\', '\\')
            [IO.File]::WriteAllText($resource, "1 ICON `"$icon`"`r`n", [Text.Encoding]::Unicode)
            $compiledResource = Join-Path $work 'DemoApp.res'
            & (Join-Path $sdkRoot "bin/$($sdk.Name)/x64/rc.exe") /nologo "/fo$compiledResource" $resource
            if ($LASTEXITCODE -ne 0) { throw 'Demo icon compilation failed.' }
            $executable = Join-Path $work 'DemoApp.exe'
            & $compiler @common (Join-Path $demoRoot 'native/DemoApp.cpp') "/Fo$(Join-Path $work 'DemoApp.obj')" /link @libraries $compiledResource "/OUT:$executable" /SUBSYSTEM:WINDOWS /MANIFEST:EMBED "/MANIFESTINPUT:$(Join-Path $demoRoot 'native/DemoApp.manifest')" /Brepro /WX /INCREMENTAL:NO user32.lib shell32.lib ole32.lib uuid.lib
            if ($LASTEXITCODE -ne 0) { throw "Demo EXE build failed ($LASTEXITCODE)." }
            Copy-Item -LiteralPath $executable -Destination (Join-Path $program 'DemoApp.exe') -Force
        }
    }
}
finally { $env:PATH = $oldExecutablePath }
Write-Output "Native demo built in $program. No DLL was registered."
