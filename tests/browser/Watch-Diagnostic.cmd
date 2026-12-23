@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..\..") do set "ROOT=%%~fI"
set "RELAY_DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
set "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1"
set "PYTHON_DOTENV_DISABLED=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
if not exist "%ROOT%\.venv\Scripts\python.exe" goto fail
if not exist "%RELAY_DOTNET%" goto fail
if /i "%~1"=="--preflight" goto preflight
if not "%~1"=="" if /i not "%~1"=="--check" exit /b 2
echo WATCH RELAY / Chrome video check. Keep the new window in front.
echo No sign-in required. Runs a temporary room and a plain YouTube player.
"%ROOT%\.venv\Scripts\python.exe" -B "%~dp0watch_diagnostic.py" --output "%~dp0diagnostics"
if errorlevel 1 goto fail
echo Results saved under diagnostics. Share only watch-diagnostic.json.
if /i not "%~1"=="--check" pause
exit /b 0
:preflight
"%ROOT%\.venv\Scripts\python.exe" -B "%~dp0watch_diagnostic.py" --preflight
if errorlevel 1 goto fail
exit /b 0
:fail
echo Check Chrome, system SDK 11.0.101 per watch-server\global.json, .NET 10 runtime, Python venv and local NuGet packages.
if /i "%~1"=="--preflight" exit /b 1
echo Live diagnosis also requires internet and ports 39851-39853.
if /i not "%~1"=="--check" pause
exit /b 1
