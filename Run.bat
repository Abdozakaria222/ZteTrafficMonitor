@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Run.bat
rem  Starts the dashboard. Options are passed on, e.g.:
rem    Run.bat --simulation   open with SIMULATED data (separate database, red banner)
rem    Run.bat --tray         start only the notification-area icon
rem ===========================================================================
setlocal EnableExtensions
set "EXE="
if exist "%~dp0ZteTrafficMonitor.exe" set "EXE=%~dp0ZteTrafficMonitor.exe"
if not defined EXE if exist "%~dp0app\ZteTrafficMonitor.exe" set "EXE=%~dp0app\ZteTrafficMonitor.exe"
if not defined EXE if exist "%ProgramFiles%\ZteTrafficMonitor\ZteTrafficMonitor.exe" set "EXE=%ProgramFiles%\ZteTrafficMonitor\ZteTrafficMonitor.exe"
if not defined EXE if exist "%~dp0release\ZteTrafficMonitor-win-x64\app\ZteTrafficMonitor.exe" set "EXE=%~dp0release\ZteTrafficMonitor-win-x64\app\ZteTrafficMonitor.exe"
if defined EXE goto :run_exe

rem Not installed and not published: run from source (developer machine).
if not exist "%~dp0src\ZteTrafficMonitor.Desktop\ZteTrafficMonitor.Desktop.csproj" goto :missing
where dotnet >nul 2>&1
if errorlevel 1 goto :missing
echo Starting from source with "dotnet run"...
dotnet run --project "%~dp0src\ZteTrafficMonitor.Desktop\ZteTrafficMonitor.Desktop.csproj" -c Release -- %*
exit /b %errorlevel%

:run_exe
start "" "%EXE%" %*
exit /b 0

:missing
echo ZteTrafficMonitor.exe was not found.
echo Install the release (Install.bat) or build it first (Build.bat / Publish.bat).
pause
exit /b 1
