# OsuDualSync 技術與同步規格

本文件定義 `OsuDualSync` 的同步模型、資料格式解析規格、CLI 與設定檔契約、安全機制與已知限制，作為實作與後續擴充的單一真相來源（Source of Truth）。

---

## 1. 設計目標與核心原則

1. **只做安全增補，不做破壞性同步**：譜面、成績與收藏夾皆採「增量補齊 / 聯集合併」，不執行刪除傳播，避免單邊誤刪造成雙邊資料遺失。
2. **共用譜面檔案**。Lazer → Stable 還原優先使用 Windows 的 `CreateHardLinkW` 或 Linux 的 `link(2)`。跨檔案系統、跨 Btrfs 子磁碟區或連結失敗時改用 `File.Copy`。透過硬連結就地修改內容會影響兩端，需要獨立編輯時可選 `Osz`。
3. **交由官方本體匯入**。譜面與成績一律透過 `LazerExe` 的 CLI 參數委派給官方本體，不直接寫入 `BeatmapSet` 或 `Score`。
4. **寫前必檢、寫前必備份**：所有實質寫入皆受限於程序鎖定檢查、備份與輪替、以及 Realm 欄位預檢。

---

## 2. 同步能力矩陣

| 項目 | 方向 | 機制 | 修改目標 | 預設開關 |
| :--- | :--- | :--- | :--- | :--- |
| 譜面 | Lazer → Stable | 讀取 `client.realm` + `files/`，依 `LazerToStableMode` 採 Hardlink（預設，失敗回退複製）或無壓縮 `.osz` 匯出至 `Songs/` | `StableDir/Songs/*`、`StateFile` | `SyncBeatmapsLazerToStable = true`<br>`LazerToStableMode = Hardlink` |
| 譜面 | Stable → Lazer | 將缺少譜面打包為無壓縮 `.osz` 至 `StagingDir`，由 `osu!lazer` CLI 分批匯入 | `StagingDir\*.osz` → Lazer 本體匯入 | `SyncBeatmapsStableToLazer = true` |
| 本機成績 | Stable → Lazer | 比對 `scores.db` 與 `Data\r\*.osr`，由 `osu!lazer` CLI 分批匯入 | Lazer 本體匯入、`StateFile` | `SyncScoresStableToLazer = true` |
| 本機成績 | Lazer → Stable | **不支援**（Lazer Mod／計分模型不相容且直接寫入 `scores.db` 具重置風險） | — | — |
| 收藏夾 | Lazer ↔ Stable | 雙邊聯集合併；寫入 Stable `collection.db` 與 Lazer `BeatmapCollection` | `collection.db`、`client.realm` | `SyncCollectionsLazerToStable = true`<br>`SyncCollectionsStableToLazer = true` |

---

## 3. 同步演算法與去重規則

分析階段由 `SyncEngine.Analyze(SyncState)` 執行，純唯讀且不修改任何檔案；執行階段由 `SyncEngine.Execute(plan, state, dryRun, stageForLazer)` 負責。

### 3.1 譜面：Lazer → Stable（Hardlink / `.osz` 可切換）

1. 從 `client.realm` 讀取所有 `DeletePending == false` 的 `BeatmapSet`。
2. 略過以下項目：
   - `Protected == true`（Lazer 內建教學／介紹譜面）。
   - 無有效難度 MD5 或無關聯檔案的譜面集。
   - 譜面集內**任一**難度 MD5 或正數 `OnlineID`（`BeatmapSetID > 0`）已存在於 Stable `osu!.db`（視為該譜面集已存在，避免同譜面集多版本重複建立資料夾）。
   - `SyncState.LazerSetToStableFolder` 已有該 `BeatmapSet.ID` 紀錄且對應的 `Songs\<folder 或 .osz>` 仍存在（避免尚未在 Stable 按 `F5` 或啟動自動解壓前重複輸出）。
3. 目標名稱：
   - 前綴：`OnlineID > 0` 使用 `OnlineID`，否則使用 `lazer_<Guid前8碼>`。
   - 清理：`HardlinkHelper.SanitizeFileName($"{prefix} {Artist} - {Title}")`，衝突時依序附加 ` (1)`、` (2)` ...。
4. 檔案還原與安全防護：
   - Windows 沿用既有規則，移除開頭的分隔符號，再檢查完整路徑是否仍在目標內。硬連結模式清理 Windows 禁用字元和保留名稱，`.osz` 保留原有封裝檔名。
   - Linux 兩種模式均辨識 `/` 與 `\`，拒絕絕對路徑、磁碟機前綴與 `..`，並清理 Windows 禁用字元和保留名稱以相容 Wine。Linux 產生的譜面目錄及檔名主體最多 200 個 UTF-8 位元組，預留暫存檔後綴空間。
   - Linux 逐段檢查清理後的素材路徑，包含 Windows 保留名稱加上的 `_`。任一段超過 255 個 UTF-8 位元組時，預覽會列出原因，同步會在寫入第一個檔案前略過整套譜面，保留原始素材間的檔名參照。
   - Linux 允許 `LazerDataDir` 本身是符號連結。若其下的 `files`、雜湊子目錄或來源檔案是符號連結，硬連結、備援複製及 `.osz` 匯出均將該來源視為缺檔。
   - 來源檔案位於 `LazerDataDir\files\<hash[0]>\<hash[0..2]>\<hash>`；缺檔則計數略過。
   - **Hardlink 模式（預設）**：驗證目標路徑位於資料夾前綴之內（Path Traversal 防護），呼叫 `HardlinkHelper.LinkOrCopy(src, dest)` 建立硬連結。
   - **`.osz` 模式（`LazerToStableMode = Osz`）**：經同樣的路徑遍歷防護後，將檔案以 `CompressionLevel.NoCompression` 寫入 `Songs\<name>.osz.tmp` 再以 `File.Move(..., overwrite: true)` 原子替換為 `.osz`，供 Stable 啟動時自動靜默解壓（不觸發手動修改提示且免按 `F5`）。
   - 若某套譜面因來源缺檔導致實際匯出檔案數為 `0`，兩種模式皆會自動清理空目標目錄／暫存檔並略過寫入 `SyncState.LazerSetToStableFolder`，避免污染狀態或產生空壓縮檔。
   - 完成後將 `set.Id -> folderName 或 oszFileName` 寫入 `SyncState`（以 `.tmp` + `File.Move` 原子替換）。

### 3.2 譜面：Stable → Lazer（`.osz` 打包與匯入）

1. 將 `osu!.db` 紀錄依 `FolderName` 分組，先驗證完整路徑位於 `StableDir/Songs/` 內，再略過目錄不存在或無有效 MD5 的分組。Windows 路徑忽略大小寫，Linux 區分大小寫。Linux 可將整個 `Songs` 連到其他位置，分析時會略過其下經過或含有符號連結的譜面資料夾。
2. 僅當該資料夾內**所有**難度 MD5 與正數 `BeatmapSetId`（`> 0`）皆不存在於 Lazer（且尚未於本批次排入相同 `BeatmapSetId`）時，排入 `StableFoldersToPackForLazer`（避免 Stable 內同時存在同 `OnlineID` 的新舊兩版資料夾時，導致 Lazer 匯入互蓋的無限迴圈；未上傳自製圖 `BeatmapSetId <= 0` 仍純以 MD5 比對）。
3. 執行階段在任何非乾跑同步（包含 `--launch stable`、`--launch lazer` 與 `--sync`）且確認 `osu!` 未執行時皆會自動清理 `StagingDir` 內殘留的舊 `*.osz`（GUI 啟動掃描且未偵測到 `osu!` 時亦會自動回收）；僅在 `stageForLazer == true`（即 `--launch lazer` 或 `--sync`）時執行打包，`--launch stable` 會略過打包以避免無謂磁碟 I/O：
   - 檔名經 `SanitizeFileName(folderName, maxLength: 100)` 清理（含 Windows 保留裝置名稱前綴保護），衝突時遞增 `_1`、`_2` ...。
   - 以 `CompressionLevel.NoCompression` 建立 `.osz` 壓縮檔（加速打包與匯入）並加入 `lazerImportQueue`。

### 3.3 本機成績：Stable → Lazer（`.osr` 匯入）

1. 掃描 `StableDir/Data/r/*.osr`（僅頂層，副檔名不分大小寫，Linux 另略過符號連結），解析 `.osr` 檔頭並計算整檔 SHA-256。小於 30 bytes、缺少 `BeatmapMd5` 或讀取例外者安全略過。
2. 過濾規則：
   - `TotalScore <= 0`：略過。
   - **本機成績過濾**：當 `OnlySyncScoresInScoresDb == true` 且 `scores.db` 存在時，重播必須命中 `scores.db` 的 `ReplayMd5` 或 `(BeatmapMd5, TimestampTicks)`，否則計入 `SkippedReplaysNotInScoresDb`（藉此排除觀戰或外部下載重播）。
   - **譜面存在檢查**：`BeatmapMd5` 必須已存在於 Lazer `AllBeatmapMd5`，**或**屬於本輪 `StableFoldersToPackForLazer` 即將打包匯入的譜面集（隨其 `.osz` 同批匯入）；兩者皆無時才計入 `SkippedReplaysWaitingForBeatmap`。
3. 真實資料庫去重（任一命中即計入 `SkippedReplaysAlreadyInLazer`，並於非乾跑寫回狀態時自動清理其重試紀錄）：
   - 重播檔 SHA-256 已存在於任一 Lazer `Score.Files` 雜湊清單。
   - 重播檔 SHA-256（或舊版 `ReplayMd5`）已存在於 Lazer `Score.Hash`。
   - **成績簽章比對**：以 Lazer `Score.BeatmapInfo.MD5Hash`（32 碼 MD5，找不到時回退 `Score.BeatmapHash`）分組，同 `BeatmapMd5` 下存在 Lazer 成績同時滿足：
     - `LegacyTotalScore == rep.TotalScore || TotalScore == rep.TotalScore`
     - `MaxCombo == rep.MaxCombo`
     - `|ls.DateUtc - rep.TimestampUtc| <= 3.0 秒`
4. **未入庫自動重試與上限保護**：
   - 若重播**未**在 `client.realm` 查到，改以 `SyncState.ReplaySendAttempts`（相容舊版 `SentReplaySha256` 視為 1 次）比對 `MaxReplaySendAttempts`（預設 `2`）：
     - 未達上限時自動排入重試（`RetryingReplaysCount`），避免因 Lazer 冷啟動逾時或提早關閉視窗導致成績永久遺漏。
     - 達到上限仍未出現在 `client.realm` 時，獨立計入 `SkippedReplaysUnverifiedSent`（不再誤報為「已存在於 Lazer」），並於乾跑摘要與 GUI 提供重設重試入口（`--reset-sent-replays` 或介面按鈕）。
5. 執行階段於 `stageForLazer == true` 時將待匯入 `.osr` 原檔路徑加入 `lazerImportQueue`；於 `LaunchLazer` 實際分批送出後，僅針對未延後的重播遞增 `ReplaySendAttempts` 並記錄至 `StateFile`。

### 3.4 收藏夾：雙向聯集合併

1. 收藏夾名稱採區分大小寫比對（`StringComparer.Ordinal`）；其下難度 MD5 採不區分大小寫聯集（`StringComparer.OrdinalIgnoreCase`）並正規化為小寫。
2. 寫入 Stable（`SyncCollectionsLazerToStable == true` 且有新增資料夾或曲目）：
   - 保留原 `collection.db` 版本號（若檔案不存在預設 `20250107`）。
   - 先寫入 `collection.db.tmp`，完成後以 `File.Move(..., overwrite: true)` 原子替換。
   - 輸出時收藏夾名稱與 MD5 皆依 `StringComparer.Ordinal` 排序，確保寫出結果具決定性。
3. 寫入 Lazer（`SyncCollectionsStableToLazer == true` 且有新增資料夾或曲目）：
   - 以 `RealmConfiguration { IsReadOnly = false, IsDynamic = true }` 開啟 `client.realm`。
   - 驗證 `BeatmapCollection` 存在且具備欄位 `ID`、`Name`、`BeatmapMD5Hashes`、`LastModified`，缺一即中止拋出例外。
   - 在單一 `realm.Write` 交易內：既有收藏夾僅補入缺少的 MD5 並更新 `LastModified = DateTimeOffset.UtcNow`；新收藏夾則以 `Guid.NewGuid()` 建立並寫入排序後的 MD5 清單。

---

## 4. Lazer CLI 批次派送機制

`SyncEngine.LaunchLazer` 透過 `ProcessStartInfo`（`UseShellExecute = false`，逐項加入 `ArgumentList`）啟動 `LazerExe`：

- 若 `importFiles` 為空，直接啟動 `osu!lazer`。Windows 使用 `UseShellExecute = true`。Linux 透過 `util-linux` 的 `setsid` 啟動兩款遊戲及各匯入批次，避免關閉終端機時一併結束遊戲。
- 若有待匯入檔案，先依新打包 `.osz` 與其相依 `.osr` 組成原子匯入群組，再經 `SyncEngine.BuildCliBatchesFromGroups(groups, MaxLazerCliBatchFiles, maxChars: 16000)` 分批：
  - 單批檔數上限：預設 `40`（`MaxLazerCliBatchFiles`）。
  - 單批命令列字元上限：`16,000`（每檔以 `path.Length + 3` 估算，低於 Windows `CreateProcess` 32,767 字元上限）。
  - 每個 `.osz` 與其相依的 `.osr` 會保持在**同一批次**且 `.osz` 一律排於 `.osr` 之前（`osu!lazer` 會在同批次內先完成所有 `.osz` 匯入才開始匯入 `.osr`），避免跨 IPC 批次競態；若極端情況下單一新譜面集的重播數超過單批上限，超額部分會安全延後至下次啟動且不計入送出次數。
- 第一批送出後等待 `LazerIpcWaitSeconds`（預設 `8` 秒）待 `osu!lazer` 完成啟動與 IPC 註冊；後續各批之間間隔 `2` 秒。

---

## 5. 支援的資料庫與二進位格式

### 5.1 Stable `osu!.db`（唯讀）
- 字串格式：`osu! string`（`0x00` 表示空字串；`0x0b` 後接 ULEB128 位元組長度與 UTF-8 內容）。
- 版本分支處理：
  - `version < 20191106`：每筆譜面開頭含 4-byte entry size。
  - `version < 20140609`：AR/CS/HP/OD 為 4 個 `byte`，尾端含額外 `Int16`，且無四模式星數字典。
  - `version >= 20140609`：AR/CS/HP/OD 為 4 個 `float`，並含 4 組星數字典（std / taiko / ctb / mania）；字典鍵型別為 `0x08`（`Int32`），值型別同時相容 `0x0c`（`Single`，`>= 20250107`）與 `0x0d`（`Double`，`< 20250107`）。
- 已實測版本：`20261118`。

### 5.2 Stable `scores.db`（唯讀）
- 讀取版本號與依譜面 MD5 分組的本機成績紀錄。
- 當 `(mods & (1 << 23)) != 0`（Target Practice Mod）時額外跳過 8-byte `double` 欄位。
- 已實測版本：`20261118`。

### 5.3 Stable `collection.db`（讀寫）
- 結構：`Int32 version` → `Int32 collectionCount` → 重複 `osu! string name`、`Int32 mapCount`、`mapCount` 個 `osu! string md5`。

### 5.4 Stable `Data\r\*.osr`（唯讀）
- 讀取開頭欄位至 `Int64 ticks`（UTC `.NET DateTime` Ticks），搭配全檔 SHA-256 用於過濾與去重。

### 5.5 Lazer `client.realm`（唯讀快照 + 動態收藏夾寫入）
- 依賴：`Realm` `20.1.0`（啟用 `<DisableFody>true</DisableFody>`，純 Dynamic API）。
- 讀取資料表：`BeatmapSet`（含 `Beatmaps`、`Metadata`、`Files`）、`Score`（含 `Files`）、`BeatmapCollection`。
- 磁碟 Schema Version 探測：`LazerDb.ProbeOnDiskSchemaVersion` 以唯讀動態模式開啟後反射呼叫 `SharedRealmHandle.GetSchemaVersion()`。
- 已實測版本：Schema Version `52`。

---

## 6. CLI 與設定／狀態契約

### 6.1 命令列參數

| 參數 | 行為說明 | 是否改動正式檔案 |
| :--- | :--- | :---: |
| （無參數） | 發佈版單一整合執行檔（`release\OsuDualSync.exe`）開啟深色 WPF 圖形啟動器介面；獨立 CLI（`OsuDualSync.csproj`）開啟互動式文字選單（1: 啟動 Stable / 2: 啟動 Lazer / 3: Dry-Run / 4: 僅同步 / 0: 離開） | 視選項 |
| `--dry-run` | 完整分析並輸出摘要與前 10 項預覽（含收藏夾差異明細） | 否 |
| `--sync` | 執行同步與 Lazer `.osz` 打包，但不啟動任一遊戲 | 是 |
| `--launch stable` | 執行同步（略過 `.osz` 打包）並啟動 `osu!stable`（單一執行檔以精簡進度視窗執行） | 是 |
| `--launch lazer` | 執行同步、打包 `.osz` 並透過 CLI 分批啟動／匯入 `osu!lazer`（單一執行檔以精簡進度視窗執行） | 是 |
| `--test-realm-write-copy` | 複製 `client.realm` 至系統暫存檔測試動態收藏夾寫入（若雙邊收藏夾已一致則自動執行合成探針寫入），驗證前後 `SchemaVersion`（不得為 `null`）、`BeatmapSet`、`Score` 數量與寫入回讀一致後清理暫存檔 | 否 |
| `--reset-sent-replays` | 清空 `SyncState` 重播送出紀錄並存檔（可單獨執行，或搭配 `--launch` / `--sync` / `--dry-run` / `--test-realm-write-copy` 組合使用） | 僅更新 `StateFile` |
| `--config <path>` | 指定自訂 `config.json` 路徑。Windows 預設在執行檔旁，Linux 預設在 `$XDG_CONFIG_HOME/OsuDualSync/` | — |
| `--help` / `-h` / `/?` | 顯示用法說明 | 否 |

**參數驗證與退出碼**（CLI 與單一整合執行檔一致）：
- `CliOptions.Parse` 採嚴格驗證：未知參數（例如拼字錯誤 `--dryrun`）、缺少／無效的 `--launch` 或 `--config` 值、重複且衝突的 `--launch` 目標，以及互斥主動作組合（`--dry-run`、`--sync`、`--launch`、`--test-realm-write-copy` 任兩項以上並用）皆會拒絕並直接以退出碼 `2` 結束。
- 退出碼：`0` 正常完成、`1` 執行期錯誤（包含單一執行檔 `QuickLaunchWindow` 於同步失敗時設定 `Environment.ExitCode = 1`）、`2` 命令列參數驗證失敗。

### 6.2 設定檔（`config.json`）

首次啟動互動選單會自動建立設定檔。若既有 `config.json` 損毀，會保留 `config.json.corrupt` 副本、發出警告並回退至預設偵測設定。Windows 版的預覽與副本驗證沿用相同規則。Linux CLI 單獨使用 `--dry-run` 或 `--test-realm-write-copy` 時不建立設定檔，遇到損毀的設定或狀態檔會報錯退出，不建立副本。

#### Linux

- `XDG_CONFIG_HOME` 與 `XDG_DATA_HOME` 預設分別為 `~/.config`、`~/.local/share`。下列資料路徑以 `XDG_DATA_HOME` 為基準。
- `StableDir` 優先保留有效設定，再讀取 osu-winello 的 `osuconfig/osupath`，預設為 `osu-wine/osu!`。
- `LazerDataDir` 已含 `client.realm` 時保留原設定，否則檢查 `osu/storage.ini` 的 `FullPath`，預設為 `osu/`。
- `StableExe` 和 `LazerExe` 分別搜尋 `PATH` 及 `~/.local/bin` 中的 `osu-wine` 和 `osu-lazer`。自訂時請填 Linux 執行檔絕對路徑，Stable 啟動器須使用對應的 Wine 環境，Lazer 啟動器須完整轉交參數。要求啟動時會在同步前檢查啟動器。
- 預設備份、暫存與狀態檔位於 `OsuDualSync/`。自訂 Lazer 資料目錄時沿用其上層目錄作為工作目錄。

#### Windows
- `StableDir`：若尚未設定或無效，依序讀取 Windows 登錄檔（`HKCU\Software\Classes\osu\shell\open\command`、`HKCR\osu\shell\open\command`）並回退檢查 `%LOCALAPPDATA%\osu!` 等常見位置。
- `LazerDataDir`：僅在尚未設定或該目錄缺少 `client.realm` 時，才自動讀取 `%APPDATA%\osu\storage.ini` 的 `FullPath`（保留使用者明確指定的有效目錄）；未設定時回退至 `%APPDATA%\osu`。
- `LazerExe`：自動檢查 `%LOCALAPPDATA%\osulazer\current\osu!.exe` 與 `%LOCALAPPDATA%\osulazer\osu!.exe`。
- `BackupDir` / `StagingDir` / `StateFile`：若自訂 `LazerDataDir` 不在 `%APPDATA%\osu`，預設放於其上層目錄（與 Lazer 同磁碟區）；否則放於 `%LOCALAPPDATA%\OsuDualSync\`。

#### 共用欄位（路徑預設值以 Windows 為例）

| 欄位 | 型別 | 預設值 | 說明 |
| :--- | :--- | :--- | :--- |
| `StableDir` | `string` | 自動偵測（回退 `%LOCALAPPDATA%\osu!`） | Stable 根目錄 |
| `StableExe` | `string` | `<StableDir>\osu!.exe` | Stable 執行檔路徑 |
| `LazerDataDir` | `string` | 自動偵測（`storage.ini` 或 `%APPDATA%\osu`） | Lazer 資料目錄（僅於未設定或缺少 `client.realm` 時依 `storage.ini` 自動補齊） |
| `LazerExe` | `string` | `%LOCALAPPDATA%\osulazer\current\osu!.exe` | Lazer 執行檔路徑 |
| `BackupDir` | `string` | `<WorkBase>\OsuDualSync_Backups` | 資料庫寫前備份目錄 |
| `StagingDir` | `string` | `<WorkBase>\OsuDualSync_Staging` | `.osz` 打包暫存目錄 |
| `StateFile` | `string` | `<WorkBase>\OsuDualSync_state.json` | 同步狀態紀錄檔路徑 |
| `SyncBeatmapsLazerToStable` | `bool` | `true` | 啟用 Lazer → Stable 譜面同步 |
| `LazerToStableMode` | `enum` (`Hardlink` \| `Osz`) | `Hardlink` | Lazer → Stable 譜面同步方式（同槽硬連結或 `.osz` 自動匯入） |
| `SyncBeatmapsStableToLazer` | `bool` | `true` | 啟用 Stable → Lazer 譜面 `.osz` 匯入 |
| `SyncScoresStableToLazer` | `bool` | `true` | 啟用 Stable → Lazer 重播 `.osr` 匯入 |
| `OnlySyncScoresInScoresDb` | `bool` | `true` | 僅匯入列於 `scores.db` 的本機成績重播 |
| `SyncCollectionsLazerToStable` | `bool` | `true` | 啟用 Lazer → Stable 收藏夾合併 |
| `SyncCollectionsStableToLazer` | `bool` | `true` | 啟用 Stable → Lazer 收藏夾合併 |
| `MaxBackupsToKeep` | `int` | `5`（下限 `1`） | 保留最新備份份數 |
| `MaxLazerCliBatchFiles` | `int` | `40`（下限 `2`） | Lazer CLI 單批最大檔案數 |
| `LazerIpcWaitSeconds` | `int` | `8`（下限 `0`） | 啟動 Lazer 首批送出後之 IPC 等待秒數（後續各批固定間隔 2 秒） |
| `MaxReplaySendAttempts` | `int` | `2`（下限 `1`） | 未在 Lazer 查到的重播最多自動送出次數（超過後改列為未入庫提示，不再無限重送） |

### 6.3 狀態檔（`OsuDualSync_state.json`）

| 欄位 | 型別 | 用途 |
| :--- | :--- | :--- |
| `LazerSetToStableFolder` | `Dictionary<string, string>` | 記錄已同步至 Stable `Songs/` 的 Lazer `BeatmapSet.ID` 與目標資料夾名稱（Hardlink 模式）或 `.osz` 檔名（Osz 模式） |
| `SentReplaySha256` | `HashSet<string>` | 記錄曾送交 Lazer 匯入的重播檔 SHA-256（向後相容欄位；已確認入庫的成績會自動清理） |
| `ReplaySendAttempts` | `Dictionary<string, int>` | 記錄未確認入庫重播的已送出次數，用於自動重試與上限保護 |
| `LastSyncUtc` | `DateTimeOffset?` | 最近一次儲存狀態的 UTC 時間 |

---

## 7. 安全機制與驗證要求

1. **程序鎖定保護**。同步寫入前呼叫 `SyncEngine.IsOsuRunning(cfg)`，透過 `Process.GetProcessesByName` 檢查 `osu!` 與設定的兩個啟動器名稱，任一符合即中止。Linux 另檢查 Wine 的 `osu!.exe`、`osu.AppImage`、`osu-wine` 和 `osu-lazer`，並保留自訂啟動器的完整檔名供比對。
2. **自動備份與輪替**：寫入 `collection.db` 或 `client.realm` 前，僅於至少存在一個待備份檔案時建立 `BackupDir\yyyyMMdd_HHmmss_fff\` 槽位備份實際將被修改的資料庫（避免空備份擠掉歷史真實備份），並依時間倒序僅保留最新 `MaxBackupsToKeep` 份。
3. **副本驗證**：任何涉及 `client.realm` 讀寫或套件升級的變更，皆須通過 `--test-realm-write-copy`（共用 `SyncEngine.RunRealmWriteCopyVerification`），確保寫入前後 `SchemaVersion`、`BeatmapSet` 數與 `Score` 數一致。
4. **同步互斥鎖**。Linux 使用 `realpath(3)` 解析 Stable 與 Lazer 目錄（含上層符號連結），依區分大小寫的實體路徑組合產生鎖名。相同目錄組合的多個別名共用同一把鎖。Windows 沿用原有的路徑正規化與 `Local\` 鎖名。

---

## 8. 已知限制與邊界條件

- **不支援刪除同步**：在單邊刪除譜面或移出收藏夾後，另一邊保留的資料會於下次同步重新補回。
- **不支援部分難度拆補**：譜面比對以「任一難度 MD5 重疊即視為該套譜面已存在」為準，不會針對同一譜面集補齊缺少的單一難度。
- **Stable 需手動重新整理**：透過硬連結新增至 `Songs/` 的譜面，若開啟 Stable 後未立即出現在選歌清單，需於選歌畫面按 `F5` 重新整理資料庫。
- **超大量單圖重播延後**：新譜面與其對應重播預設會在同一次 `--launch lazer` 同批匯入；僅在單一新譜面集的重播數超過單批上限（預設 39 筆）或找不到對應譜面時，超額重播會暫緩至下次啟動補齊。
