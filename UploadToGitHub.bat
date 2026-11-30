@echo off
rem ===========================================================================
rem  ZTE Traffic Monitor - UploadToGitHub.bat
rem  Commits the SOURCE CODE and pushes it to GitHub.
rem  Safety: aborts if any database, credential, key or router diagnostic file
rem  would be uploaded (see .gitignore). Your router password is never part of
rem  the repository - it lives only in %ProgramData% (DPAPI-encrypted).
rem  Usage: UploadToGitHub.bat [repository-url]
rem ===========================================================================
setlocal EnableExtensions
cd /d "%~dp0"

where git >nul 2>&1
if errorlevel 1 (
    echo Git was not found. Install Git for Windows from https://git-scm.com/download/win
    goto :fail
)

if not exist ".git" (
    git init -b main || goto :fail
)

git config user.name >nul 2>&1
if errorlevel 1 (
    echo Git does not know your name yet. Run these two commands once, then start this script again:
    echo   git config --global user.name "Your Name"
    echo   git config --global user.email "you@example.com"
    goto :fail
)

echo Staging source files...
git add -A || goto :fail

rem ---- safety check: nothing private may be committed
set "CHECK=%TEMP%\ztm-staged-%RANDOM%.txt"
git diff --cached --name-only > "%CHECK%"
findstr /i /r /c:"\.db$" /c:"\.db-wal$" /c:"\.db-shm$" /c:"\.sqlite$" /c:"\.cred$" /c:"\.pfx$" /c:"\.p12$" /c:"\.key$" /c:"\.pem$" /c:"^secrets/" /c:"^data/" /c:"^diagnostics/" /c:"structure-dump" /c:"compatibility-report" /c:"raw-responses/" /c:"\.env$" "%CHECK%" > "%CHECK%.bad"
for %%A in ("%CHECK%.bad") do if %%~zA GTR 0 (
    echo.
    echo ABORTED: these private files would have been uploaded:
    type "%CHECK%.bad"
    git reset -q
    del /q "%CHECK%" "%CHECK%.bad" >nul 2>&1
    goto :fail
)
del /q "%CHECK%" "%CHECK%.bad" >nul 2>&1

git diff --cached --quiet
if errorlevel 1 (
    git commit -m "ZTE Traffic Monitor source update" || goto :fail
) else (
    echo Nothing new to commit.
)

git remote get-url origin >nul 2>&1
if not errorlevel 1 goto :push

if not "%~1"=="" (
    git remote add origin "%~1" || goto :fail
    goto :push
)

where gh >nul 2>&1
if not errorlevel 1 (
    echo Creating a PRIVATE GitHub repository with the GitHub CLI...
    set /p "REPO=Repository name [ZteTrafficMonitor]: "
    if not defined REPO set "REPO=ZteTrafficMonitor"
    goto :create_with_gh
)

echo.
echo Create an EMPTY repository on https://github.com/new (no README, no license),
echo then paste its URL here, e.g. https://github.com/your-name/ZteTrafficMonitor.git
set /p "URL=Repository URL: "
if "%URL%"=="" goto :fail
git remote add origin "%URL%" || goto :fail

:push
git branch -M main >nul 2>&1
git push -u origin main || goto :fail
goto :done

:create_with_gh
git branch -M main >nul 2>&1
gh repo create "%REPO%" --private --source . --remote origin --push || goto :fail

:done
echo.
echo Uploaded. Only source code and documentation were pushed.
pause
exit /b 0

:fail
echo.
echo Upload did not complete - see the messages above.
pause
exit /b 1
