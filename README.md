# OsuDualSync

`osu!stable` 與 `osu!lazer` 雙向同步啟動器（Windows / NTFS），以安全不破壞資料庫與極致省空間為核心設計。

## 功能與同步原則

| 同步項目 | 方向 | 實作方式 | 安全性與空間說明 |
| :--- | :--- | :--- | :--- |
| **譜面** | Lazer → Stable | 從 Lazer `files/` 以 **NTFS Hardlink** 還原資料夾至 `Songs/` | 同槽幾乎不佔額外空間；開 Stable 後若未出現新圖按 `F5` 重新整理 |
| **譜面** | Stable → Lazer | 將 Lazer 缺少的圖打包為無壓縮 `.osz`，透過 CLI 分批交給 `osu!lazer` 匯入 | 由官方本體寫入資料庫，不直接改動譜面表 |
| **本機成績** | Stable → Lazer | 對照 `scores.db` 與 `Data\r\*.osr`，排除已存在紀錄與非本機成績重播後交給 `osu!lazer` 匯入 | 僅匯入對應譜面已存在於 Lazer 的重播，避免孤兒匯入失敗 |
| **收藏夾** | 雙向聯集合併 | 合併寫入 Stable `collection.db`，並以 Realm 動態 API（保留原 Schema Version）寫入 Lazer `BeatmapCollection` | 寫入前強制檢查 osu! 已關閉、Schema 欄位一致，並自動建立時間戳備份 |

## 專案結構

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/          # 主程式 (.NET 6 + Realm 20.1.0)
├─ tests/OsuDualSync.Tests/  # xUnit 單元測試
├─ scripts/
│  ├─ Build-Publish.ps1      # 執行測試並發佈至 publish/OsuDualSync.exe
│  ├─ DryRun.bat             # 僅預覽同步差異（不修改任何檔案）
│  ├─ Launch-Stable.bat      # 同步並啟動 osu!stable
│  └─ Launch-Lazer.bat       # 同步並啟動 osu!lazer
└─ publish/                  # 建置產物（git ignored）
```

## 快速開始

### 1. 建置與測試

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1
```

### 2. 命令列用法

```powershell
# 開啟互動式選單
.\publish\OsuDualSync.exe

# 乾跑預覽差異（不修改任何檔案）
.\publish\OsuDualSync.exe --dry-run

# 在暫存副本上驗證 client.realm 收藏夾寫入與 Schema Version 完整性
.\publish\OsuDualSync.exe --test-realm-write-copy

# 同步並啟動 osu!stable
.\publish\OsuDualSync.exe --launch stable

# 同步並啟動 osu!lazer（自動匯入新譜面 .osz 與重播 .osr）
.\publish\OsuDualSync.exe --launch lazer

# 僅同步（不啟動遊戲）
.\publish\OsuDualSync.exe --sync
```

## 安全機制

1. **程序鎖定保護**：執行任何寫入前會檢查 `osu!` 程序是否關閉。
2. **自動備份與輪替**：修改 `collection.db` 或 `client.realm` 前會自動備份至 `BackupDir`（預設保留最新 5 份）。
3. **動態路徑偵測**：啟動時會自動讀取 `%APPDATA%\osu\storage.ini`，日後若再次搬移 Lazer 資料夾也不會失效。
4. **Schema 欄位預檢**：寫入 `BeatmapCollection` 前會先驗證欄位結構，避免未來 Lazer 更新造成不相容。
