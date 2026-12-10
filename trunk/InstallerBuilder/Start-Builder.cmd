@echo off
setlocal
if exist "%~dp0Tools\dotnet\dotnet.exe" (
  set "INSTALLERBUILDER_DOTNET=%~dp0Tools\dotnet\dotnet.exe"
  set "DOTNET_ROOT=%~dp0Tools\dotnet"
  set "DOTNET_ROOT_X64=%~dp0Tools\dotnet"
)
start "" "%~dp0Builder\InstallerBuilder.App.exe"