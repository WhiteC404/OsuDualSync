$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$launcherExe = Join-Path $root 'release\OsuDualSync.exe'

if (-not (Test-Path -LiteralPath $launcherExe)) {
    Write-Host "尚未找到 $launcherExe，正在先建置單一執行檔..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'Build-Publish.ps1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if (-not (Test-Path -LiteralPath $launcherExe)) {
        throw "建置完成後仍找不到 $launcherExe，已中止建立捷徑。"
    }
}

$stableExe = Join-Path $env:LOCALAPPDATA 'osu!\osu!.exe'
$lazerExe = Join-Path $env:LOCALAPPDATA 'osulazer\current\osu!.exe'

# Auto-detect osu!stable from Windows protocol handler registry (supports quoted and unquoted paths)
foreach ($regPath in @('HKCU:\Software\Classes\osu\shell\open\command', 'Registry::HKEY_CLASSES_ROOT\osu\shell\open\command')) {
    if (Test-Path -LiteralPath $regPath) {
        $cmd = (Get-ItemProperty -LiteralPath $regPath).'(default)'
        $candidate = $null
        if ($cmd -match '^\s*"([^"]+\.exe)"') {
            $candidate = $matches[1]
        }
        elseif ($cmd -match '^\s*([^"\r\n]+?\.exe)(?:\s|$)') {
            $candidate = $matches[1].Trim()
        }
        if ($candidate -and $candidate -notmatch 'osulazer' -and (Test-Path -LiteralPath $candidate)) {
            $stableExe = $candidate
            break
        }
    }
}

$configPath = Join-Path (Split-Path -Parent $launcherExe) 'config.json'
if (Test-Path -LiteralPath $configPath) {
    try {
        $cfg = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($cfg.StableExe -and (Test-Path -LiteralPath $cfg.StableExe)) { $stableExe = $cfg.StableExe }
        if ($cfg.LazerExe -and (Test-Path -LiteralPath $cfg.LazerExe)) { $lazerExe = $cfg.LazerExe }
    } catch { }
}
if (-not (Test-Path -LiteralPath $lazerExe)) {
    $fallback = Join-Path $env:LOCALAPPDATA 'osulazer\osu!.exe'
    if (Test-Path -LiteralPath $fallback) { $lazerExe = $fallback }
}

$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$workDir = Split-Path -Parent $launcherExe

$shortcuts = @(
    @{
        Path = Join-Path $desktop 'OsuDualSync.lnk'
        Args = ''
        Icon = "$launcherExe,0"
        Desc = 'OsuDualSync - osu!stable 與 osu!lazer 雙向同步啟動器'
    },
    @{
        Path = Join-Path $desktop 'osu!stable (同步啟動).lnk'
        Args = '--launch stable'
        Icon = if (Test-Path -LiteralPath $stableExe) { "$stableExe,0" } else { "$launcherExe,0" }
        Desc = '雙向同步後啟動 osu!stable'
    },
    @{
        Path = Join-Path $desktop 'osu!lazer (同步啟動).lnk'
        Args = '--launch lazer'
        Icon = if (Test-Path -LiteralPath $lazerExe) { "$lazerExe,0" } else { "$launcherExe,0" }
        Desc = '雙向同步後啟動 osu!lazer'
    }
)

$shell = New-Object -ComObject WScript.Shell
try {
    foreach ($s in $shortcuts) {
        $lnk = $null
        try {
            $lnk = $shell.CreateShortcut($s.Path)
            $lnk.TargetPath = $launcherExe
            $lnk.Arguments = $s.Args
            $lnk.WorkingDirectory = $workDir
            $lnk.IconLocation = $s.Icon
            $lnk.Description = $s.Desc
            $lnk.Save()
            Write-Host "已建立捷徑：$($s.Path)" -ForegroundColor Green
        }
        finally {
            if ($null -ne $lnk -and [System.Runtime.InteropServices.Marshal]::IsComObject($lnk)) {
                [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($lnk)
            }
        }
    }
}
finally {
    if ($null -ne $shell -and [System.Runtime.InteropServices.Marshal]::IsComObject($shell)) {
        [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
    }
}
