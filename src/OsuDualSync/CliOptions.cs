namespace OsuDualSync;

public sealed record CliOptions(
    bool ShowHelp,
    bool DryRun,
    bool SyncOnly,
    bool TestRealmWriteCopy,
    bool ResetSentReplays,
    string? LaunchTarget,
    string? CustomConfigPath,
    string? ValidationError)
{
    public bool HasCliAction =>
        ShowHelp || DryRun || TestRealmWriteCopy || ((SyncOnly || ResetSentReplays) && LaunchTarget == null);

    public static CliOptions Parse(string[] args)
    {
        bool showHelp = false;
        bool dryRun = false;
        bool syncOnly = false;
        bool testRealmWriteCopy = false;
        bool resetSentReplays = false;
        string? launchTarget = null;
        string? customConfigPath = null;
        string? validationError = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--help" or "-h" or "/?")
            {
                showHelp = true;
            }
            else if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (arg.Equals("--sync", StringComparison.OrdinalIgnoreCase))
            {
                syncOnly = true;
            }
            else if (arg.Equals("--test-realm-write-copy", StringComparison.OrdinalIgnoreCase))
            {
                testRealmWriteCopy = true;
            }
            else if (arg.Equals("--reset-sent-replays", StringComparison.OrdinalIgnoreCase))
            {
                resetSentReplays = true;
            }
            else if (arg.Equals("--launch", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    validationError ??= "缺少 --launch 目標參數（僅支援 stable 或 lazer）";
                }
                else
                {
                    string target = args[++i].Trim().ToLowerInvariant();
                    if (target is not ("stable" or "lazer"))
                    {
                        validationError ??= $"不支援的 --launch 目標：{target}（僅支援 stable 或 lazer）";
                    }
                    else if (launchTarget != null && !launchTarget.Equals(target, StringComparison.Ordinal))
                    {
                        validationError ??= $"重複且衝突的 --launch 目標：{launchTarget} 與 {target}";
                    }
                    else
                    {
                        launchTarget = target;
                    }
                }
            }
            else if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                {
                    validationError ??= "缺少 --config 設定檔路徑參數";
                }
                else
                {
                    customConfigPath = args[++i];
                }
            }
            else
            {
                validationError ??= $"不支援的命令列參數：{arg}（請使用 --help 查看說明）";
            }
        }

        if (validationError == null)
        {
            var actions = new List<string>();
            if (dryRun) actions.Add("--dry-run");
            if (syncOnly) actions.Add("--sync");
            if (launchTarget != null) actions.Add($"--launch {launchTarget}");
            if (testRealmWriteCopy) actions.Add("--test-realm-write-copy");

            if (actions.Count > 1)
            {
                validationError = $"命令列參數衝突：{string.Join("、", actions)} 不可同時使用（請使用 --help 查看說明）";
            }
        }

        return new CliOptions(
            showHelp,
            dryRun,
            syncOnly,
            testRealmWriteCopy,
            resetSentReplays,
            launchTarget,
            customConfigPath,
            validationError);
    }

    public static void PrintHelp(TextWriter writer, bool isGuiBinary)
    {
        string exe = isGuiBinary ? "OsuDualSync.exe" : "OsuDualSync";
        writer.WriteLine("OsuDualSync - osu!stable <-> osu!lazer 雙向同步啟動器");
        writer.WriteLine();
        writer.WriteLine("用法：");
        if (isGuiBinary)
        {
            writer.WriteLine($"  {exe}                       開啟深色圖形啟動器介面");
            writer.WriteLine($"  {exe} --launch stable       精簡進度視窗：同步並啟動 osu!stable");
            writer.WriteLine($"  {exe} --launch lazer        精簡進度視窗：同步並啟動 osu!lazer");
            writer.WriteLine($"  {exe} --dry-run             終端機預覽同步差異（唯讀不修改檔案）");
            writer.WriteLine($"  {exe} --sync                終端機僅執行同步（不啟動遊戲）");
        }
        else
        {
            writer.WriteLine($"  {exe}                       開啟互動式選單");
            writer.WriteLine($"  {exe} --dry-run             僅掃描並預覽同步差異（不改任何檔案）");
            writer.WriteLine($"  {exe} --sync                僅執行同步（不啟動遊戲）");
            writer.WriteLine($"  {exe} --launch stable       同步並啟動 osu!stable");
            writer.WriteLine($"  {exe} --launch lazer        同步並啟動 osu!lazer（自動匯入 .osz / .osr）");
        }
        writer.WriteLine($"  {exe} --test-realm-write-copy  在暫存副本上驗證 Realm 收藏夾寫入與 Schema 完整性");
        writer.WriteLine($"  {exe} --reset-sent-replays  重設已送出重播紀錄（可單獨執行或搭配 --launch / --sync）");
        writer.WriteLine($"  {exe} --config <path>       指定自訂 config.json 路徑");
    }
}
