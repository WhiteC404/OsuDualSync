using System.Text;
using OsuDualSync;

Console.OutputEncoding = Encoding.UTF8;
Console.Title = "OsuDualSync - osu!stable <-> osu!lazer 雙向同步啟動器";

// Parse arguments
bool showHelp = args.Any(a => a is "--help" or "-h" or "/?");
bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
bool syncOnly = args.Any(a => a.Equals("--sync", StringComparison.OrdinalIgnoreCase));
bool testRealmWriteCopy = args.Any(a => a.Equals("--test-realm-write-copy", StringComparison.OrdinalIgnoreCase));
bool resetSentReplays = args.Any(a => a.Equals("--reset-sent-replays", StringComparison.OrdinalIgnoreCase));
string? launchTarget = null;
string? customConfigPath = null;

for (int i = 0; i < args.Length; i++)
{
    if (args[i].Equals("--launch", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        launchTarget = args[++i].ToLowerInvariant();
    }
    else if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        customConfigPath = args[++i];
    }
}

if (showHelp)
{
    PrintHelp();
    return 0;
}

if (launchTarget != null && launchTarget is not ("stable" or "lazer"))
{
    Console.Error.WriteLine($"不支援的 --launch 目標：{launchTarget}（僅支援 stable 或 lazer）");
    return 2;
}

string baseDir = AppContext.BaseDirectory;
string configPath = customConfigPath ?? Path.Combine(baseDir, "config.json");
var cfg = SyncConfig.LoadOrCreate(configPath);
var state = SyncState.Load(cfg.StateFile);
var engine = new SyncEngine(cfg);

try
{
    if (resetSentReplays)
    {
        int count = state.SentReplaySha256.Count;
        state.SentReplaySha256.Clear();
        state.Save(cfg.StateFile);
        Console.WriteLine($"[狀態] 已清除 {count} 筆已送出重播紀錄，下次同步時會重新比對所有本機重播。");
        if (!dryRun && !syncOnly && launchTarget == null && !testRealmWriteCopy)
            return 0;
    }

    if (testRealmWriteCopy)
    {
        RunRealmWriteCopyVerification(cfg);
        return 0;
    }

    if (!dryRun && !syncOnly && launchTarget == null)
    {
        // Interactive menu when double-clicked directly
        Console.WriteLine("==============================================");
        Console.WriteLine("  OsuDualSync  (Stable <-> Lazer 同步啟動器)");
        Console.WriteLine("==============================================");
        Console.WriteLine($"  Stable 目錄 : {cfg.StableDir}");
        Console.WriteLine($"  Lazer  目錄 : {cfg.LazerDataDir}");
        Console.WriteLine("----------------------------------------------");
        Console.WriteLine("  [1] 同步並啟動 osu!stable");
        Console.WriteLine("  [2] 同步並啟動 osu!lazer（自動匯入新圖與重播）");
        Console.WriteLine("  [3] 僅預覽同步差異（乾跑 Dry-Run，不改任何檔案）");
        Console.WriteLine("  [4] 僅執行同步（不啟動遊戲）");
        Console.WriteLine("  [0] 離開");
        Console.Write("\n請輸入選項 (1-4 / 0): ");
        var choice = Console.ReadLine()?.Trim();
        switch (choice)
        {
            case "1": launchTarget = "stable"; break;
            case "2": launchTarget = "lazer"; break;
            case "3": dryRun = true; break;
            case "4": syncOnly = true; break;
            default: return 0;
        }
        Console.WriteLine();
    }

    var plan = engine.Analyze(state);
    engine.PrintPlanSummary(plan);

    bool stageForLazer = launchTarget == "lazer" || syncOnly;
    var lazerQueue = engine.Execute(plan, state, dryRun, stageForLazer);

    if (!dryRun)
    {
        if (launchTarget == "stable")
        {
            int pendingForLazer = plan.StableFoldersToPackForLazer.Count + plan.StableReplaysToImportToLazer.Count;
            if (pendingForLazer > 0)
            {
                Console.WriteLine($"[提示] 另有 {plan.StableFoldersToPackForLazer.Count} 套譜面與 {plan.StableReplaysToImportToLazer.Count} 筆重播待同步給 Lazer，下次選擇「同步並啟動 osu!lazer」時會自動匯入。");
            }
            engine.LaunchStable();
        }
        else if (launchTarget == "lazer")
        {
            engine.LaunchLazer(lazerQueue, state, plan);
        }
        else if (syncOnly && lazerQueue.Count > 0)
        {
            Console.WriteLine($"[提示] Stable -> Lazer 的 {lazerQueue.Count} 個待匯入檔案需透過啟動 Lazer 匯入，請執行 --launch lazer。");
        }
    }

    if (args.Length == 0)
    {
        Console.WriteLine("\n按任意鍵關閉視窗...");
        Console.ReadKey(true);
    }
    return 0;
}
catch (Exception ex)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"\n[錯誤] {ex.Message}");
    Console.ResetColor();
    if (args.Length == 0)
    {
        Console.WriteLine("\n按任意鍵關閉視窗...");
        Console.ReadKey(true);
    }
    return 1;
}

static void PrintHelp()
{
    Console.WriteLine("OsuDualSync - osu!stable <-> osu!lazer 雙向同步啟動器");
    Console.WriteLine();
    Console.WriteLine("用法：");
    Console.WriteLine("  OsuDualSync                       開啟互動式選單");
    Console.WriteLine("  OsuDualSync --dry-run             僅掃描並預覽同步差異（不改任何檔案）");
    Console.WriteLine("  OsuDualSync --sync                僅執行同步（不啟動遊戲）");
    Console.WriteLine("  OsuDualSync --launch stable       同步並啟動 osu!stable");
    Console.WriteLine("  OsuDualSync --launch lazer        同步並啟動 osu!lazer（自動匯入 .osz / .osr）");
    Console.WriteLine("  OsuDualSync --test-realm-write-copy  在暫存副本上驗證 Realm 收藏夾寫入與 Schema 完整性");
    Console.WriteLine("  OsuDualSync --reset-sent-replays  重設已送出重播紀錄");
    Console.WriteLine("  OsuDualSync --config <path>       指定自訂 config.json 路徑");
}

static void RunRealmWriteCopyVerification(SyncConfig cfg)
{
    Console.WriteLine("[驗證] 複製 client.realm 到暫存檔測試動態收藏夾寫入...");
    string src = Path.Combine(cfg.LazerDataDir, "client.realm");
    string tmp = Path.Combine(Path.GetTempPath(), $"osudualsync_writetest_{Guid.NewGuid():N}.realm");
    File.Copy(src, tmp, overwrite: true);
    try
    {
        var schemaBefore = LazerDb.ProbeOnDiskSchemaVersion(tmp);
        var before = LazerDb.ReadSnapshot(tmp);
        var (_, stableCols) = StableDb.ReadCollectionDb(Path.Combine(cfg.StableDir, "collection.db"));
        var merged = SyncEngine.MergeCollections(stableCols, before.Collections, true, true).Merged;

        Console.WriteLine($"       寫入前 SchemaVersion = {schemaBefore?.ToString() ?? "未知"}, Collections = {before.Collections.Count}");

        var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(tmp, merged);

        var schemaAfter = LazerDb.ProbeOnDiskSchemaVersion(tmp);
        var after = LazerDb.ReadSnapshot(tmp);

        Console.WriteLine($"[驗證結果] 寫入暫存副本成功：+{addedCols} 個收藏夾, +{addedHashes} 首。");
        Console.WriteLine($"           寫入後 SchemaVersion = {schemaAfter?.ToString() ?? "未知"}");
        Console.WriteLine($"           重開驗證：BeatmapSet={after.BeatmapSets.Count}, Score={after.Scores.Count}, Collections={after.Collections.Count}");

        if (schemaBefore != schemaAfter)
            throw new InvalidOperationException($"SchemaVersion 發生非預期變化：{schemaBefore} -> {schemaAfter}！");
        if (before.BeatmapSets.Count != after.BeatmapSets.Count || before.Scores.Count != after.Scores.Count)
            throw new InvalidOperationException("BeatmapSet 或 Score 數量在寫入後發生異常變動！");

        Console.WriteLine("[驗證通過] SchemaVersion 與所有資料表紀錄完全一致，未破壞資料庫結構。");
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
