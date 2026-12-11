using System.Collections.Concurrent;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace OsuDualSync.Gui;

public partial class QuickLaunchWindow : Window
{
    private const int MaxBufferedLogs = 40;

    private readonly string _configPath;
    private readonly string _target;
    private readonly bool _resetSentReplays;
    private bool _isSyncing;

    private readonly ConcurrentQueue<string> _recentLogs = new();
    private readonly object _progressLock = new();
    private long _progressGeneration;
    private int _progressUpdateScheduled;
    private string? _latestProgressStatus;
    private double? _latestProgressRatio;
    private long _latestProgressGen;

    public QuickLaunchWindow(string configPath, string target, bool resetSentReplays = false)
    {
        InitializeComponent();
        _configPath = configPath;
        _target = target.Trim().ToLowerInvariant();
        _resetSentReplays = resetSentReplays;

        bool isLazer = _target == "lazer";
        TargetTitleText.Text = isLazer ? "osu!lazer" : "osu!stable";
        TargetSubText.Text = isLazer
            ? "OsuDualSync — 同步並自動匯入譜面、成績與收藏夾"
            : "OsuDualSync — 同步譜面與收藏夾";
        AccentStrip.Background = (Brush)FindResource(isLazer ? "LazerAccentGradient" : "StableAccentGradient");
        SplashProgressBar.Foreground = (Brush)FindResource(isLazer ? "LazerAccentGradient" : "StableAccentGradient");

        Loaded += async (_, _) => await RunQuickSyncAndLaunchAsync();
    }

    private void BufferLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _recentLogs.Enqueue(line);
        while (_recentLogs.Count > MaxBufferedLogs && _recentLogs.TryDequeue(out _)) { }
    }

    private void ReportProgress(long generation, string status, double? ratio)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        lock (_progressLock)
        {
            _latestProgressGen = generation;
            _latestProgressStatus = status;
            _latestProgressRatio = ratio;
        }

        if (Interlocked.Exchange(ref _progressUpdateScheduled, 1) == 0)
        {
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyPendingProgress));
            }
            catch
            {
                Interlocked.Exchange(ref _progressUpdateScheduled, 0);
            }
        }
    }

    private void ApplyPendingProgress()
    {
        Interlocked.Exchange(ref _progressUpdateScheduled, 0);
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || !IsLoaded) return;

        string? status;
        double? ratio;
        long gen;
        lock (_progressLock)
        {
            gen = _latestProgressGen;
            status = _latestProgressStatus;
            ratio = _latestProgressRatio;
        }

        if (gen != Volatile.Read(ref _progressGeneration))
            return;

        if (status != null)
            StatusText.Text = status;
        if (ratio.HasValue)
            SplashProgressBar.Value = Math.Clamp(ratio.Value, 0.0, 1.0);
    }

    private async Task RunQuickSyncAndLaunchAsync()
    {
        long opGen = Interlocked.Increment(ref _progressGeneration);
        _isSyncing = true;
        CloseBtn.IsEnabled = false;
        try
        {
            var plan = await Task.Run(() =>
            {
                var cfg = SyncConfig.LoadOrCreate(_configPath);
                var state = SyncState.Load(cfg.StateFile, BufferLog);
                var engine = new SyncEngine(cfg, BufferLog, (s, r) => ReportProgress(opGen, s, r));

                if (_resetSentReplays)
                {
                    state.ClearSentReplays();
                    state.Save(cfg.StateFile);
                }

                var p = engine.Analyze(state);
                bool stageForLazer = _target == "lazer";
                var queue = engine.Execute(p, state, dryRun: false, stageForLazer: stageForLazer);

                if (_target == "stable")
                {
                    engine.LaunchStable();
                }
                else
                {
                    engine.LaunchLazer(queue, state, p);
                }

                return p;
            });

            _isSyncing = false;
            Interlocked.Increment(ref _progressGeneration);
            if (!IsLoaded) return;

            CloseBtn.IsEnabled = true;
            SplashProgressBar.Value = 1.0;
            bool hasPendingNote = _target == "lazer" && (plan.SkippedReplaysWaitingForBeatmap > 0 || plan.SkippedReplaysUnverifiedSent > 0);
            StatusText.Text = hasPendingNote
                ? $"同步完成，已啟動 osu!{_target}！（另有 {plan.SkippedReplaysWaitingForBeatmap + plan.SkippedReplaysUnverifiedSent} 筆重播待處理）"
                : $"同步完成，已啟動 osu!{_target}！";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");

            await Task.Delay(hasPendingNote ? 1200 : 700);
            if (IsLoaded)
                Close();
        }
        catch (Exception ex)
        {
            _isSyncing = false;
            Interlocked.Increment(ref _progressGeneration);
            Environment.ExitCode = 1;
            if (!IsLoaded) return;

            Topmost = false;
            CloseBtn.IsEnabled = true;
            SplashProgressBar.Value = 0;
            StatusText.Text = ex.Message;
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            TargetSubText.Text = "同步未能完成";

            var logLines = _recentLogs.ToArray();
            if (logLines.Length > 0)
            {
                ErrorLogBox.Text = string.Join(Environment.NewLine, logLines);
                ErrorLogBox.ScrollToEnd();
                ErrorLogBorder.Visibility = Visibility.Visible;
            }

            ErrorActionPanel.Visibility = Visibility.Visible;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isSyncing)
        {
            e.Cancel = true;
            StatusText.Text = "正在執行同步作業，請稍候完成後再關閉視窗。";
            return;
        }
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void OpenMainBtn_Click(object sender, RoutedEventArgs e)
    {
        Environment.ExitCode = 0;
        var main = new MainWindow(_configPath);
        Application.Current.MainWindow = main;
        main.Show();
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
