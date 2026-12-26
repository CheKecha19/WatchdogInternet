@echo off
cd /d "%~dp0"
set DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet restore WatchdogInternet.csproj --configfile NuGet.Config -p:NuGetAudit=false -p:SelfContained=false
if errorlevel 1 goto fail
dotnet publish WatchdogInternet.csproj -c Release --no-restore --self-contained false -p:PublishSingleFile=false -o publish
if errorlevel 1 goto fail
echo Build OK. Run publish\WatchdogInternet.exe
pause
exit /b 0
:fail
echo Build failed. Installed SDKs and runtimes:
dotnet --list-sdks
dotnet --list-runtimes
pause
exit /b 1
