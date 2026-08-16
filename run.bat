@echo off
rem Build the latest Debug binaries, then start the newest QQPlayer.App.exe.
setlocal
cd /d "%~dp0"

taskkill /f /im QQPlayer.App.exe >nul 2>&1

echo Building...
dotnet build QQPlayer.sln -c Debug --nologo
if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
)

set "EXE="
for /f "delims=" %%F in ('
    powershell -NoProfile -Command ^
      "$files = Get-ChildItem -Path 'QQPlayer.App\bin' -Recurse -Filter QQPlayer.App.exe -ErrorAction SilentlyContinue; if ($files) { $files | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName }"
') do set "EXE=%%F"

if "%EXE%"=="" (
    echo QQPlayer.App.exe not found after build.
    pause
    exit /b 1
)

echo Starting %EXE%
start "" "%EXE%"
endlocal
