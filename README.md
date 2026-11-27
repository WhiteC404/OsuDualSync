# OsuDualSync

`osu!stable` 與 `osu!lazer` 雙向同步啟動器（Windows / NTFS），提供無黑框深色 WPF 圖形介面、原版圖示桌面捷徑與完整 CLI 工具，以安全不破壞資料庫與極致省空間為核心設計。

## 功能與同步原則

| 同步項目 | 方向 | 實作方式 | 安全性與空間說明 |
| :--- | :--- | :--- | :--- |
| **譜面** | Lazer → Stable | 支援兩種可切換模式：<br>1. **NTFS Hardlink（預設）**：從 Lazer `files/` 硬連結還原至 `Songs/`<br>2. **`.osz` 自動匯入**：匯出無壓縮 `.osz` 至 `Songs/` | **硬連結**：同槽零額外空間，新圖進選歌畫面按一次 `F5`。<br>**`.osz` 模式**：Stable 自動靜默匯入，不跳橘框且免按 `F5`，僅為新同步圖多佔空間。 |
| **譜面** | Stable → Lazer | 將 Lazer 缺少的圖打包為無壓縮 `.osz`，透過 CLI 分批交給 `osu!lazer` 匯入 | 由官方本體寫入資料庫，不直接改動譜面表 |
| **本機成績** | Stable → Lazer | 對照 `scores.db` 與 `Data\r\*.osr`，排除已存在紀錄與非本機成績重播後交給 `osu!lazer` 匯入 | 僅匯入對應譜面已存在於 Lazer 的重播，避免孤兒匯入失敗 |
| **收藏夾** | 雙向聯集合併 | 合併寫入 Stable `collection.db`，並以 Realm 動態 API（保留原 Schema Version）寫入 Lazer `BeatmapCollection` | 寫入前強制檢查 osu! 已關閉、Schema 欄位一致，並自動建立時間戳備份 |

## 專案結構

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/            # 核心引擎與 CLI 工具 (.NET 6 + Realm 20.1.0)
├─ src/OsuDualSync.Gui/        # 深色 WPF 圖形啟動器與精簡進度視窗 (.NET 6 Windows)
├─ tests/OsuDualSync.Tests/    # xUnit 單元測試
├─ docs/sync-spec.md           # 同步演算法與資料庫格式技術規格
├─ scripts/
│  ├─ Build-Publish.ps1        # 執行測試並同時發佈 GUI 與 CLI 至 publish/
│  ├─ Install-Shortcuts.ps1    # 在桌面建立帶原版圖示的 3 個無黑框捷徑
│  ├─ DryRun.bat               # CLI 唯讀差異預覽
│  ├─ Launch-Stable.bat        # CLI 同步並啟動 osu!stable
│  └─ Launch-Lazer.bat         # CLI 同步並啟動 osu!lazer
└─ publish/                    # 建置產物（git ignored）
```

## 快速開始

### 1. 建置與建立桌面捷徑（推薦）

```powershell
# 編譯、跑單元測試並發佈 OsuDualSyncLauncher.exe 與 OsuDualSync.exe
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1

# 於桌面建立「OsuDualSync」、「osu!stable (同步啟動)」、「osu!lazer (同步啟動)」原版圖示捷徑
powershell -ExecutionPolicy Bypass -File .\scripts\Install-Shortcuts.ps1
```

### 2. 圖形介面啟動器（無黑框）

* **雙擊桌面 `OsuDualSync`**：開啟深色主介面，自動掃描差異、切換 **NTFS 硬連結 / `.osz` 自動匯入**、調整同步開關或一鍵啟動遊戲。
* **雙擊桌面 `osu!stable (同步啟動)` / `osu!lazer (同步啟動)`**：使用原版 osu! 圖示，顯示精簡深色同步進度卡片，同步完成後自動開啟遊戲並關閉視窗。

### 3. CLI 命令列用法

```powershell
# 乾跑預覽差異（不修改任何檔案）
.\publish\OsuDualSync.exe --dry-run

# 在暫存副本上驗證 client.realm 收藏夾寫入與 Schema Version 完整性
.\publish\OsuDualSync.exe --test-realm-write-copy

# 同步並啟動 osu!stable / osu!lazer
.\publish\OsuDualSync.exe --launch stable
.\publish\OsuDualSync.exe --launch lazer
```

## 安全機制

1. **程序鎖定保護**：執行任何寫入前會檢查 `osu!` 程序是否關閉。
2. **自動備份與輪替**：修改 `collection.db` 或 `client.realm` 前會自動備份至 `BackupDir`（預設保留最新 5 份）。
3. **動態路徑偵測**：啟動時會自動讀取 `%APPDATA%\osu\storage.ini`，日後若再次搬移 Lazer 資料夾也不會失效。
4. **Schema 欄位預檢**：寫入 `BeatmapCollection` 前會先驗證欄位結構，避免未來 Lazer 更新造成不相容。
