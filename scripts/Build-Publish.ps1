param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet test OsuDualSync.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
    $stageDir = Join-Path $root 'publish\single-file'
    $releaseDir = Join-Path $root 'release'
    if (Test-Path $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

    dotnet publish src\OsuDualSync.Gui\OsuDualSync.Gui.csproj `
        -c Release -r win-x64 `
        --self-contained $selfContained `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $stageDir --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $builtExe = Join-Path $stageDir 'OsuDualSyncLauncher.exe'
    $targetName = if ($FrameworkDependent) { 'OsuDualSync-win-x64-net6.exe' } else { 'OsuDualSync.exe' }
    $finalExe = Join-Path $releaseDir $targetName
    Copy-Item -LiteralPath $builtExe -Destination $finalExe -Force

    $sizeMB = [math]::Round((Get-Item $finalExe).Length / 1MB, 2)
    Write-Host "`n單一執行檔發佈完成：" -ForegroundColor Green
    Write-Host "  檔案：$finalExe ($sizeMB MB)" -ForegroundColor Cyan
    Write-Host "  模式：$(if ($FrameworkDependent) { 'Framework-Dependent (需 .NET 6 Desktop Runtime)' } else { 'Self-Contained (獨立單檔，免裝 .NET，適合 GitHub Releases)' })" -ForegroundColor Gray
}
finally {
    Pop-Location
}
