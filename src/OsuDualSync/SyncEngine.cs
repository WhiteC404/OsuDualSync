using System.Diagnostics;
using System.IO.Compression;

namespace OsuDualSync;

public sealed class SyncPlan
{
    public List<LazerBeatmapSetInfo> LazerSetsToHardlinkToStable { get; } = new();
    public List<(string FolderName, string FullPath, int DiffCount)> StableFoldersToPackForLazer { get; } = new();
    public List<StableReplayHeader> StableReplaysToImportToLazer { get; } = new();
    public int SkippedReplaysWaitingForBeatmap { get; set; }
    public int SkippedReplaysNotInScoresDb { get; set; }
    public int SkippedReplaysAlreadyInLazer { get; set; }

    public int StableCollectionVersion { get; set; }
    public Dictionary<string, HashSet<string>> MergedCollections { get; } = new(StringComparer.Ordinal);
    public int CollectionsAddedToStable { get; set; }
    public int CollectionHashesAddedToStable { get; set; }
    public int CollectionsAddedToLazer { get; set; }
    public int CollectionHashesAddedToLazer { get; set; }
    public List<string> CollectionDiffNotes { get; } = new();
}

public sealed class SyncEngine
{
    private readonly SyncConfig _cfg;

    public SyncEngine(SyncConfig cfg) => _cfg = cfg;

    public static bool IsOsuRunning()
    {
        return Process.GetProcesses().Any(p =>
        {
            try
            {
                return p.ProcessName.Equals("osu!", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
    }

    public SyncPlan Analyze(SyncState state)
    {
        var plan = new SyncPlan();

        string osuDbPath = Path.Combine(_cfg.StableDir, "osu!.db");
        string scoresDbPath = Path.Combine(_cfg.StableDir, "scores.db");
        string collectionDbPath = Path.Combine(_cfg.StableDir, "collection.db");
        string songsDir = Path.Combine(_cfg.StableDir, "Songs");
        string dataRDir = Path.Combine(_cfg.StableDir, "Data", "r");
        string realmPath = Path.Combine(_cfg.LazerDataDir, "client.realm");

        if (!File.Exists(osuDbPath))
            throw new FileNotFoundException($"找不到 stable 資料庫：{osuDbPath}");
        if (!File.Exists(realmPath))
            throw new FileNotFoundException($"找不到 lazer 資料庫：{realmPath}");

        Console.WriteLine("[讀取] Stable osu!.db ...");
        var (osuDbVer, stablePlayer, stableMaps) = StableDb.ReadOsuDb(osuDbPath);
        Console.WriteLine($"       osu!.db 版本 {osuDbVer}（玩家：{stablePlayer}），共 {stableMaps.Count} 個難度。");

        Console.WriteLine("[讀取] Lazer client.realm (唯讀) ...");
        var lazer = LazerDb.ReadSnapshot(realmPath);
        Console.WriteLine($"       Lazer 共 {lazer.BeatmapSets.Count} 套譜面（{lazer.AllBeatmapMd5.Count} 個難度）、{lazer.Scores.Count} 筆成績、{lazer.Collections.Count} 個收藏夾。");

        var stableMd5Set = new HashSet<string>(
            stableMaps.Where(m => !string.IsNullOrEmpty(m.Md5Hash)).Select(m => m.Md5Hash),
            StringComparer.OrdinalIgnoreCase);

        // 1. Lazer -> Stable beatmaps (Hardlink)
        if (_cfg.SyncBeatmapsLazerToStable)
        {
            foreach (var set in lazer.BeatmapSets)
            {
                if (set.Protected) continue; // Skip lazer built-in intro/tutorial maps
                if (set.BeatmapMd5Hashes.Count == 0 || set.Files.Count == 0) continue;

                // If any diff MD5 already exists in stable osu!.db, consider this set already present in stable
                if (set.BeatmapMd5Hashes.Any(h => stableMd5Set.Contains(h)))
                    continue;

                // Also check if we previously hardlinked it and the folder still exists (waiting for F5 in stable)
                if (state.LazerSetToStableFolder.TryGetValue(set.Id.ToString(), out var prevFolder)
                    && Directory.Exists(Path.Combine(songsDir, prevFolder)))
                    continue;

                plan.LazerSetsToHardlinkToStable.Add(set);
            }
        }

        // 2. Stable -> Lazer beatmaps (.osz staging)
        if (_cfg.SyncBeatmapsStableToLazer)
        {
            var stableGroups = stableMaps
                .Where(m => !string.IsNullOrWhiteSpace(m.FolderName))
                .GroupBy(m => m.FolderName, StringComparer.OrdinalIgnoreCase);

            foreach (var grp in stableGroups)
            {
                var fullFolder = Path.Combine(songsDir, grp.Key);
                if (!Directory.Exists(fullFolder)) continue;

                var hashes = grp.Select(g => g.Md5Hash).Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
                if (hashes.Count == 0) continue;

                // If NONE of the difficulties exist in lazer, queue this mapset
                if (!hashes.Any(h => lazer.AllBeatmapMd5.Contains(h)))
                {
                    plan.StableFoldersToPackForLazer.Add((grp.Key, fullFolder, hashes.Count));
                }
            }
        }

        // 3. Stable -> Lazer scores (.osr in Data\r, optionally filtered by scores.db)
        if (_cfg.SyncScoresStableToLazer)
        {
            HashSet<string>? scoreDbReplayMd5 = null;
            HashSet<(string BeatmapMd5, long Ticks)>? scoreDbMapTicks = null;

            if (_cfg.OnlySyncScoresInScoresDb && File.Exists(scoresDbPath))
            {
                var (scoreVer, scoreEntries) = StableDb.ReadScoresDb(scoresDbPath);
                Console.WriteLine($"[讀取] Stable scores.db (版本 {scoreVer})，共 {scoreEntries.Count} 筆本機成績紀錄。");
                scoreDbReplayMd5 = new HashSet<string>(
                    scoreEntries.Where(s => !string.IsNullOrEmpty(s.ReplayMd5)).Select(s => s.ReplayMd5),
                    StringComparer.OrdinalIgnoreCase);
                scoreDbMapTicks = new HashSet<(string, long)>(
                    scoreEntries.Select(s => (s.BeatmapMd5.ToLowerInvariant(), s.TimestampTicks)));
            }

            Console.WriteLine("[讀取] Stable Data\\r 重播檔 ...");
            var stableReplays = StableDb.ScanReplays(dataRDir);
            Console.WriteLine($"       掃描到 {stableReplays.Count} 個有效 .osr 重播檔。");

            var lazerFileHashes = new HashSet<string>(
                lazer.Scores.SelectMany(s => s.FileHashes), StringComparer.OrdinalIgnoreCase);
            var lazerScoreHashes = new HashSet<string>(
                lazer.Scores.Where(s => !string.IsNullOrEmpty(s.ScoreHash)).Select(s => s.ScoreHash),
                StringComparer.OrdinalIgnoreCase);
            var lazerScoresByMap = lazer.Scores
                .GroupBy(s => s.BeatmapMd5, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var rep in stableReplays)
            {
                if (rep.TotalScore <= 0) continue;

                if (scoreDbReplayMd5 != null && scoreDbMapTicks != null)
                {
                    bool inScoresDb = (!string.IsNullOrEmpty(rep.ReplayMd5) && scoreDbReplayMd5.Contains(rep.ReplayMd5))
                                      || scoreDbMapTicks.Contains((rep.BeatmapMd5.ToLowerInvariant(), rep.TimestampTicks));
                    if (!inScoresDb)
                    {
                        plan.SkippedReplaysNotInScoresDb++;
                        continue;
                    }
                }

                // Only import replays whose beatmap already exists in lazer (avoids failed/orphan imports)
                if (!lazer.AllBeatmapMd5.Contains(rep.BeatmapMd5))
                {
                    plan.SkippedReplaysWaitingForBeatmap++;
                    continue;
                }

                // Check deduplication: SHA256 file hash, replay MD5 hash, previously sent, or score signature match
                if (lazerFileHashes.Contains(rep.Sha256)
                    || (!string.IsNullOrEmpty(rep.ReplayMd5) && lazerScoreHashes.Contains(rep.ReplayMd5))
                    || state.SentReplaySha256.Contains(rep.Sha256))
                {
                    plan.SkippedReplaysAlreadyInLazer++;
                    continue;
                }

                bool matchedBySignature = false;
                if (lazerScoresByMap.TryGetValue(rep.BeatmapMd5, out var existingScores))
                {
                    foreach (var ls in existingScores)
                    {
                        bool scoreMatch = ls.LegacyTotalScore == rep.TotalScore || ls.TotalScore == rep.TotalScore;
                        bool comboMatch = ls.MaxCombo == rep.MaxCombo;
                        bool dateMatch = Math.Abs((ls.DateUtc - rep.TimestampUtc).TotalSeconds) <= 3.0;
                        if (scoreMatch && comboMatch && dateMatch)
                        {
                            matchedBySignature = true;
                            break;
                        }
                    }
                }
                if (matchedBySignature)
                {
                    plan.SkippedReplaysAlreadyInLazer++;
                    continue;
                }

                plan.StableReplaysToImportToLazer.Add(rep);
            }
        }

        // 4. Bidirectional Collections union
        if (_cfg.SyncCollectionsLazerToStable || _cfg.SyncCollectionsStableToLazer)
        {
            var (colVer, stableCols) = StableDb.ReadCollectionDb(collectionDbPath);
            plan.StableCollectionVersion = colVer;

            var mergeStats = MergeCollections(
                stableCols,
                lazer.Collections,
                _cfg.SyncCollectionsLazerToStable,
                _cfg.SyncCollectionsStableToLazer);

            foreach (var kv in mergeStats.Merged)
                plan.MergedCollections[kv.Key] = kv.Value;

            plan.CollectionsAddedToStable = mergeStats.AddedToStable;
            plan.CollectionHashesAddedToStable = mergeStats.HashesAddedToStable;
            plan.CollectionsAddedToLazer = mergeStats.AddedToLazer;
            plan.CollectionHashesAddedToLazer = mergeStats.HashesAddedToLazer;

            foreach (var (name, unionSet) in plan.MergedCollections.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                int sCount = stableCols.TryGetValue(name, out var s) ? s.Count : 0;
                int lCount = lazer.Collections.TryGetValue(name, out var l) ? l.Count : 0;
                int addS = _cfg.SyncCollectionsLazerToStable ? unionSet.Count - sCount : 0;
                int addL = _cfg.SyncCollectionsStableToLazer ? unionSet.Count - lCount : 0;
                if (addS > 0 || addL > 0 || (_cfg.SyncCollectionsLazerToStable && !stableCols.ContainsKey(name)) || (_cfg.SyncCollectionsStableToLazer && !lazer.Collections.ContainsKey(name)))
                {
                    plan.CollectionDiffNotes.Add($"[{name}] Stable:{sCount}->{sCount + addS}, Lazer:{lCount}->{lCount + addL}");
                }
            }
        }

        return plan;
    }

    public static (
        Dictionary<string, HashSet<string>> Merged,
        int AddedToStable,
        int HashesAddedToStable,
        int AddedToLazer,
        int HashesAddedToLazer) MergeCollections(
        Dictionary<string, HashSet<string>> stableCols,
        Dictionary<string, HashSet<string>> lazerCols,
        bool syncLazerToStable,
        bool syncStableToLazer)
    {
        var merged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        int addedToStable = 0, hashesAddedToStable = 0;
        int addedToLazer = 0, hashesAddedToLazer = 0;

        var allNames = new HashSet<string>(stableCols.Keys, StringComparer.Ordinal);
        foreach (var k in lazerCols.Keys) allNames.Add(k);

        foreach (var name in allNames)
        {
            stableCols.TryGetValue(name, out var sSet);
            lazerCols.TryGetValue(name, out var lSet);
            sSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var union = new HashSet<string>(sSet, StringComparer.OrdinalIgnoreCase);
            union.UnionWith(lSet);
            merged[name] = union;

            if (syncLazerToStable)
            {
                if (!stableCols.ContainsKey(name)) addedToStable++;
                hashesAddedToStable += union.Count - sSet.Count;
            }

            if (syncStableToLazer)
            {
                if (!lazerCols.ContainsKey(name)) addedToLazer++;
                hashesAddedToLazer += union.Count - lSet.Count;
            }
        }

        return (merged, addedToStable, hashesAddedToStable, addedToLazer, hashesAddedToLazer);
    }

    public void PrintPlanSummary(SyncPlan plan)
    {
        Console.WriteLine("\n================ 同步差異摘要 ================");
        Console.WriteLine($"  1. 譜面 Lazer  -> Stable (NTFS 硬連結) : {plan.LazerSetsToHardlinkToStable.Count} 套");
        Console.WriteLine($"  2. 譜面 Stable -> Lazer  (.osz 匯入)   : {plan.StableFoldersToPackForLazer.Count} 套");

        var replayNotes = new List<string>();
        if (plan.SkippedReplaysAlreadyInLazer > 0)
            replayNotes.Add($"已存在於 Lazer {plan.SkippedReplaysAlreadyInLazer} 筆");
        if (plan.SkippedReplaysWaitingForBeatmap > 0)
            replayNotes.Add($"另有 {plan.SkippedReplaysWaitingForBeatmap} 筆待對應譜面先匯入 lazer 後下次自動補齊");
        if (plan.SkippedReplaysNotInScoresDb > 0)
            replayNotes.Add($"已過濾 {plan.SkippedReplaysNotInScoresDb} 個非 scores.db 本機成績的重播檔");

        Console.WriteLine($"  3. 成績 Stable -> Lazer  (.osr 匯入)   : {plan.StableReplaysToImportToLazer.Count} 筆" +
                          (replayNotes.Count > 0 ? $"（{string.Join("；", replayNotes)}）" : ""));
        Console.WriteLine($"  4. 收藏夾 Lazer  -> Stable             : +{plan.CollectionsAddedToStable} 個資料夾, +{plan.CollectionHashesAddedToStable} 首");
        Console.WriteLine($"  5. 收藏夾 Stable -> Lazer              : +{plan.CollectionsAddedToLazer} 個資料夾, +{plan.CollectionHashesAddedToLazer} 首");
        Console.WriteLine("==============================================\n");
    }

    public List<string> Execute(SyncPlan plan, SyncState state, bool dryRun, bool stageForLazer = true)
    {
        var lazerImportQueue = new List<string>();

        if (dryRun)
        {
            Console.WriteLine("[乾跑模式 Dry-Run] 不會修改任何檔案或資料庫。");
            if (plan.LazerSetsToHardlinkToStable.Count > 0)
            {
                Console.WriteLine("\n  [預覽] Lazer -> Stable 前 10 套譜面：");
                foreach (var s in plan.LazerSetsToHardlinkToStable.Take(10))
                    Console.WriteLine($"    - [{s.OnlineId}] {s.Artist} - {s.Title} ({s.Files.Count} 檔)");
            }
            if (plan.StableFoldersToPackForLazer.Count > 0)
            {
                Console.WriteLine("\n  [預覽] Stable -> Lazer 前 10 套譜面：");
                foreach (var f in plan.StableFoldersToPackForLazer.Take(10))
                    Console.WriteLine($"    - {f.FolderName} ({f.DiffCount} 個難度)");
            }
            if (plan.StableReplaysToImportToLazer.Count > 0)
            {
                Console.WriteLine("\n  [預覽] Stable -> Lazer 前 10 筆重播：");
                foreach (var r in plan.StableReplaysToImportToLazer.Take(10))
                    Console.WriteLine($"    - {Path.GetFileName(r.FilePath)} [{r.PlayerName}] (Score={r.TotalScore}, Combo={r.MaxCombo}, Date={r.TimestampUtc:yyyy-MM-dd})");
            }
            if (plan.CollectionDiffNotes.Count > 0)
            {
                Console.WriteLine("\n  [預覽] 收藏夾合併明細：");
                foreach (var note in plan.CollectionDiffNotes)
                    Console.WriteLine($"    - {note}");
            }
            return lazerImportQueue;
        }

        if (IsOsuRunning())
            throw new InvalidOperationException("偵測到 osu! 正在執行！為保護資料庫安全，請先關閉 osu!stable 與 osu!lazer 再執行同步。");

        // Backup databases before any write
        bool willWriteStableCol = _cfg.SyncCollectionsLazerToStable && (plan.CollectionsAddedToStable > 0 || plan.CollectionHashesAddedToStable > 0);
        bool willWriteLazerCol = _cfg.SyncCollectionsStableToLazer && (plan.CollectionsAddedToLazer > 0 || plan.CollectionHashesAddedToLazer > 0);

        if (willWriteStableCol || willWriteLazerCol)
        {
            CreateDatabaseBackup(willWriteStableCol, willWriteLazerCol);
        }

        // 1. Lazer -> Stable Hardlinks
        if (plan.LazerSetsToHardlinkToStable.Count > 0)
        {
            string songsDir = Path.Combine(_cfg.StableDir, "Songs");
            int hardlinkedFiles = 0, copiedFiles = 0, missingFiles = 0;

            Console.WriteLine($"[執行] 正在透過 NTFS 硬連結同步 {plan.LazerSetsToHardlinkToStable.Count} 套譜面到 Stable ...");
            foreach (var set in plan.LazerSetsToHardlinkToStable)
            {
                string prefix = set.OnlineId > 0 ? set.OnlineId.ToString() : $"lazer_{set.Id.ToString("N")[..8]}";
                string baseName = HardlinkHelper.SanitizeFileName($"{prefix} {set.Artist} - {set.Title}");
                string targetDir = Path.Combine(songsDir, baseName);
                int suffix = 1;
                while (Directory.Exists(targetDir))
                {
                    targetDir = Path.Combine(songsDir, $"{baseName} ({suffix++})");
                }
                Directory.CreateDirectory(targetDir);

                string fullTargetRoot = Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar;
                foreach (var f in set.Files)
                {
                    string src = LazerDb.GetHashedFilePath(_cfg.LazerDataDir, f.FileHash);
                    if (!File.Exists(src))
                    {
                        missingFiles++;
                        continue;
                    }

                    string relativePath = f.Filename.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    string dest = Path.GetFullPath(Path.Combine(targetDir, relativePath));
                    if (!dest.StartsWith(fullTargetRoot, StringComparison.OrdinalIgnoreCase))
                        continue; // path traversal guard

                    if (HardlinkHelper.LinkOrCopy(src, dest)) hardlinkedFiles++;
                    else copiedFiles++;
                }

                state.LazerSetToStableFolder[set.Id.ToString()] = Path.GetFileName(targetDir);
            }

            Console.WriteLine($"       完成！硬連結 {hardlinkedFiles} 檔，備援複製 {copiedFiles} 檔" +
                              (missingFiles > 0 ? $"，缺檔 {missingFiles}" : "") +
                              "。（開啟 Stable 後若新圖未顯示，請按 F5 重新整理）");
        }

        // 2 & 3. Stable -> Lazer (.osz staging & .osr queue)
        if (stageForLazer)
        {
            CleanOldStaging();
            if (plan.StableFoldersToPackForLazer.Count > 0)
            {
                Directory.CreateDirectory(_cfg.StagingDir);
                Console.WriteLine($"[執行] 正在打包 {plan.StableFoldersToPackForLazer.Count} 套 Stable 譜面為 .osz 供 Lazer 匯入 ...");

                foreach (var (folderName, fullPath, _) in plan.StableFoldersToPackForLazer)
                {
                    string baseZip = HardlinkHelper.SanitizeFileName(folderName, 100);
                    string oszPath = Path.Combine(_cfg.StagingDir, baseZip + ".osz");
                    int suffix = 1;
                    while (File.Exists(oszPath))
                    {
                        oszPath = Path.Combine(_cfg.StagingDir, $"{baseZip}_{suffix++}.osz");
                    }

                    ZipFile.CreateFromDirectory(fullPath, oszPath, CompressionLevel.NoCompression, includeBaseDirectory: false);
                    lazerImportQueue.Add(oszPath);
                }
                Console.WriteLine($"       已打包 {lazerImportQueue.Count} 個 .osz 至 {_cfg.StagingDir}");
            }

            if (plan.StableReplaysToImportToLazer.Count > 0)
            {
                Console.WriteLine($"[執行] 已排入 {plan.StableReplaysToImportToLazer.Count} 筆 Stable 重播 (.osr) 供 Lazer 啟動時匯入。");
                foreach (var rep in plan.StableReplaysToImportToLazer)
                {
                    lazerImportQueue.Add(rep.FilePath);
                }
            }
        }

        // 4. Collections Lazer -> Stable
        if (willWriteStableCol)
        {
            string colDbPath = Path.Combine(_cfg.StableDir, "collection.db");
            StableDb.WriteCollectionDb(colDbPath, plan.StableCollectionVersion, plan.MergedCollections);
            Console.WriteLine($"[執行] 已更新 Stable collection.db（+{plan.CollectionsAddedToStable} 資料夾, +{plan.CollectionHashesAddedToStable} 首）。");
        }

        // 5. Collections Stable -> Lazer
        if (willWriteLazerCol)
        {
            string realmPath = Path.Combine(_cfg.LazerDataDir, "client.realm");
            var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(realmPath, plan.MergedCollections);
            Console.WriteLine($"[執行] 已安全寫入 Lazer client.realm 收藏夾（+{addedCols} 資料夾, +{addedHashes} 首）。");
        }

        state.Save(_cfg.StateFile);
        return lazerImportQueue;
    }

    public void LaunchStable()
    {
        Console.WriteLine($"[啟動] 正在啟動 osu!stable：{_cfg.StableExe}");
        Process.Start(new ProcessStartInfo
        {
            FileName = _cfg.StableExe,
            WorkingDirectory = _cfg.StableDir,
            UseShellExecute = true,
        });
    }

    public void LaunchLazer(List<string> importFiles, SyncState state, SyncPlan plan)
    {
        Console.WriteLine($"[啟動] 正在啟動 osu!lazer：{_cfg.LazerExe}");
        if (importFiles.Count == 0)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _cfg.LazerExe,
                WorkingDirectory = Path.GetDirectoryName(_cfg.LazerExe),
                UseShellExecute = true,
            });
            return;
        }

        // Split into safe CLI batches (<16,000 chars and <= MaxLazerCliBatchFiles per batch)
        var batches = BuildCliBatches(importFiles, _cfg.MaxLazerCliBatchFiles, 16000);
        Console.WriteLine($"       將分 {batches.Count} 批把 {importFiles.Count} 個檔案傳遞給 osu!lazer 自動匯入...");

        for (int i = 0; i < batches.Count; i++)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _cfg.LazerExe,
                WorkingDirectory = Path.GetDirectoryName(_cfg.LazerExe),
                UseShellExecute = false,
            };
            foreach (var f in batches[i])
                psi.ArgumentList.Add(f);

            Process.Start(psi);
            Console.WriteLine($"       已送出第 {i + 1}/{batches.Count} 批（{batches[i].Count} 檔）");

            if (i < batches.Count - 1)
            {
                int waitSec = i == 0 ? _cfg.LazerIpcWaitSeconds : 2;
                Thread.Sleep(waitSec * 1000);
            }
        }

        // Mark replays as sent so repeated launches don't keep resending failed/duplicate replays
        foreach (var rep in plan.StableReplaysToImportToLazer)
            state.SentReplaySha256.Add(rep.Sha256);
        state.Save(_cfg.StateFile);
    }

    public static List<List<string>> BuildCliBatches(List<string> files, int maxCount, int maxChars)
    {
        var batches = new List<List<string>>();
        var current = new List<string>();
        int charLen = 0;

        foreach (var f in files)
        {
            int addLen = f.Length + 3;
            if (current.Count > 0 && (current.Count >= maxCount || charLen + addLen > maxChars))
            {
                batches.Add(current);
                current = new List<string>();
                charLen = 0;
            }
            current.Add(f);
            charLen += addLen;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    private void CleanOldStaging()
    {
        if (!Directory.Exists(_cfg.StagingDir)) return;
        foreach (var f in Directory.EnumerateFiles(_cfg.StagingDir, "*.osz"))
        {
            try { File.Delete(f); } catch { }
        }
    }

    private void CreateDatabaseBackup(bool backupStableCol, bool backupLazerRealm)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string slotDir = Path.Combine(_cfg.BackupDir, stamp);
        Directory.CreateDirectory(slotDir);

        if (backupStableCol)
        {
            string colDb = Path.Combine(_cfg.StableDir, "collection.db");
            if (File.Exists(colDb))
                File.Copy(colDb, Path.Combine(slotDir, "collection.db"), overwrite: true);
        }

        if (backupLazerRealm)
        {
            string realmPath = Path.Combine(_cfg.LazerDataDir, "client.realm");
            if (File.Exists(realmPath))
                File.Copy(realmPath, Path.Combine(slotDir, "client.realm"), overwrite: true);
        }

        Console.WriteLine($"[備份] 已建立資料庫備份：{slotDir}");

        // Prune old backups
        var dirs = new DirectoryInfo(_cfg.BackupDir)
            .GetDirectories()
            .OrderByDescending(d => d.Name, StringComparer.Ordinal)
            .Skip(_cfg.MaxBackupsToKeep)
            .ToList();
        foreach (var old in dirs)
        {
            try { old.Delete(true); } catch { }
        }
    }
}
