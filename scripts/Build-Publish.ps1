param(
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet build OsuDualSync.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet test OsuDualSync.sln -c Release --no-build --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $publishDir = Join-Path $root 'publish'
    $releaseDir = Join-Path $root 'release'
    $stageDir = Join-Path $env:TEMP "OsuDualSync_SingleFileStage_$([guid]::NewGuid().ToString('N'))"

    if (Test-Path $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $publishDir, $releaseDir | Out-Null

    # 1. Clean portable publish/ folder (framework-dependent, win-x64, no PDBs)
    dotnet publish src\OsuDualSync.Gui\OsuDualSync.Gui.csproj `
        -c Release -r win-x64 `
        --no-self-contained `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $zipPath = Join-Path $releaseDir 'OsuDualSync-win-x64.zip'
    if (Test-Path $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

    # 2. Single-file executable (lean ~5 MB by default; pass -SelfContained for standalone ~68 MB)
    try {
        $scFlag = if ($SelfContained) { 'true' } else { 'false' }
        $compressFlag = if ($SelfContained) { 'true' } else { 'false' }

        dotnet publish src\OsuDualSync.Gui\OsuDualSync.Gui.csproj `
            -c Release -r win-x64 `
            --self-contained $scFlag `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=$compressFlag `
            -p:DebugType=None `
            -p:DebugSymbols=false `
            -o $stageDir --nologo
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $builtExe = Join-Path $stageDir 'OsuDualSyncLauncher.exe'
        $exeName = if ($SelfContained) { 'OsuDualSync-win-x64-standalone.exe' } else { 'OsuDualSync.exe' }
        $finalExe = Join-Path $releaseDir $exeName
        Copy-Item -LiteralPath $builtExe -Destination $finalExe -Force
    }
    finally {
        if (Test-Path $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
    }

    Write-Host "`n發佈完成：" -ForegroundColor Green
    Get-ChildItem $releaseDir -File | ForEach-Object {
        $mb = [math]::Round($_.Length / 1MB, 2)
        Write-Host "  $($_.FullName) ($mb MB)" -ForegroundColor Cyan
    }
    Write-Host "  乾淨目錄：$publishDir" -ForegroundColor Gray
}
finally {
    Pop-Location
}
