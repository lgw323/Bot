@echo off
setlocal
set "ROOT=%USERPROFILE%\Desktop\my_project\DiscordBot"
set "RELAY_DOTNET=%USERPROFILE%\Desktop\my_project\my_money\.tools\dotnet\dotnet.exe"
if not exist "%RELAY_DOTNET%" set "RELAY_DOTNET=dotnet"
set "PYTHON_DOTENV_DISABLED=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
echo WATCH RELAY / Chrome video check. Keep the new window in front.
echo No sign-in required. Runs a temporary room and a plain YouTube player.
"%ROOT%\.venv\Scripts\python.exe" -B "%ROOT%\tests\browser\watch_diagnostic.py" --output "%~dp0diagnostics"
if errorlevel 1 goto fail
echo Results saved under diagnostics. Share only watch-diagnostic.json.
if /i not "%~1"=="--check" pause
exit /b 0
:fail
echo Check Chrome, the local .NET 10 SDK, Python venv, internet and ports 39851-39853.
if /i not "%~1"=="--check" pause
exit /b 1
