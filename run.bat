@echo off
rem Qplayer launcher: prefers Release, then Debug (x64 or plain).
setlocal
cd /d "%~dp0"

rem Kill any stale instance so the freshly built app always starts.
taskkill /f /im QQPlayer.App.exe >nul 2>&1

set "EXE="
if exist "QQPlayer.App\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe" (
    set "EXE=QQPlayer.App\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe"
) else if exist "QQPlayer.App\bin\Release\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe" (
    set "EXE=QQPlayer.App\bin\Release\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe"
) else if exist "QQPlayer.App\bin\x64\Debug\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe" (
    set "EXE=QQPlayer.App\bin\x64\Debug\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe"
) else if exist "QQPlayer.App\bin\Debug\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe" (
    set "EXE=QQPlayer.App\bin\Debug\net8.0-windows10.0.26100.0\win-x64\QQPlayer.App.exe"
)

if "%EXE%"=="" (
    echo QQPlayer.App.exe not found. Build first with:
    echo   dotnet build QQPlayer.sln
    pause
    exit /b 1
)

start "" "%EXE%"
endlocal
