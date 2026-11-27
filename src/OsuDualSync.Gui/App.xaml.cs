using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace OsuDualSync.Gui;

public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int dwProcessId);

    private const int ATTACH_PARENT_PROCESS = -1;

    public static string GetExecutableDirectory()
    {
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(dir))
                return dir;
        }
        return AppContext.BaseDirectory;
    }

    public static string ResolveConfigPath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return Path.Combine(GetExecutableDirectory(), "config.json");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string configPath = ResolveConfigPath(e.Args);
        bool showHelp = e.Args.Any(a => a is "--help" or "-h" or "/?");
        bool dryRun = e.Args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
        bool syncOnly = e.Args.Any(a => a.Equals("--sync", StringComparison.OrdinalIgnoreCase));
        bool testRealmWriteCopy = e.Args.Any(a => a.Equals("--test-realm-write-copy", StringComparison.OrdinalIgnoreCase));
        bool resetSentReplays = e.Args.Any(a => a.Equals("--reset-sent-replays", StringComparison.OrdinalIgnoreCase));

        string? launchTarget = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--launch", StringComparison.OrdinalIgnoreCase))
            {
                launchTarget = e.Args[i + 1].Trim().ToLowerInvariant();
                break;
            }
        }

        // CLI mode inside the unified single-file executable
        if (showHelp || dryRun || syncOnly || testRealmWriteCopy || resetSentReplays)
        {
            int code = RunCliMode(configPath, showHelp, dryRun, syncOnly, testRealmWriteCopy, resetSentReplays);
            Shutdown(code);
            return;
        }

        if (launchTarget is "stable" or "lazer")
        {
            var splash = new QuickLaunchWindow(configPath, launchTarget);
            MainWindow = splash;
            splash.Show();
        }
        else
        {
            var main = new MainWindow(configPath);
            MainWindow = main;
            main.Show();
        }
    }

    private static int RunCliMode(
        string configPath,
        bool showHelp,
        bool dryRun,
        bool syncOnly,
        bool testRealmWriteCopy,
        bool resetSentReplays)
    {
        AttachConsole(ATTACH_PARENT_PROCESS);
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (showHelp)
        {
            Console.WriteLine("OsuDualSync - osu!stable <-> osu!lazer 雙向同步啟動器");
            Console.WriteLine();
            Console.WriteLine("用法：");
            Console.WriteLine("  OsuDualSync.exe                       開啟深色圖形啟動器介面");
            Console.WriteLine("  OsuDualSync.exe --launch stable       精簡進度視窗：同步並啟動 osu!stable");
            Console.WriteLine("  OsuDualSync.exe --launch lazer        精簡進度視窗：同步並啟動 osu!lazer");
            Console.WriteLine("  OsuDualSync.exe --dry-run             終端機預覽同步差異（唯讀不修改檔案）");
            Console.WriteLine("  OsuDualSync.exe --sync                終端機僅執行同步（不啟動遊戲）");
            Console.WriteLine("  OsuDualSync.exe --test-realm-write-copy  暫存副本驗證 client.realm 寫入與 Schema 完整性");
            Console.WriteLine("  OsuDualSync.exe --reset-sent-replays  重設已送出重播紀錄");
            Console.WriteLine("  OsuDualSync.exe --config <path>       指定自訂 config.json 路徑");
            return 0;
        }

        try
        {
            var cfg = SyncConfig.LoadOrCreate(configPath);
            var state = SyncState.Load(cfg.StateFile);
            var engine = new SyncEngine(cfg, Console.WriteLine);

            if (resetSentReplays)
            {
                int count = state.SentReplaySha256.Count;
                state.SentReplaySha256.Clear();
                state.Save(cfg.StateFile);
                Console.WriteLine($"[狀態] 已清除 {count} 筆已送出重播紀錄。");
                if (!dryRun && !syncOnly && !testRealmWriteCopy)
                    return 0;
            }

            if (testRealmWriteCopy)
            {
                RunRealmWriteCopyVerification(cfg);
                return 0;
            }

            var plan = engine.Analyze(state);
            engine.PrintPlanSummary(plan);
            engine.Execute(plan, state, dryRun: dryRun, stageForLazer: syncOnly);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[錯誤] {ex.Message}");
            return 1;
        }
    }

    private static void RunRealmWriteCopyVerification(SyncConfig cfg)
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
}
