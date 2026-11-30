@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - Uninstall.bat  (run as administrator)
rem  Removes the service and the program files. The monitoring history is KEPT
rem  unless you answer Y below (or pass --purge).
rem ===========================================================================
setlocal EnableExtensions

net session >nul 2>&1
if errorlevel 1 (
    echo Administrator permission is required. Requesting it now...
    if "%~1"=="" (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    ) else (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%~1' -Verb RunAs"
    )
    exit /b 0
)

set "SERVICE=ZteTrafficMonitor"
set "INSTALLDIR=%ProgramFiles%\ZteTrafficMonitor"
set "DATADIR=%ProgramData%\ZteTrafficMonitor"

rem This script deletes its own folder, so it continues from a temporary copy.
if /i "%~dp0"=="%INSTALLDIR%\" (
    copy /y "%~f0" "%TEMP%\ZteTrafficMonitor-uninstall.bat" >nul
    "%TEMP%\ZteTrafficMonitor-uninstall.bat" %*
)

echo Removing ZTE Traffic Monitor...

sc.exe query "%SERVICE%" >nul 2>&1
if not errorlevel 1 (
    sc.exe stop "%SERVICE%" >nul 2>&1
    call :wait_stopped
    sc.exe delete "%SERVICE%" >nul
    echo Service removed.
)

taskkill /im ZteTrafficMonitor.exe /f >nul 2>&1
netsh advfirewall firewall delete rule name="ZTE Traffic Monitor (UPnP discovery)" >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v ZteTrafficMonitorTray /f >nul 2>&1
del /q "%ProgramData%\Microsoft\Windows\Start Menu\Programs\ZTE Traffic Monitor.lnk" >nul 2>&1

if exist "%INSTALLDIR%" (
    rmdir /s /q "%INSTALLDIR%"
    echo Program files removed.
)

set "PURGE="
if /i "%~1"=="--purge" set "PURGE=1"
if not defined PURGE (
    echo.
    echo Your monitoring history, settings, backups and the saved router password are in:
    echo   %DATADIR%
    choice /c NY /n /t 60 /d N /m "Delete them as well? This cannot be undone. [N/Y] "
    if errorlevel 2 set "PURGE=1"
)
if defined PURGE (
    rmdir /s /q "%DATADIR%" 2>nul
    rmdir /s /q "%LOCALAPPDATA%\ZteTrafficMonitor" 2>nul
    echo History, settings and saved credentials deleted.
) else (
    echo History kept. A future installation continues with it.
)

echo.
echo Uninstall complete.
pause
exit /b 0

:wait_stopped
for /l %%i in (1,1,20) do (
    sc.exe query "%SERVICE%" | find /i "STOPPED" >nul && exit /b 0
    timeout /t 1 /nobreak >nul
)
exit /b 0
