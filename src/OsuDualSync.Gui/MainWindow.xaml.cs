using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace OsuDualSync.Gui;

public partial class MainWindow : Window
{
    private const double CollapsedWindowHeight = 512;
    private const double ExpandedWindowHeight = 700;

    private readonly string _configPath;
    private SyncConfig _cfg;
    private SyncPlan? _lastPlan;
    private bool _isBusy;
    private bool _isSyncing;
    private bool _isLoadingUi;

    public MainWindow(string configPath)
    {
        InitializeComponent();
        _configPath = configPath;
        _cfg = SyncConfig.LoadOrCreate(_configPath);

        BindConfigToUi();
        Loaded += async (_, _) => await RunAnalyzeAsync(cleanOldStaging: true);
    }

    private void BindConfigToUi()
    {
        _isLoadingUi = true;
        try
        {
            ModeHardlinkRadio.IsChecked = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Hardlink;
            ModeOszRadio.IsChecked = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz;

            ChkL2S.IsChecked = _cfg.SyncBeatmapsLazerToStable;
            ChkS2L.IsChecked = _cfg.SyncBeatmapsStableToLazer;
            ChkScores.IsChecked = _cfg.SyncScoresStableToLazer;
            ChkColL2S.IsChecked = _cfg.SyncCollectionsLazerToStable;
            ChkColS2L.IsChecked = _cfg.SyncCollectionsStableToLazer;
            ChkScoresDbOnly.IsChecked = _cfg.OnlySyncScoresInScoresDb;

            MetricL2SModeTag.Text = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz
                ? ".osz 自動匯入"
                : "NTFS 硬連結";
            PathSummaryText.Text = $"{_cfg.StableDir}  ⇄  {_cfg.LazerDataDir}";
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void SaveUiToConfig()
    {
        _cfg.LazerToStableMode = ModeOszRadio.IsChecked == true
            ? LazerToStableBeatmapMode.Osz
            : LazerToStableBeatmapMode.Hardlink;
        _cfg.SyncBeatmapsLazerToStable = ChkL2S.IsChecked == true;
        _cfg.SyncBeatmapsStableToLazer = ChkS2L.IsChecked == true;
        _cfg.SyncScoresStableToLazer = ChkScores.IsChecked == true;
        _cfg.SyncCollectionsLazerToStable = ChkColL2S.IsChecked == true;
        _cfg.SyncCollectionsStableToLazer = ChkColS2L.IsChecked == true;
        _cfg.OnlySyncScoresInScoresDb = ChkScoresDbOnly.IsChecked == true;

        _cfg.Save(_configPath);
        MetricL2SModeTag.Text = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz
            ? ".osz 自動匯入"
            : "NTFS 硬連結";
    }

    private void SetBusy(bool busy, string? status = null, double? progress = null)
    {
        _isBusy = busy;
        LaunchStableBtn.IsEnabled = !busy;
        LaunchLazerBtn.IsEnabled = !busy;
        RefreshBtn.IsEnabled = !busy;
        SyncOnlyBtn.IsEnabled = !busy;
        PickStablePathBtn.IsEnabled = !busy;
        CreateShortcutsBtn.IsEnabled = !busy;
        RetryUnverifiedScoresBtn.IsEnabled = !busy;
        ModeHardlinkRadio.IsEnabled = !busy;
        ModeOszRadio.IsEnabled = !busy;
        ChkL2S.IsEnabled = !busy;
        ChkS2L.IsEnabled = !busy;
        ChkScores.IsEnabled = !busy;
        ChkColL2S.IsEnabled = !busy;
        ChkColS2L.IsEnabled = !busy;
        ChkScoresDbOnly.IsEnabled = !busy;
        CloseBtn.IsEnabled = !_isSyncing;

        if (status != null)
            StatusText.Text = status;
        if (progress.HasValue)
            MainProgressBar.Value = Math.Clamp(progress.Value, 0.0, 1.0);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isSyncing)
        {
            e.Cancel = true;
            StatusText.Text = "正在執行同步作業，請稍候完成後再關閉視窗。";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }
        base.OnClosing(e);
    }

    private void AppendLog(string line)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.Invoke(() =>
            {
                LogTextBox.AppendText(line + Environment.NewLine);
                LogTextBox.ScrollToEnd();
            });
        }
        catch (TaskCanceledException) { }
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
                    MainProgressBar.Value = Math.Clamp(ratio.Value, 0.0, 1.0);
            });
        }
        catch (TaskCanceledException) { }
    }

    private async Task RunAnalyzeAsync(bool cleanOldStaging = false)
    {
        if (_isBusy) return;
        SetBusy(true, "正在掃描 Stable 與 Lazer 資料庫...", 0.05);
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        LogTextBox.Clear();

        try
        {
            _cfg.RefreshDetectedPaths();
            var cfgSnapshot = _cfg.Clone();
            var state = SyncState.Load(cfgSnapshot.StateFile, AppendLog);
            var engine = new SyncEngine(cfgSnapshot, AppendLog, ReportProgress);

            var plan = await Task.Run(() =>
            {
                var p = engine.Analyze(state);
                engine.PrintPlanSummary(p);
                engine.Execute(p, state, dryRun: true);
                return p;
            });

            if (!IsLoaded) return;

            _lastPlan = plan;
            UpdateMetrics(plan);

            bool running = SyncEngine.IsOsuRunning(cfgSnapshot);
            if (running)
            {
                StatusText.Text = "偵測到 osu! 正在執行中，同步前請先關閉遊戲視窗。";
                StatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
            else
            {
                if (cleanOldStaging)
                {
                    int cleanedStaging = await Task.Run(() => engine.CleanOldStaging());
                    if (!IsLoaded) return;
                    if (cleanedStaging > 0)
                        AppendLog($"[清理] 已自動回收 {cleanedStaging} 個舊暫存 .osz 檔。");
                }

                StatusText.Text = plan.HasAnyChanges
                    ? $"掃描完成：偵測到待同步差異（Stable {plan.StableBeatmapDiffCount:N0} 難度，Lazer {plan.LazerBeatmapSetCount:N0} 套譜面）"
                    : $"兩邊已完全同步（Stable {plan.StableBeatmapDiffCount:N0} 難度，Lazer {plan.LazerBeatmapSetCount:N0} 套譜面）";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            }
            MainProgressBar.Value = 1.0;
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            StatusText.Text = $"掃描失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] {ex.Message}");
            MainProgressBar.Value = 0;
        }
        finally
        {
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void UpdateMetrics(SyncPlan plan)
    {
        MetricL2SCount.Text = $"{plan.LazerSetsToHardlinkToStable.Count} 套";
        MetricS2LCount.Text = $"{plan.StableFoldersToPackForLazer.Count} 套";
        MetricScoresCount.Text = $"{plan.StableReplaysToImportToLazer.Count} 筆";
        if (plan.SkippedReplaysUnverifiedSent > 0)
            MetricScoresNote.Text = $"另有 {plan.SkippedReplaysUnverifiedSent} 筆未入庫（可重試）";
        else if (plan.ReplaysPairedWithNewBeatmaps > 0)
            MetricScoresNote.Text = $"含 {plan.ReplaysPairedWithNewBeatmaps} 筆隨新譜面同批匯入";
        else if (plan.RetryingReplaysCount > 0)
            MetricScoresNote.Text = $"含 {plan.RetryingReplaysCount} 筆自動重試";
        else if (plan.SkippedReplaysWaitingForBeatmap > 0)
            MetricScoresNote.Text = $"另有 {plan.SkippedReplaysWaitingForBeatmap} 筆待譜面";
        else
            MetricScoresNote.Text = ".osr 重播匯入";

        RetryUnverifiedScoresBtn.Visibility = plan.SkippedReplaysUnverifiedSent > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        int totalColAdds = plan.CollectionHashesAddedToStable + plan.CollectionHashesAddedToLazer;
        MetricColCount.Text = totalColAdds > 0 ? $"+{totalColAdds} 首" : "已同步";
        MetricColNote.Text = $"Stable +{plan.CollectionHashesAddedToStable} / Lazer +{plan.CollectionHashesAddedToLazer}";

        int stableIncoming = plan.LazerSetsToHardlinkToStable.Count;
        int stableColIncoming = plan.CollectionHashesAddedToStable;
        StableLaunchHintText.Text = (stableIncoming > 0 || stableColIncoming > 0)
            ? $"同步 {stableIncoming} 套譜面、+{stableColIncoming} 筆收藏後啟動"
            : "無新增項目，直接啟動遊戲";

        int lazerMaps = plan.StableFoldersToPackForLazer.Count;
        int lazerScores = plan.StableReplaysToImportToLazer.Count;
        int lazerCol = plan.CollectionHashesAddedToLazer;
        LazerLaunchHintText.Text = (lazerMaps > 0 || lazerScores > 0 || lazerCol > 0)
            ? $"匯入 {lazerMaps} 套譜面、{lazerScores} 筆成績、+{lazerCol} 收藏後啟動"
            : "無新增項目，直接啟動遊戲";
    }

    private async Task ExecuteAndLaunchAsync(string? target)
    {
        if (_isBusy) return;
        _isSyncing = true;
        SetBusy(true, "正在執行同步...", 0.05);
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        LogTextBox.Clear();

        try
        {
            _cfg.RefreshDetectedPaths();
            var cfgSnapshot = _cfg.Clone();
            var state = SyncState.Load(cfgSnapshot.StateFile, AppendLog);
            var engine = new SyncEngine(cfgSnapshot, AppendLog, ReportProgress);

            await Task.Run(() =>
            {
                var plan = engine.Analyze(state);
                engine.PrintPlanSummary(plan);

                bool stageForLazer = target == "lazer" || target == null;
                var queue = engine.Execute(plan, state, dryRun: false, stageForLazer: stageForLazer);

                if (target == "stable")
                {
                    engine.LaunchStable();
                }
                else if (target == "lazer")
                {
                    engine.LaunchLazer(queue, state, plan);
                }
            });

            _isSyncing = false;
            if (target != null)
            {
                StatusText.Text = $"同步完成，已啟動 osu!{target}！";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
                MainProgressBar.Value = 1.0;
                await Task.Delay(750);
                Close();
            }
            else
            {
                StatusText.Text = "同步作業完成！";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
                MainProgressBar.Value = 1.0;
                SetBusy(false);
                await RunAnalyzeAsync();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"執行失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] {ex.Message}");
            MainProgressBar.Value = 0;

            // Auto-expand log panel on error so the user immediately sees details
            SetLogPanelVisible(true);
        }
        finally
        {
            _isSyncing = false;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await RunAnalyzeAsync();
    private async void LaunchStableBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync("stable");
    private async void LaunchLazerBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync("lazer");
    private async void SyncOnlyBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync(null);

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        SaveUiToConfig();
        StatusText.Text = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz
            ? "已切換為 .osz 自動匯入模式（不會出現橘框提示，免按 F5）"
            : "已切換為 NTFS 硬連結模式（極致省空間，新增圖需於選歌畫面按一次 F5）";
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
    }

    private async void SyncOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        SaveUiToConfig();
        await RunAnalyzeAsync();
    }

    private void CreateShortcutsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        try
        {
            string exePath = Environment.ProcessPath
                ?? Path.Combine(AppContext.BaseDirectory, "OsuDualSyncLauncher.exe");
            var created = ShortcutHelper.CreateDesktopShortcuts(_cfg, exePath);
            StatusText.Text = $"已於桌面建立 {created.Count} 個原版圖示捷徑（OsuDualSync、osu!stable、osu!lazer）";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            AppendLog("[捷徑] 已建立桌面捷徑：");
            foreach (var p in created)
                AppendLog($"  - {p}");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"建立捷徑失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
    }

    private void SetLogPanelVisible(bool show)
    {
        LogPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleLogBtn.Content = show ? "▴ 收合詳細預覽 / 紀錄" : "▾ 展開詳細預覽 / 紀錄";
        Height = show ? ExpandedWindowHeight : CollapsedWindowHeight;
    }

    private void ToggleLogBtn_Click(object sender, RoutedEventArgs e)
    {
        SetLogPanelVisible(LogPanel.Visibility != Visibility.Visible);
    }

    private async void RetryUnverifiedScoresBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        try
        {
            var state = SyncState.Load(_cfg.StateFile, AppendLog);
            int cleared = state.ClearSentReplays();
            state.Save(_cfg.StateFile);
            AppendLog($"[狀態] 已清除 {cleared} 筆送出紀錄，重新掃描本機重播...");
            await RunAnalyzeAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"重設送出紀錄失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
    }

    private async void PickStablePathBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇 osu!stable 的 osu!.exe",
            Filter = "osu!stable 執行檔 (osu!.exe)|osu!.exe|執行檔 (*.exe)|*.exe",
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(_cfg.StableDir) ? _cfg.StableDir : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };

        if (dlg.ShowDialog(this) == true)
        {
            string? selectedDir = Path.GetDirectoryName(dlg.FileName);
            if (!string.IsNullOrEmpty(selectedDir))
            {
                _cfg.StableDir = selectedDir;
                _cfg.StableExe = dlg.FileName;
                _cfg.Save(_configPath);
                BindConfigToUi();
                await RunAnalyzeAsync();
            }
        }
    }
}
