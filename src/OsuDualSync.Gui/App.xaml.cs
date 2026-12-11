using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace OsuDualSync.Gui;

public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    private const int ATTACH_PARENT_PROCESS = -1;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;
    private const uint FILE_TYPE_UNKNOWN = 0x0000;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private bool _isHandlingUnhandledException;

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
        DispatcherUnhandledException += App_DispatcherUnhandledException;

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
            var (_, hasErr) = AttachParentConsoleIfNeeded();
            try
            {
                if (hasErr)
                {
                    Console.Error.WriteLine(opts.ValidationError);
                    Console.Error.Flush();
                }
                else
                {
                    MessageBox.Show(
                        opts.ValidationError,
                        "OsuDualSync 參數錯誤",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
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

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_isHandlingUnhandledException)
            return;

        _isHandlingUnhandledException = true;
        try
        {
            MessageBox.Show(
                $"發生未預期的錯誤：\n{e.Exception.Message}",
                "OsuDualSync 錯誤",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            e.Handled = true;
            if (MainWindow == null || !MainWindow.IsLoaded)
            {
                Shutdown(1);
            }
        }
        catch
        {
            // Fall through to default termination if dialog fails
        }
        finally
        {
            _isHandlingUnhandledException = false;
        }
    }

    private static bool IsValidStdHandle(IntPtr handle)
    {
        return handle != IntPtr.Zero
            && handle != InvalidHandleValue
            && GetFileType(handle) != FILE_TYPE_UNKNOWN;
    }

    private static (bool HasStdout, bool HasStderr) AttachParentConsoleIfNeeded()
    {
        // Must inspect raw Win32 handles BEFORE touching Console.* because in a WinExe
        // Console.IsOutputRedirected returns true when GetStdHandle is 0 (unattached).
        IntPtr origOut = GetStdHandle(STD_OUTPUT_HANDLE);
        IntPtr origErr = GetStdHandle(STD_ERROR_HANDLE);
        bool outValid = IsValidStdHandle(origOut);
        bool errValid = IsValidStdHandle(origErr);

        if (!outValid || !errValid)
        {
            if (AttachConsole(ATTACH_PARENT_PROCESS))
            {
                // Preserve individually redirected handles so e.g. `> out.txt` isn't clobbered.
                if (outValid)
                    SetStdHandle(STD_OUTPUT_HANDLE, origOut);
                if (errValid)
                    SetStdHandle(STD_ERROR_HANDLE, origErr);

                outValid = IsValidStdHandle(GetStdHandle(STD_OUTPUT_HANDLE));
                errValid = IsValidStdHandle(GetStdHandle(STD_ERROR_HANDLE));
            }
        }

        if (outValid || errValid)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        }

        return (outValid, errValid);
    }

    private static int RunCliMode(string configPath, CliOptions opts)
    {
        var (hasOut, hasErr) = AttachParentConsoleIfNeeded();

        try
        {
            if (opts.ShowHelp)
            {
                if (hasOut)
                {
                    CliOptions.PrintHelp(Console.Out, isGuiBinary: true);
                }
                else
                {
                    using var sw = new StringWriter();
                    CliOptions.PrintHelp(sw, isGuiBinary: true);
                    MessageBox.Show(sw.ToString(), "OsuDualSync 使用說明", MessageBoxButton.OK, MessageBoxImage.Information);
                }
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
            if (hasErr)
            {
                Console.Error.WriteLine($"[錯誤] {ex.Message}");
            }
            else
            {
                MessageBox.Show(ex.Message, "OsuDualSync 錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return 1;
        }
        finally
        {
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
        }
    }
}
