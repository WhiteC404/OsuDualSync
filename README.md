# OsuDualSync

`osu!stable` 與 `osu!lazer` 雙向同步啟動器（Windows / NTFS），提供**精簡單檔 `OsuDualSync.exe`（約 5 MB）** 與 **便攜壓縮包 `OsuDualSync-win-x64.zip`（約 2 MB）**（全程無黑框），以安全不破壞資料庫與極致省空間為核心設計。

## 特色亮點

* **精簡好發佈（GitHub Releases 開箱即用）**：預設產出僅約 5 MB 的單一 `OsuDualSync.exe` 與約 2 MB 的精簡壓縮包（需 [.NET 6 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/6.0)；另支援 `-SelfContained` 打包免裝 .NET 的獨立單檔），自動透過 Windows 登錄檔與 `%APPDATA%\osu\storage.ini` 偵測 `osu!stable` 與 `osu!lazer` 位置（亦可在介面一鍵手動指定）。
* **深色無黑框 WPF 圖形介面 + 原版圖示桌面捷徑**：一鍵建立桌面 `OsuDualSync`、`osu!stable (同步啟動)`、`osu!lazer (同步啟動)` 三個捷徑；點擊原版圖示捷徑會以精簡浮動進度卡片完成同步並自動進入遊戲。
* **原生高 DPI 清晰渲染**：啟用 `PerMonitorV2` DPI 感知與 ClearType 向量渲染，在 2K/4K 與多螢幕縮放下字體銳利。

## 功能與同步原則

| 同步項目 | 方向 | 實作方式 | 安全性與空間說明 |
| :--- | :--- | :--- | :--- |
| **譜面** | Lazer → Stable | 支援兩種可切換模式：<br>1. **NTFS Hardlink（預設）**：從 Lazer `files/` 硬連結還原至 `Songs/`<br>2. **`.osz` 自動匯入**：匯出無壓縮 `.osz` 至 `Songs/` | **硬連結**：同槽零額外空間，新圖進選歌畫面按一次 `F5`。<br>**`.osz` 模式**：Stable 自動靜默匯入，不跳橘框且免按 `F5`，僅為新同步圖多佔空間。 |
| **譜面** | Stable → Lazer | 將 Lazer 缺少的圖打包為無壓縮 `.osz`，透過 CLI 分批交給 `osu!lazer` 匯入 | 由官方本體寫入資料庫，不直接改動譜面表 |
| **本機成績** | Stable → Lazer | 對照 `scores.db` 與 `Data\r\*.osr`，排除已存在紀錄與非本機成績重播後交給 `osu!lazer` 匯入 | 僅匯入對應譜面已存在於 Lazer 的重播，避免孤兒匯入失敗 |
| **收藏夾** | 雙向聯集合併 | 合併寫入 Stable `collection.db`，並以 Realm 動態 API（保留原 Schema Version）寫入 Lazer `BeatmapCollection` | 寫入前強制檢查 osu! 已關閉、Schema 欄位一致，並自動建立時間戳備份 |

## 使用方式

### 直接下載（推薦）

1. 從 GitHub Releases 下載 `OsuDualSync.exe`，放在任意固定資料夾（程式會在同目錄自動產生 `config.json`）。
2. 雙擊 `OsuDualSync.exe` 開啟主介面，確認自動偵測的路徑與差異摘要。
3. 點擊介面內的 **「建立桌面捷徑（原版圖示）」**，之後日常直接點擊桌面的 **osu!stable (同步啟動)** 或 **osu!lazer (同步啟動)** 即可。

### 單檔亦支援命令列參數

```powershell
# 終端機乾跑預覽差異（不修改任何檔案）
.\OsuDualSync.exe --dry-run

# 在暫存副本上驗證 client.realm 收藏夾寫入與 Schema Version 完整性
.\OsuDualSync.exe --test-realm-write-copy

# 精簡進度視窗：同步並啟動 osu!stable / osu!lazer
.\OsuDualSync.exe --launch stable
.\OsuDualSync.exe --launch lazer
```

## 從原始碼建置與打包單一 `.exe`

需求：`.NET 6 SDK`（Windows x64）。

```powershell
# 1. 執行單元測試、清理 publish/ 並產出精簡單檔 release\OsuDualSync.exe（~5 MB）與 release\OsuDualSync-win-x64.zip（~2 MB）
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1

# （可選）打包免裝 .NET 6 Desktop Runtime 的獨立自包含單檔 release\OsuDualSync-win-x64-standalone.exe（~68 MB）
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1 -SelfContained

# 2. 建立原版圖示桌面捷徑
powershell -ExecutionPolicy Bypass -File .\scripts\Install-Shortcuts.ps1
```

## 專案結構

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/            # 核心同步引擎與純 CLI 專案 (.NET 6 + Realm 20.1.0)
├─ src/OsuDualSync.Gui/        # 統合式深色 WPF 啟動器（打包為單一 OsuDualSync.exe）
├─ tests/OsuDualSync.Tests/    # xUnit 單元測試
├─ docs/sync-spec.md           # 同步演算法與資料庫格式技術規格
├─ scripts/
│  ├─ Build-Publish.ps1        # 跑測試並打包單一 release/OsuDualSync.exe
│  └─ Install-Shortcuts.ps1    # 在桌面建立帶原版圖示的 3 個無黑框捷徑
└─ release/                    # 單檔發佈產物（git ignored）
```

## 安全機制

1. **程序鎖定保護**：執行任何寫入前會檢查 `osu!` 程序是否關閉。
2. **自動備份與輪替**：修改 `collection.db` 或 `client.realm` 前會自動備份至 `BackupDir`（預設保留最新 5 份）。
3. **動態路徑偵測**：自動讀取 Windows `osu://` 登錄檔與 `%APPDATA%\osu\storage.ini`，日後搬移遊戲資料夾也不會失效。
4. **Schema 欄位預檢**：寫入 `BeatmapCollection` 前會先驗證欄位結構，避免未來 Lazer 更新造成不相容。
