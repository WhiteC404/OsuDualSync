# AGENTS.md

本文件提供給在此倉庫（`OsuDualSync`）工作的 AI Agent 與開發者，定義專案架構、資料安全紅線、關鍵技術約束與標準驗證流程。

## 專案概覽

- Windows 與 Linux x64 共用 `SyncEngine`、資料庫解析及 CLI。Windows 另有 WPF 介面。Linux 配合 osu-winello 的 Stable 和原生 Lazer 使用，透過 `util-linux` 的 `setsid` 啟動遊戲。
- **技術棧**：`.NET 10`（`net10.0` / `net10.0-windows`）、C#（`LangVersion=latest`、`Nullable=enable`）、`Realm` `20.1.0`、xUnit。
- **進階規格**：詳細同步演算法、二進位格式與設定欄位見 [docs/sync-spec.md](docs/sync-spec.md)。

## 目錄與檔案職責

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/
│  ├─ OsuDualSync.csproj   # 建置與套件設定（含 DisableFody=true）
│  ├─ CliOptions.cs        # 共用 CLI 參數解析、驗證與說明輸出（CLI 與 GUI 共用）
│  ├─ Program.cs           # 獨立 CLI 入口與互動選單
│  ├─ SyncConfig.cs        # 設定、Windows 登錄檔與 Linux XDG / osu-winello 路徑偵測、SyncState 原子讀寫
│  ├─ SyncEngine.cs        # 差異分析 (Analyze)、同步執行 (Execute)、.osz 匯出、備份、Realm 副本驗證與遊戲啟動
│  ├─ StableDb.cs          # osu!.db / scores.db / collection.db / .osr 二進位讀寫與重播掃描快取
│  ├─ LazerDb.cs           # client.realm 唯讀快照、Schema 探測與動態收藏夾寫入
│  └─ HardlinkHelper.cs    # Windows CreateHardLinkW、Linux link(2)、備援複製與 Wine 相容檔名清理
├─ src/OsuDualSync.Gui/    # Windows 專用 WPF 啟動器（release\OsuDualSync.exe）與精簡進度視窗
├─ tests/OsuDualSync.Tests/
│  └─ SyncTests.cs         # xUnit 單元測試
├─ scripts/
│  ├─ Build-Publish.ps1    # 編譯全方案、跑 Release 測試並發佈單一整合執行檔至 release/
│  ├─ Install-Shortcuts.ps1 # 於桌面建立帶原版圖示的 3 個無黑框捷徑
│  ├─ DryRun.bat           # 預覽差異（唯讀）
│  ├─ Launch-Stable.bat    # 同步並啟動 osu!stable
│  └─ Launch-Lazer.bat     # 同步並啟動 osu!lazer
└─ docs/
   └─ sync-spec.md         # 同步邏輯與資料庫格式技術規格
```

## 資料安全紅線（必須遵守）

1. **禁止未經明確指示對正式資料執行寫入**：
   - 開發與測試期間僅可執行單元測試、`--dry-run` 或 `--test-realm-write-copy`。
   - 除非使用者明確要求執行真實同步，**禁止**對真實 `osu!stable` / `osu!lazer` 目錄執行 `--sync`、`--launch stable` 或 `--launch lazer`。
2. **禁止直接寫入 Lazer 的譜面與成績資料表**：
   - 不可透過 Realm API 直接新增、修改或刪除 `BeatmapSet`、`Beatmap`、`Score`、`RealmFile` 等資料表。
   - 所有 Stable → Lazer 的譜面（`.osz`）與重播（`.osr`）都必須交由 `osu!lazer` 執行檔 CLI 參數匯入。
3. **`client.realm` 寫入僅限 `BeatmapCollection` 且須具備完整防呆**：
   - 必須使用動態寫入模式（`IsDynamic = true`），**不可**改動磁碟上的 `SchemaVersion`。
   - 寫入前必須確認 `osu!` 程序未執行、先建立時間戳備份，並通過 `BeatmapCollection` 欄位預檢（`ID`、`Name`、`BeatmapMD5Hashes`、`LastModified`）。
4. **禁止直接寫入 `osu!.db` 與 `scores.db`**：
   - Stable 資料庫僅允許透過 `.tmp` + `File.Move(..., overwrite: true)` 原子方式寫入 `collection.db`，並透過硬連結／複製還原 `Songs/` 內的譜面檔案。
5. **禁止提交使用者資料與本機產物**：
   - 嚴禁將 `*.realm`、`*.realm.lock`、`*.realm.note`、`*.realm.management/`、`*.db`、`*.db*.tmp`、`*.osz`、`*.osz*.tmp`、`*.osr`、`config.json`、`config.json*.tmp`、`config.json.corrupt`、`*_state.json`、`*_state.json*.tmp`、`*_state.json.corrupt`、`OsuDualSync_Backups/`、`OsuDualSync_Staging/`、`publish/`、`release/` 提交進 Git。

## 關鍵技術約束

- **保留 `<DisableFody>true</DisableFody>`**：本專案全面採用 Realm Dynamic API，不宣告靜態 `IRealmObject` 模型類別；移除此設定會觸發 Fody Weaver 警告或建置問題。
- **Realm Schema Version 探針**：`LazerDb.ProbeOnDiskSchemaVersion` 透過反射呼叫 `SharedRealmHandle.GetSchemaVersion()` 在唯讀動態模式讀取真實磁碟版本號。若未來升級 `Realm` NuGet 套件，**必須**執行 `--test-realm-write-copy` 確認探針仍能讀出實際版本號且寫入前後一致。
- **大小寫與正規化慣例**：
  - 收藏夾名稱區分大小寫（`StringComparer.Ordinal`）。
  - 譜面 MD5、重播 MD5 與檔案 SHA-256 皆以 `StringComparer.OrdinalIgnoreCase` 比對，寫入或儲存時統一轉為小寫（`ToLowerInvariant()`）。
- **路徑安全性與自動偵測**：
  - `SyncConfig.RefreshDetectedPaths()` 僅在 `LazerDataDir` 為空或缺少 `client.realm` 時才讀取 `storage.ini` 的 `FullPath`。Windows 使用 `%APPDATA%\osu`，Linux 使用 `$XDG_DATA_HOME/osu`（預設 `~/.local/share/osu`）。
  - Linux 同步鎖依實體目錄區分大小寫。還原時須排除 Lazer 雜湊樹內的符號連結，並於整套寫入前檢查素材路徑中每個名稱的 UTF-8 位元組數。
  - Lazer → Stable 還原檔案（Hardlink `fullTargetRoot` / `.osz` `virtualRoot`）與 Stable → Lazer 目錄掃描（`fullSongsRoot`）皆須保留路徑遍歷（Path Traversal）與相對路徑清理檢查。
- **避免無謂 I/O**：啟動 Stable（`--launch stable`）時 `stageForLazer` 應維持 `false`，不應額外打包 `.osz`。

## 標準開發與驗證流程

修改程式碼後，依影響範圍執行對應檢查：

```powershell
# 1. 編譯整個解決方案（含 GUI）並執行單元測試（每次改動必跑）
dotnet build OsuDualSync.sln --nologo
dotnet test OsuDualSync.sln --no-build --nologo

# 2. 實機唯讀乾跑（本機存在 osu! 資料時執行，不修改遊戲資料）
dotnet run --project src/OsuDualSync/OsuDualSync.csproj -- --dry-run

# 3. client.realm 暫存副本寫入驗證（修改 LazerDb、收藏夾邏輯或升級 Realm 套件時必跑）
dotnet run --project src/OsuDualSync/OsuDualSync.csproj -- --test-realm-write-copy

# 4. Windows 發佈至 release\OsuDualSync.exe（加 -SelfContained 產出自包含版）
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1
```

Linux x64 發佈方式見 [README](README.md#linux-x64)。在 Linux 建置 WPF 可檢查編譯相容性，實際操作介面需使用 Windows。

## 文檔維護義務

- 變更同步規則、去重邏輯、資料庫解析格式、CLI 參數或設定欄位時，需同步更新 [docs/sync-spec.md](docs/sync-spec.md) 與 [README.md](README.md)。
- 有可感知的功能新增、行為變更或錯誤修正時，需同步記錄於 [CHANGELOG.md](CHANGELOG.md) 的 `[Unreleased]` 區段。
