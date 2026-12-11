@echo off
setlocal
chcp 65001 >nul
set "EXE=%~dp0..\release\OsuDualSync.exe"
if not exist "%EXE%" (
    echo [提示] 尚未建置單一執行檔，正在自動編譯...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Publish.ps1"
    if errorlevel 1 pause & exit /b 1
)
"%EXE%" --launch stable %*
if errorlevel 1 pause
