$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet test OsuDualSync.sln -c Release --nologo
    dotnet publish src\OsuDualSync\OsuDualSync.csproj -c Release -r win-x64 --no-self-contained -o publish --nologo
    Write-Host "`n發佈完成：$root\publish\OsuDualSync.exe" -ForegroundColor Green
}
finally {
    Pop-Location
}
