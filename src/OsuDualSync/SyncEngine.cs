using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OsuDualSync;

public sealed record StableFolderToPack(
    string FolderName,
    string FullPath,
    int DiffCount,
    List<string> BeatmapMd5Hashes);

public sealed record LazerImportGroup(
    string? BeatmapOszPath,
    List<string> ReplayPaths);

public sealed class SyncPlan
{
    public List<LazerBeatmapSetInfo> LazerSetsToHardlinkToStable { get; } = new();
    public List<StableFolderToPack> StableFoldersToPackForLazer { get; } = new();
    public List<StableReplayHeader> StableReplaysToImportToLazer { get; } = new();
    public int SkippedReplaysWaitingForBeatmap { get; set; }
    public int SkippedReplaysNotInScoresDb { get; set; }
    public int SkippedReplaysAlreadyInLazer { get; set; }
    public int SkippedReplaysUnverifiedSent { get; set; }
    public int RetryingReplaysCount { get; set; }
    public int ReplaysPairedWithNewBeatmaps { get; set; }
    public HashSet<string> VerifiedReplaySha256InLazer { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<StableReplayHeader> UnverifiedSentReplays { get; } = new();
    public Dictionary<string, List<StableReplayHeader>> ReplaysByQueuedFolder { get; } = new(HardlinkHelper.PathComparer);
    public Dictionary<string, string> PackedFolderOszPaths { get; } = new(HardlinkHelper.PathComparer);

    public int StableCollectionVersion { get; set; }
    public Dictionary<string, HashSet<string>> MergedCollections { get; } = new(StringComparer.Ordinal);
    public int CollectionsAddedToStable { get; set; }
    public int CollectionHashesAddedToStable { get; set; }
    public int CollectionsAddedToLazer { get; set; }
    public int CollectionHashesAddedToLazer { get; set; }
    public List<string> CollectionDiffNotes { get; } = new();

    public int StableBeatmapDiffCount { get; set; }
    public int LazerBeatmapSetCount { get; set; }
    public int LazerBeatmapDiffCount { get; set; }
    public int LazerScoreCount { get; set; }
    public int LazerCollectionCount { get; set; }
    public string StablePlayerName { get; set; } = string.Empty;

    public bool HasAnyChanges =>
        LazerSetsToHardlinkToStable.Count > 0 ||
        StableFoldersToPackForLazer.Count > 0 ||
        StableReplaysToImportToLazer.Count > 0 ||
        CollectionsAddedToStable > 0 ||
        CollectionHashesAddedToStable > 0 ||
        CollectionsAddedToLazer > 0 ||
        CollectionHashesAddedToLazer > 0;
}

public sealed class SyncEngine
{
    private static readonly Regex BackupSlotDirPattern = new(@"^\d{8}_\d{6}_\d{3}(_\d{3})?$", RegexOptions.Compiled);

    private readonly SyncConfig _cfg;
    private readonly Action<string> _log;
    private readonly Action<string, double?>? _progress;

    public SyncEngine(SyncConfig cfg, Action<string>? log = null, Action<string, double?>? progress = null)
    {
        _cfg = cfg;
        _log = log ?? Console.WriteLine;
        _progress = progress;
    }

    private void Log(string message) => _log(message);
    private void ReportProgress(string status, double? ratio = null) => _progress?.Invoke(status, ratio);

    private void EnsureOsuNotRunning()
    {
        if (IsOsuRunning(_cfg))
            throw new InvalidOperationException("偵測到 osu! 正在執行！為保護資料庫安全，請先關閉 osu!stable 與 osu!lazer 再執行同步。");
    }

    private IDisposable AcquireSyncMutex()
    {
        string normStable = NormalizePathForMutex(_cfg.StableDir);
        string normLazer = NormalizePathForMutex(_cfg.LazerDataDir);
        string keyMaterial = (normStable.Length > 0 || normLazer.Length > 0)
            ? $"{normStable}|{normLazer}"
            : NormalizePathForMutex(_cfg.StateFile);

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)))[..16];
        string mutexName = $"OsuDualSync_Lock_{hash}";
        if (OperatingSystem.IsWindows()) mutexName = @"Local\" + mutexName;

        var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                throw new InvalidOperationException("偵測到另一個 OsuDualSync 正在執行同步作業，請稍候完成後再試。");
            }

            return new MutexLease(mutex);
        }
        catch
        {
            if (acquired)
                try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.LPUTF8Str)]
    private static extern string? RealPath(string path, IntPtr buffer);

    private static string NormalizePathForMutex(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (OperatingSystem.IsLinux())
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (RealPath(full, IntPtr.Zero) is string resolved)
                return resolved;

            // The state file may not exist on the first launch.
            const int ENOENT = 2;
            if (Marshal.GetLastPInvokeError() == ENOENT && Path.GetDirectoryName(full) is string parent
                && RealPath(parent, IntPtr.Zero) is string realParent)
                return Path.Combine(realParent, Path.GetFileName(full));

            throw new IOException($"無法解析同步鎖定路徑：{full}");
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToLowerInvariant();
        }
        catch
        {
            return path.Trim().ToLowerInvariant();
        }
    }

    private sealed class MutexLease : IDisposable
    {
        private Mutex? _mutex;
        public MutexLease(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            var m = Interlocked.Exchange(ref _mutex, null);
            if (m == null) return;
            try { m.ReleaseMutex(); } catch { }
            m.Dispose();
        }
    }

    private static bool TryResolveContainedPath(
        string baseDir,
        string fullBaseRootWithSep,
        string relativePath,
        out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                relativePath = relativePath.Replace('\\', '/');
                if (Path.IsPathRooted(relativePath) || (relativePath.Length > 1 && relativePath[1] == ':'))
                    return false;
            }
            string resolved = Path.GetFullPath(Path.Combine(baseDir, relativePath))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!resolved.StartsWith(fullBaseRootWithSep, HardlinkHelper.PathComparison))
                return false;
            fullPath = resolved;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static HashSet<string> GetMonitoredOsuProcessNames(SyncConfig? cfg = null)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "osu!" };
        if (OperatingSystem.IsLinux())
            names.UnionWith(["osu!.exe", "osu.AppImage", "osu-wine", "osu-lazer"]);
        if (cfg != null)
        {
            AddExeProcessName(names, cfg.StableExe);
            AddExeProcessName(names, cfg.LazerExe);
        }
        return names;

        static void AddExeProcessName(HashSet<string> target, string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return;
            string fileName = Path.GetFileName(exePath.Trim().Replace('\\', '/'));
            if (OperatingSystem.IsLinux() && fileName.Length > 0)
                target.Add(fileName);
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (!string.IsNullOrWhiteSpace(name))
                target.Add(name);
        }
    }

    public static bool IsOsuRunning(SyncConfig? cfg = null)
    {
        int currentPid = Environment.ProcessId;
        foreach (var procName in GetMonitoredOsuProcessNames(cfg))
        {
            Process[] procs = Array.Empty<Process>();
            try
            {
                procs = Process.GetProcessesByName(procName);
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.Id != currentPid)
                            return true;
                    }
                    catch
                    {
                        // Process exited between enumeration and inspection
                    }
                }
            }
            catch
            {
                // Ignore query failure for an individual process name
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        return false;
    }

    public static void RunRealmWriteCopyVerification(SyncConfig cfg, Action<string>? log = null)
    {
        Action<string> write = log ?? Console.WriteLine;
        write("[驗證] 複製 client.realm 到暫存檔測試動態收藏夾寫入...");
        string src = Path.Combine(cfg.LazerDataDir, "client.realm");
        if (!File.Exists(src))
            throw new FileNotFoundException($"找不到 lazer 資料庫：{src}", src);

        string tmp = Path.Combine(Path.GetTempPath(), $"osudualsync_writetest_{Guid.NewGuid():N}.realm");
        File.Copy(src, tmp, overwrite: true);
        try
        {
            var schemaBefore = LazerDb.ProbeOnDiskSchemaVersion(tmp);
            if (schemaBefore is null)
                throw new InvalidOperationException("無法透過探針讀取寫入前的 client.realm SchemaVersion（可能因 Realm 套件內部 API 變更），驗證失敗！");

            var before = LazerDb.ReadSnapshot(tmp);
            var (_, stableCols) = StableDb.ReadCollectionDb(Path.Combine(cfg.StableDir, "collection.db"));
            var merged = MergeCollections(stableCols, before.Collections, true, true).Merged;

            write($"       寫入前 SchemaVersion = {schemaBefore.Value}, Collections = {before.Collections.Count}");

            var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(tmp, merged);

            string? syntheticProbeCol = null;
            string? syntheticProbeMd5 = null;
            if (addedCols == 0 && addedHashes == 0)
            {
                syntheticProbeCol = $"__OsuDualSync_WriteProbe_{Guid.NewGuid():N}";
                syntheticProbeMd5 = Guid.NewGuid().ToString("N");
                var probeMerged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
                {
                    [syntheticProbeCol] = new(StringComparer.OrdinalIgnoreCase) { syntheticProbeMd5 }
                };
                var (probeCols, probeHashes) = LazerDb.MergeCollectionsToRealm(tmp, probeMerged);
                if (probeCols != 1 || probeHashes != 1)
                    throw new InvalidOperationException($"暫存副本合成探針寫入異常：預期 +1 收藏夾/+1 首，實際 +{probeCols}/+{probeHashes}。");
                write($"[驗證結果] 雙邊收藏夾原本已一致，已於暫存副本執行合成探針寫入（+{probeCols} 個收藏夾, +{probeHashes} 首）。");
            }
            else
            {
                write($"[驗證結果] 寫入暫存副本成功：+{addedCols} 個收藏夾, +{addedHashes} 首。");
            }

            var schemaAfter = LazerDb.ProbeOnDiskSchemaVersion(tmp);
            if (schemaAfter is null)
                throw new InvalidOperationException("無法透過探針讀取寫入後的 client.realm SchemaVersion（可能因 Realm 套件內部 API 變更），驗證失敗！");

            var after = LazerDb.ReadSnapshot(tmp);

            write($"           寫入後 SchemaVersion = {schemaAfter.Value}");
            write($"           重開驗證：BeatmapSet={after.BeatmapSets.Count}, Score={after.Scores.Count}, Collections={after.Collections.Count}");

            if (schemaBefore != schemaAfter)
                throw new InvalidOperationException($"SchemaVersion 發生非預期變化：{schemaBefore} -> {schemaAfter}！");
            if (before.BeatmapSets.Count != after.BeatmapSets.Count || before.Scores.Count != after.Scores.Count)
                throw new InvalidOperationException("BeatmapSet 或 Score 數量在寫入後發生異常變動！");
            if (syntheticProbeCol != null && syntheticProbeMd5 != null)
            {
                if (!after.Collections.TryGetValue(syntheticProbeCol, out var probeSet) || !probeSet.Contains(syntheticProbeMd5))
                    throw new InvalidOperationException("暫存副本合成探針寫入後重開未讀回預期收藏夾資料，驗證失敗！");
            }

            write("[驗證通過] SchemaVersion 與所有資料表紀錄完全一致，未破壞資料庫結構。");
        }
        finally
        {
            foreach (var ext in new[] { "", ".lock", ".note" })
            {
                var p = tmp + ext;
                if (File.Exists(p)) try { File.Delete(p); } catch { }
            }
            var mgmt = tmp + ".management";
            if (Directory.Exists(mgmt)) try { Directory.Delete(mgmt, true); } catch { }
        }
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

        ReportProgress("正在讀取 Stable 資料庫...", 0.15);
        Log("[讀取] Stable osu!.db ...");
        var (osuDbVer, stablePlayer, stableMaps) = StableDb.ReadOsuDb(osuDbPath);
        plan.StableBeatmapDiffCount = stableMaps.Count;
        plan.StablePlayerName = stablePlayer;
        Log($"       osu!.db 版本 {osuDbVer}（玩家：{stablePlayer}），共 {stableMaps.Count} 個難度。");

        ReportProgress("正在讀取 Lazer 資料庫...", 0.40);
        Log("[讀取] Lazer client.realm (唯讀) ...");
        var lazer = LazerDb.ReadSnapshot(realmPath);
        plan.LazerBeatmapSetCount = lazer.BeatmapSets.Count;
        plan.LazerBeatmapDiffCount = lazer.AllBeatmapMd5.Count;
        plan.LazerScoreCount = lazer.Scores.Count;
        plan.LazerCollectionCount = lazer.Collections.Count;
        Log($"       Lazer 共 {lazer.BeatmapSets.Count} 套譜面（{lazer.AllBeatmapMd5.Count} 個難度）、{lazer.Scores.Count} 筆成績、{lazer.Collections.Count} 個收藏夾。");

        var stableMd5Set = new HashSet<string>(
            stableMaps.Where(m => !string.IsNullOrEmpty(m.Md5Hash)).Select(m => m.Md5Hash),
            StringComparer.OrdinalIgnoreCase);
        var stableOnlineSetIds = new HashSet<int>(
            stableMaps.Where(m => m.BeatmapSetId > 0).Select(m => m.BeatmapSetId));
        var lazerOnlineSetIds = new HashSet<int>(
            lazer.BeatmapSets.Where(s => s.OnlineId > 0).Select(s => s.OnlineId));

        string fullSongsRoot = Path.GetFullPath(songsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        ReportProgress("正在比對譜面差異...", 0.60);
        // 1. Lazer -> Stable beatmaps (Hardlink or .osz)
        if (_cfg.SyncBeatmapsLazerToStable)
        {
            foreach (var set in lazer.BeatmapSets)
            {
                if (set.Protected) continue; // Skip lazer built-in intro/tutorial maps
                if (set.BeatmapMd5Hashes.Count == 0 || set.Files.Count == 0) continue;

                // If any diff MD5 or positive OnlineID already exists in stable osu!.db, consider this set already present
                if (IsLazerSetPresentInStable(set.OnlineId, set.BeatmapMd5Hashes, stableOnlineSetIds, stableMd5Set))
                    continue;

                // Also check if we previously synced it (folder for Hardlink or .osz file for Osz mode) and it still exists
                if (state.LazerSetToStableFolder.TryGetValue(set.Id.ToString(), out var prevEntry)
                    && !string.IsNullOrWhiteSpace(prevEntry))
                {
                    if (TryResolveContainedPath(songsDir, fullSongsRoot, prevEntry, out var prevPath)
                        && (Directory.Exists(prevPath) || File.Exists(prevPath)))
                        continue;
                }

                if (!SkipOversizedSet(set, _log))
                    plan.LazerSetsToHardlinkToStable.Add(set);
            }
        }

        // 2. Stable -> Lazer beatmaps (.osz staging)
        var queuedMd5ToFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_cfg.SyncBeatmapsStableToLazer)
        {
            var stableGroups = stableMaps
                .Where(m => !string.IsNullOrWhiteSpace(m.FolderName))
                .GroupBy(m => m.FolderName, HardlinkHelper.PathComparer);

            var queuedOnlineSetIds = new HashSet<int>();
            foreach (var grp in stableGroups)
            {
                if (!TryResolveContainedPath(songsDir, fullSongsRoot, grp.Key, out var fullFolder))
                    continue; // path traversal / invalid path guard
                if (!Directory.Exists(fullFolder)) continue;

                var hashes = grp.Select(g => g.Md5Hash).Where(h => !string.IsNullOrEmpty(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (hashes.Count == 0) continue;

                var setIds = grp.Select(g => g.BeatmapSetId).Where(id => id > 0).Distinct().ToList();

                // Skip if any diff MD5 or positive BeatmapSetId already exists in lazer (or already queued in this batch)
                if (IsStableFolderPresentInLazer(setIds, hashes, lazerOnlineSetIds, lazer.AllBeatmapMd5))
                    continue;
                if (setIds.Any(id => queuedOnlineSetIds.Contains(id)))
                    continue;

                // ZipFile follows symlinks. Allow a relocated Songs root, but never pack links below it.
                if (OperatingSystem.IsLinux() && ContainsSymlinks(fullFolder, fullSongsRoot))
                {
                    Log($"[略過] 譜面目錄包含符號連結：{grp.Key}");
                    continue;
                }

                foreach (var id in setIds) queuedOnlineSetIds.Add(id);
                plan.StableFoldersToPackForLazer.Add(new StableFolderToPack(grp.Key, fullFolder, hashes.Count, hashes));
                foreach (var h in hashes)
                    queuedMd5ToFolder.TryAdd(h, grp.Key);
            }
        }

        // 3. Stable -> Lazer scores (.osr in Data\r, optionally filtered by scores.db)
        if (_cfg.SyncScoresStableToLazer)
        {
            ReportProgress("正在掃描本機重播與成績...", 0.78);
            HashSet<string>? scoreDbReplayMd5 = null;
            HashSet<(string BeatmapMd5, long Ticks)>? scoreDbMapTicks = null;

            if (_cfg.OnlySyncScoresInScoresDb && File.Exists(scoresDbPath))
            {
                var (scoreVer, scoreEntries) = StableDb.ReadScoresDb(scoresDbPath);
                Log($"[讀取] Stable scores.db (版本 {scoreVer})，共 {scoreEntries.Count} 筆本機成績紀錄。");
                scoreDbReplayMd5 = new HashSet<string>(
                    scoreEntries.Where(s => !string.IsNullOrEmpty(s.ReplayMd5)).Select(s => s.ReplayMd5),
                    StringComparer.OrdinalIgnoreCase);
                scoreDbMapTicks = new HashSet<(string, long)>(
                    scoreEntries.Select(s => (s.BeatmapMd5.ToLowerInvariant(), s.TimestampTicks)));
            }

            Log($"[讀取] Stable {Path.Combine("Data", "r")} 重播檔 ...");
            var stableReplays = StableDb.ScanReplays(dataRDir);
            Log($"       掃描到 {stableReplays.Count} 個有效 .osr 重播檔。");

            var lazerFileHashes = new HashSet<string>(
                lazer.Scores.SelectMany(s => s.FileHashes), StringComparer.OrdinalIgnoreCase);
            var lazerScoreHashes = new HashSet<string>(
                lazer.Scores.Where(s => !string.IsNullOrEmpty(s.ScoreHash)).Select(s => s.ScoreHash),
                StringComparer.OrdinalIgnoreCase);
            var lazerScoresByMap = lazer.Scores
                .GroupBy(s => s.BeatmapMd5, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            int maxSendAttempts = Math.Max(1, _cfg.MaxReplaySendAttempts);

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

                // Import replays whose beatmap already exists in lazer OR is queued for .osz import in this same run
                bool beatmapInLazer = lazer.AllBeatmapMd5.Contains(rep.BeatmapMd5);
                string? pairedFolder = (!beatmapInLazer && queuedMd5ToFolder.TryGetValue(rep.BeatmapMd5, out var folderKey))
                    ? folderKey
                    : null;

                if (!beatmapInLazer && pairedFolder == null)
                {
                    plan.SkippedReplaysWaitingForBeatmap++;
                    continue;
                }

                // Check real database deduplication first: file SHA-256, Score.Hash (SHA-256 or MD5), or score signature match
                if (IsReplayPresentInLazer(rep, lazerFileHashes, lazerScoreHashes, lazerScoresByMap))
                {
                    plan.SkippedReplaysAlreadyInLazer++;
                    plan.VerifiedReplaySha256InLazer.Add(rep.Sha256);
                    continue;
                }

                // Not found in client.realm: allow automatic retry up to MaxReplaySendAttempts instead of permanently masking failures
                int prevAttempts = state.GetReplaySendAttempts(rep.Sha256);
                if (prevAttempts >= maxSendAttempts)
                {
                    plan.SkippedReplaysUnverifiedSent++;
                    plan.UnverifiedSentReplays.Add(rep);
                    continue;
                }
                if (prevAttempts > 0)
                {
                    plan.RetryingReplaysCount++;
                }

                plan.StableReplaysToImportToLazer.Add(rep);
                if (pairedFolder != null)
                {
                    plan.ReplaysPairedWithNewBeatmaps++;
                    if (!plan.ReplaysByQueuedFolder.TryGetValue(pairedFolder, out var pairedList))
                    {
                        pairedList = new List<StableReplayHeader>();
                        plan.ReplaysByQueuedFolder[pairedFolder] = pairedList;
                    }
                    pairedList.Add(rep);
                }
            }
        }

        // 4. Bidirectional Collections union
        if (_cfg.SyncCollectionsLazerToStable || _cfg.SyncCollectionsStableToLazer)
        {
            ReportProgress("正在比對雙邊收藏夾...", 0.92);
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
                bool syncThisToLazer = _cfg.SyncCollectionsStableToLazer && !string.IsNullOrWhiteSpace(name);
                int addS = _cfg.SyncCollectionsLazerToStable ? unionSet.Count - sCount : 0;
                int addL = syncThisToLazer ? unionSet.Count - lCount : 0;
                if (addS > 0 || addL > 0 || (_cfg.SyncCollectionsLazerToStable && !stableCols.ContainsKey(name)) || (syncThisToLazer && !lazer.Collections.ContainsKey(name)))
                {
                    plan.CollectionDiffNotes.Add($"[{name}] Stable:{sCount}->{sCount + addS}, Lazer:{lCount}->{lCount + addL}");
                }
            }
        }

        ReportProgress("掃描完成", 1.0);
        return plan;
    }

    private static bool SkipOversizedSet(LazerBeatmapSetInfo set, Action<string>? log)
    {
        if (!OperatingSystem.IsLinux()) return false;
        foreach (var file in set.Files)
        {
            // Sanitizing Windows device names can add a one-byte prefix.
            if (Encoding.UTF8.GetByteCount(file.Filename) < 255) continue;
            HardlinkHelper.TrySanitizeRelativePath(file.Filename, out _, out bool tooLong);
            if (!tooLong) continue;
            log?.Invoke($"[略過] 譜面 [{set.OnlineId}] {set.Artist} - {set.Title} 的檔名或目錄名超過 255 個 UTF-8 位元組：{file.Filename}");
            return true;
        }
        return false;
    }

    private static bool IsUsableLazerSource(string lazerDataDir, string source)
    {
        if (!File.Exists(source)) return false;
        if (!OperatingSystem.IsLinux()) return true;

        // Allow an alias for LazerDataDir itself, but no links in its hashed file tree.
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lazerDataDir));
        for (string? part = Path.GetFullPath(source); part != root; part = Path.GetDirectoryName(part))
            if (part == null || File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                return false;
        return true;
    }

    private static bool ContainsSymlinks(string folder, string songsRoot)
    {
        var directory = new DirectoryInfo(folder);
        for (var current = directory; current != null && current.FullName.Length >= songsRoot.Length; current = current.Parent)
            if (current.LinkTarget != null) return true;

        return directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .Any(entry => (entry.Attributes & FileAttributes.ReparsePoint) != 0);
    }

    public static bool IsReplayPresentInLazer(
        StableReplayHeader rep,
        HashSet<string> lazerFileHashes,
        HashSet<string> lazerScoreHashes,
        Dictionary<string, List<LazerScoreInfo>> lazerScoresByMap)
    {
        if (lazerFileHashes.Contains(rep.Sha256)
            || lazerScoreHashes.Contains(rep.Sha256)
            || (!string.IsNullOrEmpty(rep.ReplayMd5) && lazerScoreHashes.Contains(rep.ReplayMd5)))
        {
            return true;
        }

        if (lazerScoresByMap.TryGetValue(rep.BeatmapMd5, out var existingScores))
        {
            foreach (var ls in existingScores)
            {
                bool scoreMatch = ls.LegacyTotalScore == rep.TotalScore || ls.TotalScore == rep.TotalScore;
                bool comboMatch = ls.MaxCombo == rep.MaxCombo;
                bool dateMatch = Math.Abs((ls.DateUtc - rep.TimestampUtc).TotalSeconds) <= 3.0;
                if (scoreMatch && comboMatch && dateMatch)
                    return true;
            }
        }

        return false;
    }

    public static bool IsLazerSetPresentInStable(
        int lazerOnlineSetId,
        IEnumerable<string> lazerMd5Hashes,
        HashSet<int> stableOnlineSetIds,
        HashSet<string> stableMd5Set)
    {
        if (lazerOnlineSetId > 0 && stableOnlineSetIds.Contains(lazerOnlineSetId))
            return true;
        return lazerMd5Hashes.Any(h => stableMd5Set.Contains(h));
    }

    public static bool IsStableFolderPresentInLazer(
        IEnumerable<int> stableOnlineSetIds,
        IEnumerable<string> stableMd5Hashes,
        HashSet<int> lazerOnlineSetIds,
        HashSet<string> lazerMd5Set)
    {
        if (stableOnlineSetIds.Any(id => id > 0 && lazerOnlineSetIds.Contains(id)))
            return true;
        return stableMd5Hashes.Any(h => lazerMd5Set.Contains(h));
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

            if (syncStableToLazer && !string.IsNullOrWhiteSpace(name))
            {
                if (!lazerCols.ContainsKey(name)) addedToLazer++;
                hashesAddedToLazer += union.Count - lSet.Count;
            }
        }

        return (merged, addedToStable, hashesAddedToStable, addedToLazer, hashesAddedToLazer);
    }

    private static string HardlinkLabel => OperatingSystem.IsWindows() ? "NTFS 硬連結" : "硬連結";

    public void PrintPlanSummary(SyncPlan plan)
    {
        string modeLabel = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz
            ? ".osz 自動匯入"
            : HardlinkLabel;

        Log("\n================ 同步差異摘要 ================");
        Log($"  1. 譜面 Lazer  -> Stable ({modeLabel}) : {plan.LazerSetsToHardlinkToStable.Count} 套");
        Log($"  2. 譜面 Stable -> Lazer  (.osz 匯入)   : {plan.StableFoldersToPackForLazer.Count} 套");

        var replayNotes = new List<string>();
        if (plan.ReplaysPairedWithNewBeatmaps > 0)
            replayNotes.Add($"其中 {plan.ReplaysPairedWithNewBeatmaps} 筆將隨本輪新譜面同批匯入");
        if (plan.RetryingReplaysCount > 0)
            replayNotes.Add($"其中 {plan.RetryingReplaysCount} 筆為前次未入庫自動重試");
        if (plan.SkippedReplaysAlreadyInLazer > 0)
            replayNotes.Add($"已存在於 Lazer {plan.SkippedReplaysAlreadyInLazer} 筆");
        if (plan.SkippedReplaysUnverifiedSent > 0)
            replayNotes.Add($"另有 {plan.SkippedReplaysUnverifiedSent} 筆曾多次送出但未在 Lazer 查到（可用 --reset-sent-replays 重試）");
        if (plan.SkippedReplaysWaitingForBeatmap > 0)
            replayNotes.Add($"另有 {plan.SkippedReplaysWaitingForBeatmap} 筆找不到對應譜面暫緩");
        if (plan.SkippedReplaysNotInScoresDb > 0)
            replayNotes.Add($"已過濾 {plan.SkippedReplaysNotInScoresDb} 個非 scores.db 本機成績的重播檔");

        Log($"  3. 成績 Stable -> Lazer  (.osr 匯入)   : {plan.StableReplaysToImportToLazer.Count} 筆" +
            (replayNotes.Count > 0 ? $"（{string.Join("；", replayNotes)}）" : ""));
        Log($"  4. 收藏夾 Lazer  -> Stable             : +{plan.CollectionsAddedToStable} 個資料夾, +{plan.CollectionHashesAddedToStable} 首");
        Log($"  5. 收藏夾 Stable -> Lazer              : +{plan.CollectionsAddedToLazer} 個資料夾, +{plan.CollectionHashesAddedToLazer} 首");
        Log("==============================================\n");
    }

    public List<string> Execute(SyncPlan plan, SyncState state, bool dryRun, bool stageForLazer = true)
    {
        var lazerImportQueue = new List<string>();

        if (dryRun)
        {
            Log("[乾跑模式 Dry-Run] 不會修改任何檔案或資料庫。");
            if (plan.LazerSetsToHardlinkToStable.Count > 0)
            {
                Log("\n  [預覽] Lazer -> Stable 前 10 套譜面：");
                foreach (var s in plan.LazerSetsToHardlinkToStable.Take(10))
                    Log($"    - [{s.OnlineId}] {s.Artist} - {s.Title} ({s.Files.Count} 檔)");
            }
            if (plan.StableFoldersToPackForLazer.Count > 0)
            {
                Log("\n  [預覽] Stable -> Lazer 前 10 套譜面：");
                foreach (var f in plan.StableFoldersToPackForLazer.Take(10))
                    Log($"    - {f.FolderName} ({f.DiffCount} 個難度)");
            }
            if (plan.StableReplaysToImportToLazer.Count > 0)
            {
                Log("\n  [預覽] Stable -> Lazer 前 10 筆重播：");
                foreach (var r in plan.StableReplaysToImportToLazer.Take(10))
                    Log($"    - {Path.GetFileName(r.FilePath)} [{r.PlayerName}] (Score={r.TotalScore}, Combo={r.MaxCombo}, Date={r.TimestampUtc:yyyy-MM-dd})");
            }
            if (plan.UnverifiedSentReplays.Count > 0)
            {
                Log("\n  [注意] 曾送出但未在 Lazer 查到的前 10 筆重播（已達自動重試上限）：");
                foreach (var r in plan.UnverifiedSentReplays.Take(10))
                    Log($"    - {Path.GetFileName(r.FilePath)} [{r.PlayerName}] (Score={r.TotalScore}, Combo={r.MaxCombo}, Date={r.TimestampUtc:yyyy-MM-dd})");
            }
            if (plan.CollectionDiffNotes.Count > 0)
            {
                Log("\n  [預覽] 收藏夾合併明細：");
                foreach (var note in plan.CollectionDiffNotes)
                    Log($"    - {note}");
            }
            return lazerImportQueue;
        }

        using var syncLock = AcquireSyncMutex();
        EnsureOsuNotRunning();

        // Reclaim stale .osz files from previous runs whenever osu! is closed (including --launch stable)
        CleanOldStaging();

        // Backup databases before any write
        bool willWriteStableCol = _cfg.SyncCollectionsLazerToStable && (plan.CollectionsAddedToStable > 0 || plan.CollectionHashesAddedToStable > 0);
        bool willWriteLazerCol = _cfg.SyncCollectionsStableToLazer && (plan.CollectionsAddedToLazer > 0 || plan.CollectionHashesAddedToLazer > 0);

        if (willWriteStableCol || willWriteLazerCol)
        {
            ReportProgress("正在備份資料庫...", 0.10);
            CreateDatabaseBackup(willWriteStableCol, willWriteLazerCol);
        }

        bool stateDirty = false;
        bool succeeded = false;
        try
        {
            // 1. Lazer -> Stable beatmaps (Hardlink or .osz)
            if (plan.LazerSetsToHardlinkToStable.Count > 0)
            {
                string songsDir = Path.Combine(_cfg.StableDir, "Songs");
                Directory.CreateDirectory(songsDir);

                if (_cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz)
                {
                    int exportedSets = 0, skippedEmptySets = 0, addedFiles = 0, missingFiles = 0;
                    int total = plan.LazerSetsToHardlinkToStable.Count;
                    Log($"[執行] 正在匯出 {total} 套譜面為 .osz 至 Stable Songs 目錄 ...");

                    for (int i = 0; i < total; i++)
                    {
                        var set = plan.LazerSetsToHardlinkToStable[i];
                        ReportProgress($"正在匯出 Stable .osz ({i + 1}/{total})...", 0.15 + 0.35 * (i + 1) / total);

                        var (oszName, added, missing) = ExportLazerSetAsOsz(set, _cfg.LazerDataDir, songsDir);
                        addedFiles += added;
                        missingFiles += missing;
                        if (added > 0 && !string.IsNullOrEmpty(oszName))
                        {
                            exportedSets++;
                            state.LazerSetToStableFolder[set.Id.ToString()] = oszName;
                            stateDirty = true;
                        }
                        else if (!SkipOversizedSet(set, _log))
                        {
                            skippedEmptySets++;
                            Log($"       [警告] 譜面 [{set.OnlineId}] {set.Artist} - {set.Title} 無可用檔案（缺檔 {missing}），已略過且未寫入同步紀錄。");
                        }
                    }

                    Log($"       完成！匯出 {exportedSets} 個 .osz（共 {addedFiles} 檔" +
                        (missingFiles > 0 ? $"，缺檔 {missingFiles}" : "") +
                        (skippedEmptySets > 0 ? $"，略過全缺檔 {skippedEmptySets} 套" : "") +
                        "）。開啟 Stable 時將自動解壓匯入（免按 F5）。");
                }
                else
                {
                    int hardlinkedFiles = 0, copiedFiles = 0, missingFiles = 0, skippedEmptySets = 0;
                    int total = plan.LazerSetsToHardlinkToStable.Count;

                    Log($"[執行] 正在透過 {HardlinkLabel} 同步 {total} 套譜面到 Stable ...");
                    for (int i = 0; i < total; i++)
                    {
                        var set = plan.LazerSetsToHardlinkToStable[i];
                        if (SkipOversizedSet(set, _log)) continue;
                        ReportProgress($"正在建立硬連結 ({i + 1}/{total})...", 0.15 + 0.35 * (i + 1) / total);

                        string prefix = set.OnlineId > 0 ? set.OnlineId.ToString() : $"lazer_{set.Id.ToString("N")[..8]}";
                        string baseName = HardlinkHelper.SanitizeFileName($"{prefix} {set.Artist} - {set.Title}");
                        string targetDir = Path.Combine(songsDir, baseName);
                        int suffix = 1;
                        while (Directory.Exists(targetDir) || File.Exists(targetDir))
                        {
                            targetDir = Path.Combine(songsDir, $"{baseName} ({suffix++})");
                        }

                        string fullTargetRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                                + Path.DirectorySeparatorChar;
                        int setFilesAdded = 0;
                        int setMissing = 0;
                        var addedDestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var f in set.Files)
                        {
                            string src;
                            try
                            {
                                src = LazerDb.GetHashedFilePath(_cfg.LazerDataDir, f.FileHash);
                            }
                            catch (ArgumentException)
                            {
                                missingFiles++;
                                setMissing++;
                                Log($"       [警告] 譜面 [{set.OnlineId}] {set.Artist} - {set.Title} 包含無效檔案雜湊，已略過：{f.Filename}");
                                continue;
                            }

                            if (!IsUsableLazerSource(_cfg.LazerDataDir, src))
                            {
                                missingFiles++;
                                setMissing++;
                                continue;
                            }

                            if (!HardlinkHelper.TrySanitizeRelativePath(f.Filename, out var sanitizedRel))
                                continue; // invalid/traversal filename guard

                            if (!TryResolveContainedPath(targetDir, fullTargetRoot, sanitizedRel, out var dest))
                                continue; // path traversal guard

                            if (!addedDestPaths.Add(dest))
                                continue; // deduplicate case-colliding entries on Windows

                            if (Directory.Exists(dest))
                            {
                                Log($"       [警告] 譜面 [{set.OnlineId}] 目標路徑與既有目錄衝突，已略過：{sanitizedRel}");
                                continue;
                            }

                            if (HardlinkHelper.LinkOrCopy(src, dest)) hardlinkedFiles++;
                            else copiedFiles++;
                            setFilesAdded++;
                        }

                        if (setFilesAdded > 0)
                        {
                            state.LazerSetToStableFolder[set.Id.ToString()] = Path.GetFileName(targetDir);
                            stateDirty = true;
                        }
                        else
                        {
                            skippedEmptySets++;
                            if (Directory.Exists(targetDir))
                                try { Directory.Delete(targetDir, recursive: true); } catch { }
                            Log($"       [警告] 譜面 [{set.OnlineId}] {set.Artist} - {set.Title} 無可用檔案（缺檔 {setMissing}），已略過且未寫入同步紀錄。");
                        }
                    }

                    Log($"       完成！硬連結 {hardlinkedFiles} 檔，備援複製 {copiedFiles} 檔" +
                        (missingFiles > 0 ? $"，缺檔 {missingFiles}" : "") +
                        (skippedEmptySets > 0 ? $"，略過全缺檔 {skippedEmptySets} 套" : "") +
                        "。（開啟 Stable 後若新圖未顯示，請按 F5 重新整理）");
                }
            }

            // 2 & 3. Stable -> Lazer (.osz staging & .osr queue)
            if (stageForLazer)
            {
                if (plan.StableFoldersToPackForLazer.Count > 0)
                {
                    Directory.CreateDirectory(_cfg.StagingDir);
                    int total = plan.StableFoldersToPackForLazer.Count;
                    Log($"[執行] 正在打包 {total} 套 Stable 譜面為 .osz 供 Lazer 匯入 ...");

                    for (int i = 0; i < total; i++)
                    {
                        var folder = plan.StableFoldersToPackForLazer[i];
                        ReportProgress($"正在打包 Lazer 匯入譜面 ({i + 1}/{total})...", 0.55 + 0.20 * (i + 1) / total);

                        string baseZip = HardlinkHelper.SanitizeFileName(folder.FolderName, 100);
                        string oszPath = Path.Combine(_cfg.StagingDir, baseZip + ".osz");
                        int suffix = 1;
                        while (File.Exists(oszPath) || Directory.Exists(oszPath))
                        {
                            oszPath = Path.Combine(_cfg.StagingDir, $"{baseZip}_{suffix++}.osz");
                        }

                        ZipFile.CreateFromDirectory(folder.FullPath, oszPath, CompressionLevel.NoCompression, includeBaseDirectory: false);
                        plan.PackedFolderOszPaths[folder.FolderName] = oszPath;
                        lazerImportQueue.Add(oszPath);
                    }
                    Log($"       已打包 {lazerImportQueue.Count} 個 .osz 至 {_cfg.StagingDir}");
                }

                if (plan.StableReplaysToImportToLazer.Count > 0)
                {
                    Log($"[執行] 已排入 {plan.StableReplaysToImportToLazer.Count} 筆 Stable 重播 (.osr) 供 Lazer 啟動時匯入。");
                    foreach (var rep in plan.StableReplaysToImportToLazer)
                    {
                        lazerImportQueue.Add(rep.FilePath);
                    }
                }
            }

            // 4. Collections Lazer -> Stable
            if (willWriteStableCol)
            {
                EnsureOsuNotRunning();
                ReportProgress("正在更新 Stable 收藏夾...", 0.82);
                string colDbPath = Path.Combine(_cfg.StableDir, "collection.db");
                StableDb.WriteCollectionDb(colDbPath, plan.StableCollectionVersion, plan.MergedCollections);
                Log($"[執行] 已更新 Stable collection.db（+{plan.CollectionsAddedToStable} 資料夾, +{plan.CollectionHashesAddedToStable} 首）。");
            }

            // 5. Collections Stable -> Lazer
            if (willWriteLazerCol)
            {
                EnsureOsuNotRunning();
                ReportProgress("正在更新 Lazer 收藏夾...", 0.92);
                string realmPath = Path.Combine(_cfg.LazerDataDir, "client.realm");
                var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(realmPath, plan.MergedCollections);
                Log($"[執行] 已安全寫入 Lazer client.realm 收藏夾（+{addedCols} 資料夾, +{addedHashes} 首）。");
            }

            // Prune retry tracking for replays that are now verified present in client.realm
            foreach (var verifiedSha in plan.VerifiedReplaySha256InLazer)
            {
                if (state.SentReplaySha256.Remove(verifiedSha))
                    stateDirty = true;
                if (state.ReplaySendAttempts.Remove(verifiedSha))
                    stateDirty = true;
            }

            state.Save(_cfg.StateFile);
            stateDirty = false;
            succeeded = true;
            ReportProgress("同步作業完成", 1.0);
            return lazerImportQueue;
        }
        finally
        {
            if (!succeeded && stateDirty)
            {
                try
                {
                    state.Save(_cfg.StateFile);
                }
                catch (Exception saveEx)
                {
                    Log($"[警告] 發生錯誤後儲存部分同步狀態失敗：{saveEx.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Exports a Lazer beatmapset as an uncompressed .osz archive directly into targetSongsDir.
    /// Uses atomic .tmp + File.Move and enforces path traversal validation on archive entries.
    /// </summary>
    public static (string OszFileName, int AddedFiles, int MissingFiles) ExportLazerSetAsOsz(
        LazerBeatmapSetInfo set,
        string lazerDataDir,
        string targetSongsDir)
    {
        if (SkipOversizedSet(set, null)) return (string.Empty, 0, 0);
        Directory.CreateDirectory(targetSongsDir);

        string prefix = set.OnlineId > 0 ? set.OnlineId.ToString() : $"lazer_{set.Id.ToString("N")[..8]}";
        string baseName = HardlinkHelper.SanitizeFileName($"{prefix} {set.Artist} - {set.Title}", 110);
        string oszPath = Path.Combine(targetSongsDir, baseName + ".osz");
        int suffix = 1;
        while (File.Exists(oszPath) || Directory.Exists(oszPath))
        {
            oszPath = Path.Combine(targetSongsDir, $"{baseName} ({suffix++}).osz");
        }

        string tempPath = $"{oszPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        int addedFiles = 0;
        int missingFiles = 0;
        string virtualRoot = Path.GetFullPath(Path.Combine(targetSongsDir, "__osz_root__"))
                                 .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var addedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in set.Files)
                    {
                        string src;
                        try
                        {
                            src = LazerDb.GetHashedFilePath(lazerDataDir, f.FileHash);
                        }
                        catch (ArgumentException)
                        {
                            missingFiles++;
                            continue;
                        }

                        if (!IsUsableLazerSource(lazerDataDir, src))
                        {
                            missingFiles++;
                            continue;
                        }

                        string relativePath;
                        if (OperatingSystem.IsWindows())
                            relativePath = f.Filename.Replace('/', '\\').TrimStart('\\');
                        else if (!HardlinkHelper.TrySanitizeRelativePath(f.Filename, out relativePath))
                            continue;

                        if (!TryResolveContainedPath(virtualRoot, virtualRoot, relativePath, out var resolved))
                            continue; // path traversal / invalid path guard

                        string entryName = resolved[virtualRoot.Length..].Replace(Path.DirectorySeparatorChar, '/');
                        if (string.IsNullOrWhiteSpace(entryName) || !addedEntries.Add(entryName))
                            continue;

                        zip.CreateEntryFromFile(src, entryName, CompressionLevel.NoCompression);
                        addedFiles++;
                    }
                }
                fs.Flush(flushToDisk: true);
            }

            if (addedFiles == 0)
            {
                if (File.Exists(tempPath))
                    try { File.Delete(tempPath); } catch { }
                return (string.Empty, 0, missingFiles);
            }

            File.Move(tempPath, oszPath, overwrite: true);
            return (Path.GetFileName(oszPath), addedFiles, missingFiles);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    private static void StartGame(ProcessStartInfo startInfo)
    {
        if (OperatingSystem.IsLinux())
        {
            // Keep the game alive when the launcher's terminal closes.
            startInfo.ArgumentList.Insert(0, startInfo.FileName);
            startInfo.FileName = SyncConfig.FindLinuxLauncher("setsid");
        }
        using var process = Process.Start(startInfo);
    }

    public void LaunchStable()
    {
        ReportProgress("正在啟動 osu!stable...", 1.0);
        Log($"[啟動] 正在啟動 osu!stable：{_cfg.StableExe}");
        StartGame(new ProcessStartInfo
        {
            FileName = _cfg.StableExe,
            WorkingDirectory = _cfg.StableDir,
            UseShellExecute = OperatingSystem.IsWindows(),
        });
    }

    public void LaunchLazer(
        List<string> importFiles,
        SyncState state,
        SyncPlan plan,
        Action<ProcessStartInfo>? processStarter = null)
    {
        Action<ProcessStartInfo> startProcess = processStarter ?? StartGame;

        ReportProgress("正在啟動 osu!lazer...", 1.0);
        Log($"[啟動] 正在啟動 osu!lazer：{_cfg.LazerExe}");
        if (importFiles.Count == 0)
        {
            startProcess(new ProcessStartInfo
            {
                FileName = _cfg.LazerExe,
                WorkingDirectory = Path.GetDirectoryName(_cfg.LazerExe),
                UseShellExecute = OperatingSystem.IsWindows(),
            });
            return;
        }

        using var syncLock = AcquireSyncMutex();

        // Build atomic import groups so each newly packed .osz stays in the exact same CLI batch as its dependent .osr replays
        var groups = BuildImportGroups(importFiles, plan);
        int maxBatchFiles = Math.Max(2, _cfg.MaxLazerCliBatchFiles);
        var (batches, deferredReplays) = BuildCliBatchesFromGroups(groups, maxBatchFiles, 16000);
        int queuedFilesCount = batches.Sum(b => b.Count);
        Log($"       將分 {batches.Count} 批把 {queuedFilesCount} 個檔案傳遞給 osu!lazer 自動匯入...");
        if (deferredReplays.Count > 0)
            Log($"       [提示] 另有 {deferredReplays.Count} 筆重播因單一譜面集重播過多超過單批上限，已自動延後至下次啟動匯入。");

        var replayByPath = new Dictionary<string, StableReplayHeader>(HardlinkHelper.PathComparer);
        foreach (var rep in plan.StableReplaysToImportToLazer)
            replayByPath.TryAdd(rep.FilePath, rep);

        for (int i = 0; i < batches.Count; i++)
        {
            ReportProgress($"正在送出 Lazer 匯入批次 ({i + 1}/{batches.Count})...", (double)(i + 1) / batches.Count);
            var psi = new ProcessStartInfo
            {
                FileName = _cfg.LazerExe,
                WorkingDirectory = Path.GetDirectoryName(_cfg.LazerExe),
                UseShellExecute = false,
            };
            foreach (var f in batches[i])
                psi.ArgumentList.Add(f);

            startProcess(psi);
            Log($"       已送出第 {i + 1}/{batches.Count} 批（{batches[i].Count} 檔）");

            // Persist attempt counts immediately after each batch so interruptions never lose sent state
            bool batchRecordedReplays = false;
            foreach (var f in batches[i])
            {
                if (replayByPath.TryGetValue(f, out var rep))
                {
                    state.ReplaySendAttempts[rep.Sha256] = state.GetReplaySendAttempts(rep.Sha256) + 1;
                    state.SentReplaySha256.Add(rep.Sha256);
                    batchRecordedReplays = true;
                }
            }
            if (batchRecordedReplays)
            {
                state.Save(_cfg.StateFile);
            }

            if (i < batches.Count - 1)
            {
                int waitSec = Math.Max(0, i == 0 ? _cfg.LazerIpcWaitSeconds : 2);
                if (waitSec > 0)
                    Thread.Sleep(TimeSpan.FromSeconds(waitSec));
            }
        }
    }

    private static List<LazerImportGroup> BuildImportGroups(List<string> importFiles, SyncPlan plan)
    {
        var groups = new List<LazerImportGroup>();
        var covered = new HashSet<string>(HardlinkHelper.PathComparer);

        foreach (var (folderName, oszPath) in plan.PackedFolderOszPaths)
        {
            var depReplays = new List<string>();
            if (plan.ReplaysByQueuedFolder.TryGetValue(folderName, out var reps))
            {
                foreach (var r in reps)
                {
                    if (covered.Add(r.FilePath))
                        depReplays.Add(r.FilePath);
                }
            }
            covered.Add(oszPath);
            groups.Add(new LazerImportGroup(oszPath, depReplays));
        }

        foreach (var file in importFiles)
        {
            if (!covered.Add(file)) continue;
            if (file.EndsWith(".osz", StringComparison.OrdinalIgnoreCase))
                groups.Add(new LazerImportGroup(file, new List<string>()));
            else
                groups.Add(new LazerImportGroup(null, new List<string> { file }));
        }

        return groups;
    }

    public static (List<List<string>> Batches, List<string> DeferredReplayPaths) BuildCliBatchesFromGroups(
        List<LazerImportGroup> groups,
        int maxCount,
        int maxChars)
    {
        maxCount = Math.Max(1, maxCount);
        var batches = new List<List<string>>();
        var deferredReplays = new List<string>();
        var batchOsz = new List<string>();
        var batchOsr = new List<string>();
        int charLen = 0;

        void FlushBatch()
        {
            if (batchOsz.Count == 0 && batchOsr.Count == 0) return;
            var combined = new List<string>(batchOsz.Count + batchOsr.Count);
            combined.AddRange(batchOsz);
            combined.AddRange(batchOsr);
            batches.Add(combined);
            batchOsz.Clear();
            batchOsr.Clear();
            charLen = 0;
        }

        foreach (var group in groups)
        {
            if (!string.IsNullOrEmpty(group.BeatmapOszPath))
            {
                string osz = group.BeatmapOszPath;
                int oszChars = osz.Length + 3;
                int groupCount = 1 + group.ReplayPaths.Count;
                int groupChars = oszChars + group.ReplayPaths.Sum(r => r.Length + 3);

                if (groupCount <= maxCount && groupChars <= maxChars)
                {
                    int currentCount = batchOsz.Count + batchOsr.Count;
                    if (currentCount > 0 && (currentCount + groupCount > maxCount || charLen + groupChars > maxChars))
                    {
                        FlushBatch();
                    }

                    batchOsz.Add(osz);
                    batchOsr.AddRange(group.ReplayPaths);
                    charLen += groupChars;
                }
                else
                {
                    // Single beatmapset + replays exceeds one batch: keep as many replays with the .osz as fit, defer overflow safely
                    FlushBatch();
                    batchOsz.Add(osz);
                    charLen = oszChars;

                    foreach (var rep in group.ReplayPaths)
                    {
                        int repChars = rep.Length + 3;
                        if (batchOsz.Count + batchOsr.Count + 1 <= maxCount && charLen + repChars <= maxChars)
                        {
                            batchOsr.Add(rep);
                            charLen += repChars;
                        }
                        else
                        {
                            deferredReplays.Add(rep);
                        }
                    }

                    FlushBatch();
                }
            }
            else
            {
                foreach (var rep in group.ReplayPaths)
                {
                    int repChars = rep.Length + 3;
                    int currentCount = batchOsz.Count + batchOsr.Count;
                    if (currentCount > 0 && (currentCount + 1 > maxCount || charLen + repChars > maxChars))
                    {
                        FlushBatch();
                    }

                    batchOsr.Add(rep);
                    charLen += repChars;
                }
            }
        }

        FlushBatch();
        return (batches, deferredReplays);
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

    public int CleanOldStaging()
    {
        if (!Directory.Exists(_cfg.StagingDir)) return 0;
        int deleted = 0;
        foreach (var f in Directory.EnumerateFiles(_cfg.StagingDir, "*.osz"))
        {
            try
            {
                File.Delete(f);
                deleted++;
            }
            catch { }
        }
        return deleted;
    }

    private void CreateDatabaseBackup(bool backupStableCol, bool backupLazerRealm)
    {
        var filesToBackup = new List<(string Src, string Name)>();

        if (backupStableCol)
        {
            string colDb = Path.Combine(_cfg.StableDir, "collection.db");
            if (File.Exists(colDb))
                filesToBackup.Add((colDb, "collection.db"));
        }

        if (backupLazerRealm)
        {
            string realmPath = Path.Combine(_cfg.LazerDataDir, "client.realm");
            if (File.Exists(realmPath))
                filesToBackup.Add((realmPath, "client.realm"));
        }

        if (filesToBackup.Count == 0)
            return;

        string baseStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        string slotDir = Path.Combine(_cfg.BackupDir, baseStamp);
        int suffix = 1;
        while (Directory.Exists(slotDir))
        {
            slotDir = Path.Combine(_cfg.BackupDir, $"{baseStamp}_{suffix++:D3}");
        }
        Directory.CreateDirectory(slotDir);

        try
        {
            foreach (var (src, name) in filesToBackup)
            {
                File.Copy(src, Path.Combine(slotDir, name), overwrite: true);
            }
        }
        catch
        {
            if (Directory.Exists(slotDir))
                try { Directory.Delete(slotDir, recursive: true); } catch { }
            throw;
        }

        Log($"[備份] 已建立資料庫備份：{slotDir}");

        // Prune only OsuDualSync timestamped backup slots
        int keepCount = Math.Max(1, _cfg.MaxBackupsToKeep);
        var dirs = new DirectoryInfo(_cfg.BackupDir)
            .GetDirectories()
            .Where(d => BackupSlotDirPattern.IsMatch(d.Name))
            .OrderByDescending(d => d.Name, StringComparer.Ordinal)
            .Skip(keepCount)
            .ToList();
        foreach (var old in dirs)
        {
            try { old.Delete(true); } catch { }
        }
    }
}
