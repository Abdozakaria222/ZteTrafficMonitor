@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Install.bat  (run as administrator)
rem  - copies the application to "%ProgramFiles%\ZteTrafficMonitor"
rem  - creates the data folder "%ProgramData%\ZteTrafficMonitor" (history is kept on upgrades)
rem  - registers and starts the background Windows service "ZteTrafficMonitor"
rem  The router is never modified. The service only reads status pages and counters.
rem ===========================================================================
setlocal EnableExtensions

net session >nul 2>&1
if errorlevel 1 (
    echo Administrator permission is required. Requesting it now...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)

set "SERVICE=ZteTrafficMonitor"
set "INSTALLDIR=%ProgramFiles%\ZteTrafficMonitor"
set "DATADIR=%ProgramData%\ZteTrafficMonitor"
set "SRC="
if exist "%~dp0app\ZteTrafficMonitor.Service.exe" set "SRC=%~dp0app"
if not defined SRC if exist "%~dp0release\ZteTrafficMonitor-win-x64\app\ZteTrafficMonitor.Service.exe" set "SRC=%~dp0release\ZteTrafficMonitor-win-x64\app"
if not defined SRC (
    echo The application files were not found next to this script.
    echo In the source repository run Publish.bat first, or use Install.bat from the extracted release zip.
    goto :fail
)
set "PKGVER=unknown"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "$v=(Get-Item -LiteralPath '%SRC%\ZteTrafficMonitor.exe').VersionInfo.ProductVersion; $v.Substring(0, [Math]::Min($v.Length, $v.IndexOf('+') + 8))"`) do set "PKGVER=%%v"
echo Version:         %PKGVER%
echo Installing from: %SRC%
echo Installing to:   %INSTALLDIR%
echo Data folder:     %DATADIR%
echo.

rem ---- close the dashboard (wherever it was started from) and stop the service, so that
rem      every file can be replaced. The dashboard goes first: its connection to the service
rem      can delay the service's stop.
tasklist /fi "imagename eq ZteTrafficMonitor.exe" 2>nul | find /i "ZteTrafficMonitor.exe" >nul
if not errorlevel 1 (
    echo Closing the dashboard...
    taskkill /im ZteTrafficMonitor.exe >nul 2>&1
    timeout /t 3 /nobreak >nul
    taskkill /im ZteTrafficMonitor.exe /f >nul 2>&1
)
sc.exe query "%SERVICE%" >nul 2>&1
if not errorlevel 1 (
    echo Stopping the running service...
    sc.exe stop "%SERVICE%" >nul 2>&1
    call :wait_stopped
)
tasklist /fi "imagename eq ZteTrafficMonitor.Service.exe" 2>nul | find /i "ZteTrafficMonitor.Service.exe" >nul
if not errorlevel 1 (
    echo The service did not stop in time; ending it so it can be replaced...
    taskkill /im ZteTrafficMonitor.Service.exe /f >nul 2>&1
    timeout /t 2 /nobreak >nul
)

rem ---- safety copy of the existing history before the upgrade (never deleted automatically)
set "STAMP=upgrade"
for /f "usebackq delims=" %%t in (`powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"`) do set "STAMP=%%t"
if exist "%DATADIR%\data\traffic.db" call :backup_history

rem ---- program files
robocopy "%SRC%" "%INSTALLDIR%" /MIR /R:5 /W:2 /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (
    echo Copying the program files failed - a file is probably still in use.
    echo Close ZTE Traffic Monitor everywhere, then run Install.bat again.
    goto :fail
)

rem ---- make sure the NEW program is in place (a file still in use would keep the old one)
set "NEWVER=?"
set "INSTVER=?"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "(Get-Item -LiteralPath '%SRC%\ZteTrafficMonitor.Service.exe').VersionInfo.ProductVersion"`) do set "NEWVER=%%v"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "(Get-Item -LiteralPath '%INSTALLDIR%\ZteTrafficMonitor.Service.exe').VersionInfo.ProductVersion"`) do set "INSTVER=%%v"
if not "%NEWVER%"=="%INSTVER%" (
    echo The monitoring service was NOT updated: installed %INSTVER%, this package %NEWVER%.
    echo Close ZTE Traffic Monitor everywhere, then run Install.bat again.
    goto :fail
)
for %%F in (Uninstall.bat Run.bat Diagnose.bat README.md SECURITY.md LICENSE) do (
    if exist "%~dp0%%F" copy /y "%~dp0%%F" "%INSTALLDIR%\" >nul
)
if exist "%~dp0docs" xcopy /e /i /q /y "%~dp0docs" "%INSTALLDIR%\docs" >nul

rem ---- data folders (kept forever, also on uninstall unless you choose to delete them)
for %%D in (data backups logs reports diagnostics secrets) do (
    if not exist "%DATADIR%\%%D" mkdir "%DATADIR%\%%D"
)

rem ---- register or update the Windows service (LocalService account, own service SID)
sc.exe query "%SERVICE%" >nul 2>&1
if errorlevel 1 (
    sc.exe create "%SERVICE%" binPath= "\"%INSTALLDIR%\ZteTrafficMonitor.Service.exe\"" start= delayed-auto obj= "NT AUTHORITY\LocalService" password= "" DisplayName= "ZTE Traffic Monitor (Internet Usage Accounting)" >nul || goto :fail
) else (
    sc.exe config "%SERVICE%" binPath= "\"%INSTALLDIR%\ZteTrafficMonitor.Service.exe\"" start= delayed-auto obj= "NT AUTHORITY\LocalService" password= "" >nul || goto :fail
)
sc.exe description "%SERVICE%" "Reads the router's traffic counters (read-only) and accounts monthly internet usage. Keeps running while the dashboard is closed." >nul
sc.exe sidtype "%SERVICE%" unrestricted >nul
sc.exe failure "%SERVICE%" reset= 86400 actions= restart/60000/restart/60000/restart/300000 >nul
sc.exe failureflag "%SERVICE%" 1 >nul

rem ---- permissions
rem  secrets first: only SYSTEM, Administrators and this service may open it (the router password,
rem  DPAPI-encrypted). The permissions are set on the folder only; the files inside inherit them.
rem  Earlier versions of this script could leave the saved password file with permissions that
rem  nobody could read, so ownership and permissions of the files are repaired here.
takeown /f "%DATADIR%\secrets" /a /r >nul 2>&1
icacls "%DATADIR%\secrets" /reset /C /Q >nul 2>&1
icacls "%DATADIR%\secrets" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "NT SERVICE\%SERVICE%:(OI)(CI)F" /C /Q >nul
if errorlevel 1 (
    echo Warning: could not restrict the permissions of the secrets folder.
)
icacls "%DATADIR%\secrets\*" /reset /C /Q >nul 2>&1
rem  data: the service and local users (the dashboard reads the history and saves settings).
rem  The secrets folder keeps its own permissions (it does not inherit these).
icacls "%DATADIR%" /grant "*S-1-5-32-545:(OI)(CI)M" "NT SERVICE\%SERVICE%:(OI)(CI)M" /C /Q >nul
for %%D in (data backups logs reports diagnostics) do (
    icacls "%DATADIR%\%%D" /grant "*S-1-5-32-545:(OI)(CI)M" "NT SERVICE\%SERVICE%:(OI)(CI)M" /T /C /Q >nul 2>&1
)

rem ---- Windows Firewall: let UPnP discovery replies from the local network reach the app
netsh advfirewall firewall delete rule name="ZTE Traffic Monitor (UPnP discovery)" >nul 2>&1
for %%E in (ZteTrafficMonitor.Service.exe ZteTrafficMonitor.exe ZteDiag.exe) do (
    netsh advfirewall firewall add rule name="ZTE Traffic Monitor (UPnP discovery)" dir=in action=allow protocol=UDP remoteip=LocalSubnet program="%INSTALLDIR%\%%E" >nul 2>&1
)

rem ---- Start menu shortcut
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('CommonPrograms')+'\ZTE Traffic Monitor.lnk'); $s.TargetPath='%INSTALLDIR%\ZteTrafficMonitor.exe'; $s.WorkingDirectory='%INSTALLDIR%'; $s.IconLocation='%INSTALLDIR%\ZteTrafficMonitor.exe,0'; $s.Description='Internet usage monitor for the ZTE H188A router'; $s.Save()" >nul 2>&1

rem ---- start
sc.exe start "%SERVICE%" >nul 2>&1
timeout /t 2 /nobreak >nul
sc.exe query "%SERVICE%" | find /i "RUNNING" >nul
if errorlevel 1 (
    echo Warning: the service did not report RUNNING yet. Check "%DATADIR%\logs".
) else (
    echo The monitoring service is running ^(version %PKGVER%^).
)

echo.
echo Installation complete.
echo Next steps:
echo   1. Open "ZTE Traffic Monitor" from the Start menu.
echo   2. Router Configuration: enter the router password and press Save.
echo   3. Run the compatibility diagnostic - it decides which data the router really provides.
echo.
rem explorer.exe starts the dashboard as the normal (non-elevated) user
explorer.exe "%INSTALLDIR%\ZteTrafficMonitor.exe"
pause
exit /b 0

:backup_history
if not exist "%DATADIR%\backups" mkdir "%DATADIR%\backups"
copy /y "%DATADIR%\data\traffic.db" "%DATADIR%\backups\pre-upgrade-%STAMP%.db" >nul
if exist "%DATADIR%\data\traffic.db-wal" copy /y "%DATADIR%\data\traffic.db-wal" "%DATADIR%\backups\pre-upgrade-%STAMP%.db-wal" >nul
echo Existing history backed up to backups\pre-upgrade-%STAMP%.db
exit /b 0

:wait_stopped
for /l %%i in (1,1,60) do (
    sc.exe query "%SERVICE%" | find /i "STOPPED" >nul && exit /b 0
    timeout /t 1 /nobreak >nul
)
exit /b 0

:fail
echo.
echo INSTALLATION FAILED - see the messages above.
pause
exit /b 1
