@echo off
setlocal
rem Opt out before the PowerShell and MSBuild processes exist. Do not change user settings.
set "POWERSHELL_TELEMETRY_OPTOUT=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "MSBUILD_TELEMETRY_OPTOUT=1"
set "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1"
set "MSBUILDDISABLENODEREUSE=1"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0Run.ps1" %*
exit /b %errorlevel%
