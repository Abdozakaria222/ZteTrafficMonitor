@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Build.bat
rem  Restores packages, builds the whole solution (Release) and runs the tests.
rem  Requires the .NET 10 SDK (or newer): https://dotnet.microsoft.com/download/dotnet/10.0
rem ===========================================================================
setlocal EnableExtensions
cd /d "%~dp0"

call :check_sdk || goto :fail

echo.
echo [1/3] Restoring packages...
dotnet restore ZteTrafficMonitor.sln || goto :fail

echo.
echo [2/3] Building (Release)...
dotnet build ZteTrafficMonitor.sln -c Release --no-restore || goto :fail

echo.
echo [3/3] Running tests (simulated test environment, no router needed)...
dotnet test tests\ZteTrafficMonitor.Tests\ZteTrafficMonitor.Tests.csproj -c Release --no-build --logger "console;verbosity=normal" || goto :fail

echo.
echo Build and tests succeeded.
echo Next: Publish.bat creates the standalone release, Run.bat starts the app.
if "%~1"=="" pause
exit /b 0

:check_sdk
where dotnet >nul 2>&1
if errorlevel 1 (
    echo The .NET SDK was not found.
    echo Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run Build.bat again.
    exit /b 1
)
set "SDK_OK="
for /f "tokens=1 delims=." %%v in ('dotnet --list-sdks') do (
    if %%v GEQ 10 set "SDK_OK=1"
)
if not defined SDK_OK (
    echo A .NET SDK version 10 or newer is required. Installed SDKs:
    dotnet --list-sdks
    echo Download: https://dotnet.microsoft.com/download/dotnet/10.0
    exit /b 1
)
exit /b 0

:fail
echo.
echo BUILD FAILED - see the messages above.
if "%~1"=="" pause
exit /b 1
