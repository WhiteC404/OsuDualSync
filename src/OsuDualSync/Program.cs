using System.Text;
using OsuDualSync;

try { Console.OutputEncoding = Encoding.UTF8; } catch { }
try { Console.Title = "OsuDualSync - osu!stable <-> osu!lazer 雙向同步啟動器"; } catch { }

// Parse arguments
var opts = CliOptions.Parse(args);
bool dryRun = opts.DryRun;
bool syncOnly = opts.SyncOnly;
string? launchTarget = opts.LaunchTarget;

if (opts.ShowHelp)
{
    CliOptions.PrintHelp(Console.Out, isGuiBinary: false);
    return 0;
}

if (opts.ValidationError != null)
{
    Console.Error.WriteLine(opts.ValidationError);
    return 2;
}

try
{
    string baseDir = OperatingSystem.IsLinux()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "OsuDualSync")
        : AppContext.BaseDirectory;
    string configPath = opts.CustomConfigPath ?? Path.Combine(baseDir, "config.json");
    bool readOnly = OperatingSystem.IsLinux() && (dryRun || opts.TestRealmWriteCopy) && !opts.ResetSentReplays;
    var cfg = SyncConfig.LoadOrCreate(configPath, Console.Error.WriteLine, readOnly);
    var state = SyncState.Load(cfg.StateFile, Console.Error.WriteLine, readOnly);
    var engine = new SyncEngine(cfg);
    if (opts.ResetSentReplays)
    {
        int count = state.ClearSentReplays();
        state.Save(cfg.StateFile);
        Console.WriteLine($"[狀態] 已清除 {count} 筆已送出重播紀錄，下次同步時會重新比對所有本機重播。");
        if (!dryRun && !syncOnly && launchTarget == null && !opts.TestRealmWriteCopy)
            return 0;
    }

    if (opts.TestRealmWriteCopy)
    {
        SyncEngine.RunRealmWriteCopyVerification(cfg, Console.WriteLine);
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
        if (OperatingSystem.IsLinux())
            Console.WriteLine($"  設定檔      : {configPath}");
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

    if (OperatingSystem.IsLinux() && launchTarget != null)
    {
        string launcher = launchTarget == "stable" ? cfg.StableExe : cfg.LazerExe;
        if (!SyncConfig.IsLinuxLauncher(launcher))
            throw new InvalidOperationException($"找不到可執行的 Linux 啟動器「{launcher}」，請檢查 {configPath} 的 StableExe 或 LazerExe。");
        if (!Path.IsPathFullyQualified(SyncConfig.FindLinuxLauncher("setsid")))
            throw new InvalidOperationException("找不到 setsid，請先安裝 util-linux。");
    }

    if (OperatingSystem.IsLinux() && dryRun && SyncEngine.IsOsuRunning(cfg))
        Console.WriteLine("[提示] 偵測到 osu! 正在執行，可預覽差異。同步前請關閉兩個遊戲。");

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

    if (args.Length == 0 && !Console.IsInputRedirected)
    {
        Console.WriteLine("\n按任意鍵關閉視窗...");
        Console.ReadKey(true);
    }
    return 0;
}
catch (Exception ex)
{
    try { Console.ForegroundColor = ConsoleColor.Red; } catch { }
    Console.Error.WriteLine($"\n[錯誤] {ex.Message}");
    try { Console.ResetColor(); } catch { }
    if (args.Length == 0 && !Console.IsInputRedirected)
    {
        Console.WriteLine("\n按任意鍵關閉視窗...");
        Console.ReadKey(true);
    }
    return 1;
}
