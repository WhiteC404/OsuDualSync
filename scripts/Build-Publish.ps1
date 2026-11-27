$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet test OsuDualSync.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet publish src\OsuDualSync\OsuDualSync.csproj -c Release -r win-x64 --no-self-contained -o publish --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet publish src\OsuDualSync.Gui\OsuDualSync.Gui.csproj -c Release -r win-x64 --no-self-contained -o publish --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "`n發佈完成：" -ForegroundColor Green
    Write-Host "  GUI 啟動器：$root\publish\OsuDualSyncLauncher.exe" -ForegroundColor Cyan
    Write-Host "  CLI 工具  ：$root\publish\OsuDualSync.exe" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
