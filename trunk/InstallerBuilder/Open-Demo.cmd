@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Demo\New-Session.ps1" -OutputFile "%~dp0Demo\full-demo.installer.json"
if errorlevel 1 exit /b 1
start "" "%~dp0Builder\InstallerBuilder.App.exe"
