@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Diagnose.bat
rem  Runs the read-only Router Compatibility Diagnostic (ZteDiag) against the
rem  router (default 192.168.1.1). It asks for the router password, never stores
rem  it unless you add --save-credentials, and never changes router settings.
rem  Results are written to %ProgramData%\ZteTrafficMonitor\diagnostics.
rem  The "structure-dump" file contains no MAC/IP addresses or passwords and is
rem  the file to share when asking for help with an unsupported firmware.
rem
rem  Examples:
rem    Diagnose.bat
rem    Diagnose.bat --save-profile          also store the verified collection profile
rem    Diagnose.bat --active-test           download ~25 MB to validate counter accuracy
rem    Diagnose.bat --help
rem ===========================================================================
setlocal EnableExtensions
set "DIAG="
if exist "%~dp0ZteDiag.exe" set "DIAG=%~dp0ZteDiag.exe"
if not defined DIAG if exist "%~dp0app\ZteDiag.exe" set "DIAG=%~dp0app\ZteDiag.exe"
if not defined DIAG if exist "%ProgramFiles%\ZteTrafficMonitor\ZteDiag.exe" set "DIAG=%ProgramFiles%\ZteTrafficMonitor\ZteDiag.exe"
if not defined DIAG if exist "%~dp0release\ZteTrafficMonitor-win-x64\app\ZteDiag.exe" set "DIAG=%~dp0release\ZteTrafficMonitor-win-x64\app\ZteDiag.exe"
if defined DIAG goto :run_exe

if not exist "%~dp0src\ZteTrafficMonitor.Diagnostics\ZteTrafficMonitor.Diagnostics.csproj" goto :missing
where dotnet >nul 2>&1
if errorlevel 1 goto :missing
dotnet run --project "%~dp0src\ZteTrafficMonitor.Diagnostics\ZteTrafficMonitor.Diagnostics.csproj" -c Release -- %*
goto :end

:run_exe
"%DIAG%" %*
goto :end

:missing
echo ZteDiag.exe was not found. Install the release or run Build.bat first.

:end
echo.
pause
