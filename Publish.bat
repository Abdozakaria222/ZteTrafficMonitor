@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Publish.bat
rem  Creates the standalone (self-contained) Windows x64 release:
rem    release\ZteTrafficMonitor-win-x64\        ready-to-run folder
rem    release\ZteTrafficMonitor-<version>-win-x64.zip
rem  The target PC does NOT need .NET installed.
rem  Usage: Publish.bat [--skip-tests]
rem ===========================================================================
setlocal EnableExtensions
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo The .NET SDK was not found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download/dotnet/10.0
    goto :fail
)

set "RID=win-x64"
set "OUT=%~dp0release\ZteTrafficMonitor-win-x64"
set "APP=%OUT%\app"
set "VERSION="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "(Select-Xml -Path 'Directory.Build.props' -XPath '//Version').Node.InnerText"`) do set "VERSION=%%v"
if not defined VERSION set "VERSION=0.0.0"
echo Publishing ZTE Traffic Monitor %VERSION% for %RID%

if /i not "%~1"=="--skip-tests" (
    echo.
    echo Running tests first...
    dotnet test tests\ZteTrafficMonitor.Tests\ZteTrafficMonitor.Tests.csproj -c Release || goto :fail
)

if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%APP%" || goto :fail

for %%P in (Desktop Service Diagnostics) do (
    echo.
    echo Publishing %%P...
    dotnet publish "src\ZteTrafficMonitor.%%P\ZteTrafficMonitor.%%P.csproj" -c Release -r %RID% --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%APP%" || goto :fail
)

echo.
echo Copying scripts and documentation...
for %%F in (Install.bat Uninstall.bat Run.bat Diagnose.bat README.md SECURITY.md LICENSE) do (
    if exist "%%F" copy /y "%%F" "%OUT%\" >nul
)
xcopy /e /i /q /y "docs" "%OUT%\docs" >nul

rem Safety net: a release must never contain databases, credentials or diagnostic dumps.
for /r "%OUT%" %%F in (*.db *.db-wal *.cred *.pfx *.key) do (
    echo Removing private file from the release: %%F
    del /q "%%F"
)

set "ZIP=%~dp0release\ZteTrafficMonitor-%VERSION%-%RID%.zip"
if exist "%ZIP%" del /q "%ZIP%"
powershell -NoProfile -Command "Compress-Archive -Path '%OUT%' -DestinationPath '%ZIP%' -CompressionLevel Optimal" || goto :fail

echo.
echo Release folder: %OUT%
echo Release zip:    %ZIP%
echo On the target PC: extract the zip, right-click Install.bat and choose "Run as administrator".
if "%~1"=="" pause
exit /b 0

:fail
echo.
echo PUBLISH FAILED - see the messages above.
if "%~1"=="" pause
exit /b 1
