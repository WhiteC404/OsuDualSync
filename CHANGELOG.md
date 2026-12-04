# Changelog

本專案變更紀錄遵循 [Keep a Changelog](https://keepachangelog.com/zh-TW/1.1.0/) 規範。

## [Unreleased]

### Added
- 新增共用 `CliOptions` 參數解析器與 `SyncEngine.RunRealmWriteCopyVerification`，統一 CLI 與單一整合執行檔（`OsuDualSync.exe`）的參數驗證與 `--test-realm-write-copy` 流程。
- 擴充 `OsuDualSync.Tests` 單元測試，補齊 `StableDb.ReadOsuDb` 三版本格式分支、`ReadScoresDb` Target Practice 分支、`ReadOsrHeader`/快取、`LazerDb` 動態 Realm 讀寫與 `SyncEngine` 端對端流程驗證。

### Fixed
- 修正單一整合執行檔（`App.xaml.cs`）在傳入無效／漏參數的 `--launch` 時靜默開啟 GUI、傳入 `--reset-sent-replays --launch lazer` 時忽略啟動目標，以及標準輸出重導向未沖洗的問題。
- 修正 GUI 同步期間的並發與資料保護風險：`MainWindow.SetBusy` 補齊所有按鈕鎖定、傳遞設定快照複本給背景 `SyncEngine`、於 `MainWindow` / `QuickLaunchWindow` 攔截同步中關閉視窗、Lazer CLI 改為逐批即時落盤重播送出狀態，並將「收藏夾雙向」拆分為獨立的 `收藏夾 L→S` 與 `收藏夾 S→L` 核取方塊。
- 修正 Lazer → Stable 全缺檔時仍產出空目錄／空 `.osz` 並寫入 `SyncState`、空備份目錄計入輪替擠掉舊備份，以及 `SyncConfig` 數值設定未做下限 Clamping 導致的異常或卡死問題。
- 修正 `SyncEngine.IsOsuRunning` 未釋放原生 `Process` Handle 且漏檢自訂執行檔名的問題，改以 `Process.GetProcessesByName` 查詢並於 `finally` 釋放資源。
- 修正 `SyncState.Save` 未使用 `.tmp` 原子替換的問題，並在 `SyncState.Load` 解析失敗時保留 `.corrupt` 副本與輸出警告。
- 修正 `StableDb` 二進位讀取截斷與 ULEB128 溢位防護（改用 `ReadExactly` 與 5-byte 上限檢查），並將 `ScanReplays` 改為串流雜湊與檔案屬性快取以降低重複掃描 I/O。
- 補齊 Stable → Lazer 譜面目錄路徑遍歷防護與 `HardlinkHelper.SanitizeFileName` Windows 保留裝置名稱（`CON`/`NUL`/`AUX`/`PRN`/`COM1`–`COM9`/`LPT1`–`LPT9`）前綴保護。
- 修正 `OsuDualSync_Staging` 舊 `.osz` 暫存檔長期滯留問題：於任意非乾跑執行（含 `--launch stable`）與 GUI 啟動掃描確認未執行 `osu!` 時自動回收。
- 修正 `scripts/Install-Shortcuts.ps1` 登錄檔路徑正規表示式以相容無雙引號路徑，並同步校正 `AGENTS.md` 與 `docs/sync-spec.md` 的發佈產物與 CLI 說明。
- 修正 Stable 新譜面與其本機成績被迫拆成兩次啟動才同步的問題：將本輪待匯入 `.osz` 與其相依 `.osr` 組成原子批次（同批內 `.osz` 一律排在 `.osr` 之前），首次啟動 Lazer 即可一次匯入新圖與對應成績；若單一譜面集重播數超過單批上限則安全延後超額部分。
- 修正 `LazerDb.ReadSnapshot` 讀取 `Score.BeatmapHash`（SHA-256）而非 `Score.BeatmapInfo.MD5Hash`（MD5），以及 `Score.Hash` 未比對 `.osr` SHA-256 導致兩層成績去重失效的問題。
- 改善 `SentReplaySha256` 過早永久將未入庫重播誤判為「已存在於 Lazer」的問題：新增 `ReplaySendAttempts` 與 `MaxReplaySendAttempts`（預設 2 次）自動重試機制、自動清理已確認入庫的紀錄，並於 CLI 摘要與 GUI 新增未入庫提示與「重試未入庫成績」按鈕（精簡啟動視窗亦於有待處理重播時顯示提示）。

### Changed
- 將測試專案套件升級至 `Microsoft.NET.Test.Sdk 18.12.0`、`xunit 2.9.3`、`xunit.runner.visualstudio 3.1.5`，並更新 `Build-Publish.ps1` 先編譯整個解決方案再以 `--no-build` 執行測試。
- 將解決方案目標框架自 `.NET 6`（`net6.0` / `net6.0-windows`）升級至長期支援版本 `.NET 10`（`net10.0` / `net10.0-windows`），並同步更新發佈與建置文件。

## [0.2.0] - 2026-11-27

### Added
- 新增 MIT `LICENSE` 並將 `README.md` 重寫為完整英文說明文件。
- 支援打包為**單一精簡執行檔 `release/OsuDualSync.exe`**（約 5.25 MB；另支援 `-SelfContained` 獨立自包含模式），同時相容 GUI 主介面、`--launch` 精簡進度視窗與 `--dry-run` / `--test-realm-write-copy` 終端機參數。
- 移除 `SyncConfig.cs` 與 `Install-Shortcuts.ps1` 中寫死的本機路徑，改採 Windows `osu://` 登錄檔自動偵測 `osu!stable`、`storage.ini` 自動偵測 `osu!lazer` 與通用工作目錄解析；GUI 主介面新增「指定 Stable 路徑」按鈕。
- 新增深色 WPF 圖形啟動器 `src/OsuDualSync.Gui`（發佈為 `publish/OsuDualSyncLauncher.exe`），全程無黑框終端機：
  - 主介面自動掃描差異、呈現四項同步指標卡片、提供即時設定與模式切換，以及可摺疊詳細預覽紀錄。
  - 支援 `--launch stable` / `--launch lazer` 精簡浮動進度卡片模式，同步完畢自動開啟遊戲並關閉視窗。
  - 內建自訂多解析度圖示與一鍵建立原版圖示桌面捷徑功能（另提供 `scripts/Install-Shortcuts.ps1`）。
- 新增 `SyncConfig.LazerToStableMode`（`Hardlink` / `Osz`）可切換設定與 `SyncEngine.ExportLazerSetAsOsz` 原子 `.osz` 匯出功能，讓使用者可在「零空間硬連結」與「無橘框免按 F5 的 `.osz` 自動匯入」之間自由切換。
- 擴充 `SyncEngine` 支援日誌與進度回報回呼，並新增 2 項單元測試（共 8 項）。
- 新增 [AGENTS.md](AGENTS.md)，規範專案開發與 AI 協作的資料安全紅線、技術約束與驗證流程。
- 新增 [docs/sync-spec.md](docs/sync-spec.md)，完整記載同步演算法、去重規則、資料庫格式、CLI 與設定檔規格。
- 新增 `CHANGELOG.md` 維護版本異動紀錄。

### Fixed
- 修正 Stable 與 Lazer 之間同 `BeatmapSetID > 0`（不同更新版本／不同 MD5）譜面反覆互蓋的乒乓同步問題：雙向譜面比對改為同時檢查正數 `OnlineID` 與難度 MD5，並避免同批次重複匯入同 `OnlineID` 譜面（未上傳圖仍純以 MD5 比對）。
- 修正 WPF 啟動器高解析度／縮放模糊問題：將 `DropShadowEffect` 獨立至底層兄弟元素、移除整層 `OpacityMask` 點陣快取，並新增 `app.manifest` 啟用 `PerMonitorV2` DPI 感知與 ClearType Display 向量文字渲染。
- 修正 WPF 無邊框啟動器頂部漸層線翹角變形與 `AllowsTransparency` + `SizeToContent` 底部圓角截斷問題。

## [0.1.0] - 2026-11-27

### Added
- 初始化 `OsuDualSync` 解決方案（`net6.0` + `Realm 20.1.0`）與 Git 倉庫（初始提交 `e7ef61b`）。
- 實作 Stable 二進位資料庫與重播解析（`StableDb.cs`）：
  - 支援 `osu!.db`（相容 `20250107` 起 float 星數字典，實測版本 `20261118`）、`scores.db`（實測版本 `20261118`）、`collection.db` 原子讀寫與 `Data\r\*.osr` 掃描。
- 實作 Lazer 動態資料庫存取（`LazerDb.cs`）：
  - 支援唯讀快照讀取、`BeatmapCollection` 欄位預檢與動態寫入，以及 `SharedRealmHandle.GetSchemaVersion()` 唯讀磁碟 Schema Version 探針（實測 `SchemaVersion = 52`）。
- 實作雙向同步核心與啟動器（`SyncEngine.cs`、`Program.cs`、`HardlinkHelper.cs`、`SyncConfig.cs`）：
  - Lazer → Stable 譜面同槽 NTFS Hardlink 還原（含路徑遍歷防護與跨槽備援複製）。
  - Stable → Lazer 譜面無壓縮 `.osz` 打包與重播 `.osr` 過濾去重後分批 CLI 匯入（啟動 Stable 時自動略過打包）。
  - 雙向收藏夾聯集合併、自動讀取 `%APPDATA%\osu\storage.ini`、寫前 `osu!` 程序鎖定檢查與時間戳備份輪替。
  - CLI 支援 `--dry-run`、`--sync`、`--launch stable|lazer`、`--test-realm-write-copy`、`--reset-sent-replays`、`--config` 與互動式選單。
- 新增 xUnit 單元測試專案（`tests/OsuDualSync.Tests`，6 項核心測試全數通過）。
- 新增建置與快速啟動腳本（`scripts/Build-Publish.ps1`、`DryRun.bat`、`Launch-Stable.bat`、`Launch-Lazer.bat`）與 `README.md`。
