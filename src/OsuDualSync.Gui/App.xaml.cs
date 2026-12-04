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

    public static string ResolveConfigPath(CliOptions opts)
    {
        return !string.IsNullOrWhiteSpace(opts.CustomConfigPath)
            ? opts.CustomConfigPath
            : Path.Combine(GetExecutableDirectory(), "config.json");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var opts = CliOptions.Parse(e.Args);
        string configPath = ResolveConfigPath(opts);

        if (opts.ShowHelp)
        {
            int code = RunCliMode(configPath, opts);
            Shutdown(code);
            return;
        }

        if (opts.ValidationError != null)
        {
            AttachParentConsoleIfNeeded();
            try
            {
                Console.Error.WriteLine(opts.ValidationError);
                Console.Error.Flush();
            }
            finally
            {
                Shutdown(2);
            }
            return;
        }

        // CLI mode inside the unified single-file executable
        if (opts.HasCliAction)
        {
            int code = RunCliMode(configPath, opts);
            Shutdown(code);
            return;
        }

        if (opts.LaunchTarget is "stable" or "lazer")
        {
            var splash = new QuickLaunchWindow(configPath, opts.LaunchTarget, opts.ResetSentReplays);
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

    private static void AttachParentConsoleIfNeeded()
    {
        if (!Console.IsOutputRedirected || !Console.IsErrorRedirected)
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
    }

    private static int RunCliMode(string configPath, CliOptions opts)
    {
        AttachParentConsoleIfNeeded();

        try
        {
            if (opts.ShowHelp)
            {
                CliOptions.PrintHelp(Console.Out, isGuiBinary: true);
                return 0;
            }

            var cfg = SyncConfig.LoadOrCreate(configPath);
            var state = SyncState.Load(cfg.StateFile, Console.Error.WriteLine);
            var engine = new SyncEngine(cfg, Console.WriteLine);

            if (opts.ResetSentReplays)
            {
                int count = state.ClearSentReplays();
                state.Save(cfg.StateFile);
                Console.WriteLine($"[狀態] 已清除 {count} 筆已送出重播紀錄。");
                if (!opts.DryRun && !opts.SyncOnly && !opts.TestRealmWriteCopy)
                    return 0;
            }

            if (opts.TestRealmWriteCopy)
            {
                SyncEngine.RunRealmWriteCopyVerification(cfg, Console.WriteLine);
                return 0;
            }

            var plan = engine.Analyze(state);
            engine.PrintPlanSummary(plan);
            var lazerQueue = engine.Execute(plan, state, dryRun: opts.DryRun, stageForLazer: opts.SyncOnly);
            if (!opts.DryRun && opts.SyncOnly && lazerQueue.Count > 0)
            {
                Console.WriteLine($"[提示] Stable -> Lazer 的 {lazerQueue.Count} 個待匯入檔案需透過啟動 Lazer 匯入，請執行 --launch lazer。");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[錯誤] {ex.Message}");
            return 1;
        }
        finally
        {
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
        }
    }
}
