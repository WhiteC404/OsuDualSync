@echo off
chcp 65001 >nul
set "EXE=%~dp0..\publish\OsuDualSync.exe"
if not exist "%EXE%" (
    echo [提示] 尚未建置發佈檔，正在自動編譯...
    powershell -ExecutionPolicy Bypass -File "%~dp0Build-Publish.ps1"
    if errorlevel 1 pause & exit /b 1
)
"%EXE%" --launch stable
if errorlevel 1 pause
