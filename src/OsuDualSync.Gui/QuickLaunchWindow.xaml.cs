using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace OsuDualSync.Gui;

public partial class QuickLaunchWindow : Window
{
    private readonly string _configPath;
    private readonly string _target;
    private readonly bool _resetSentReplays;
    private bool _isSyncing;

    public QuickLaunchWindow(string configPath, string target, bool resetSentReplays = false)
    {
        InitializeComponent();
        _configPath = configPath;
        _target = target;
        _resetSentReplays = resetSentReplays;

        bool isLazer = target.Equals("lazer", StringComparison.OrdinalIgnoreCase);
        TargetTitleText.Text = isLazer ? "osu!lazer" : "osu!stable";
        TargetSubText.Text = isLazer
            ? "OsuDualSync — 同步並自動匯入譜面、成績與收藏夾"
            : "OsuDualSync — 同步譜面與收藏夾";
        AccentStrip.Background = (Brush)FindResource(isLazer ? "LazerAccentGradient" : "StableAccentGradient");
        SplashProgressBar.Foreground = (Brush)FindResource(isLazer ? "LazerAccentGradient" : "StableAccentGradient");

        Loaded += async (_, _) => await RunQuickSyncAndLaunchAsync();
    }

    private void ReportProgress(string status, double? ratio)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.Invoke(() =>
            {
                StatusText.Text = status;
                if (ratio.HasValue)
                    SplashProgressBar.Value = Math.Clamp(ratio.Value, 0.0, 1.0);
            });
        }
        catch (TaskCanceledException) { }
    }

    private async Task RunQuickSyncAndLaunchAsync()
    {
        _isSyncing = true;
        CloseBtn.IsEnabled = false;
        try
        {
            var cfg = SyncConfig.LoadOrCreate(_configPath);
            var state = SyncState.Load(cfg.StateFile, _ => { });
            var engine = new SyncEngine(cfg, _ => { }, ReportProgress);

            var plan = await Task.Run(() =>
            {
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
            CloseBtn.IsEnabled = true;
            SplashProgressBar.Value = 1.0;
            bool hasPendingNote = _target == "lazer" && (plan.SkippedReplaysWaitingForBeatmap > 0 || plan.SkippedReplaysUnverifiedSent > 0);
            StatusText.Text = hasPendingNote
                ? $"同步完成，已啟動 osu!{_target}！（另有 {plan.SkippedReplaysWaitingForBeatmap + plan.SkippedReplaysUnverifiedSent} 筆重播待處理）"
                : $"同步完成，已啟動 osu!{_target}！";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");

            await Task.Delay(hasPendingNote ? 1200 : 700);
            Close();
        }
        catch (Exception ex)
        {
            _isSyncing = false;
            CloseBtn.IsEnabled = true;
            SplashProgressBar.Value = 0;
            StatusText.Text = ex.Message;
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            TargetSubText.Text = "同步未能完成";
            ErrorActionPanel.Visibility = Visibility.Visible;
            Height = 250;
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
            DragMove();
    }

    private void OpenMainBtn_Click(object sender, RoutedEventArgs e)
    {
        var main = new MainWindow(_configPath);
        Application.Current.MainWindow = main;
        main.Show();
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
