param(
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    dotnet build OsuDualSync.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet test OsuDualSync.sln -c Release --no-build --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $releaseDir = Join-Path $root 'release'
    $stageDir = Join-Path $env:TEMP "OsuDualSync_SingleFileStage_$([guid]::NewGuid().ToString('N'))"

    New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

    # Single-file executable (lean ~5 MB by default; pass -SelfContained for standalone ~68 MB)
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
        if (Test-Path -LiteralPath $stageDir) {
            Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host "`n發佈完成：" -ForegroundColor Green
    Get-ChildItem -LiteralPath $releaseDir -File | ForEach-Object {
        $mb = [math]::Round($_.Length / 1MB, 2)
        Write-Host "  $($_.FullName) ($mb MB)" -ForegroundColor Cyan
    }
}
finally {
    Pop-Location
}
