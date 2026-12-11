using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace OsuDualSync.Gui;

public partial class MainWindow : Window
{
    private const double CollapsedWindowHeight = 524;
    private const double ExpandedWindowHeight = 712;
    private const int MaxLogChars = 120_000;

    private readonly string _configPath;
    private SyncConfig _cfg;
    private readonly string? _startupConfigWarning;
    private bool _isBusy;
    private bool _isSyncing;
    private bool _isLoadingUi;

    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private int _logFlushScheduled;

    private readonly object _progressLock = new();
    private long _progressGeneration;
    private int _progressUpdateScheduled;
    private string? _latestProgressStatus;
    private double? _latestProgressRatio;
    private long _latestProgressGen;

    public MainWindow(string configPath)
    {
        InitializeComponent();
        _configPath = configPath;

        try
        {
            _cfg = SyncConfig.LoadOrCreate(_configPath);
        }
        catch (Exception ex)
        {
            _startupConfigWarning = $"設定檔載入失敗，已暫時使用預設值：{ex.Message}";
            _cfg = new SyncConfig();
            try { _cfg.RefreshDetectedPaths(); } catch { }
        }

        BindConfigToUi();
        if (_startupConfigWarning != null)
        {
            StatusText.Text = _startupConfigWarning;
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[警告] {_startupConfigWarning}");
        }

        Loaded += async (_, _) => await RunAnalyzeAsync(cleanOldStaging: true, clearLog: _startupConfigWarning == null);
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
            UpdatePathSummary();
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void UpdatePathSummary()
    {
        string summary = $"{_cfg.StableDir}  ⇄  {_cfg.LazerDataDir}";
        PathSummaryText.Text = summary;
        PathSummaryText.ToolTip = summary;
    }

    private bool TrySaveUiToConfig()
    {
        var previous = _cfg.Clone();
        try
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
            return true;
        }
        catch (Exception ex)
        {
            _cfg = previous;
            BindConfigToUi();
            StatusText.Text = $"儲存設定失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] 儲存設定失敗：{ex.Message}");
            return false;
        }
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

    private void ClearLog()
    {
        while (_pendingLogs.TryDequeue(out _)) { }
        LogTextBox.Clear();
    }

    private void AppendLog(string line)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        _pendingLogs.Enqueue(line);
        if (Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
        {
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushPendingLogs));
            }
            catch
            {
                Interlocked.Exchange(ref _logFlushScheduled, 0);
            }
        }
    }

    private void FlushPendingLogs()
    {
        Interlocked.Exchange(ref _logFlushScheduled, 0);
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        var sb = new StringBuilder();
        while (_pendingLogs.TryDequeue(out var line))
        {
            sb.AppendLine(line);
        }

        if (sb.Length > 0)
        {
            string incoming = sb.ToString();
            if (LogTextBox.Text.Length + incoming.Length > MaxLogChars)
            {
                const string prefix = "...（已自動截斷較早紀錄）\r\n";
                string combined = LogTextBox.Text + incoming;
                int excess = combined.Length - (MaxLogChars - prefix.Length);
                int cut = Math.Clamp(excess, 0, combined.Length);
                int nl = combined.IndexOf('\n', cut);
                if (nl >= 0 && nl + 1 < combined.Length)
                    cut = nl + 1;
                LogTextBox.Text = prefix + combined[cut..];
            }
            else
            {
                LogTextBox.AppendText(incoming);
            }
            LogTextBox.ScrollToEnd();
        }

        if (!_pendingLogs.IsEmpty && Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
        {
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushPendingLogs));
            }
            catch
            {
                Interlocked.Exchange(ref _logFlushScheduled, 0);
            }
        }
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
            MainProgressBar.Value = Math.Clamp(ratio.Value, 0.0, 1.0);
    }

    private async Task RunAnalyzeAsync(bool cleanOldStaging = false, bool clearLog = true, string? statusPrefix = null)
    {
        if (_isBusy) return;
        long opGen = Interlocked.Increment(ref _progressGeneration);
        SetBusy(true, "正在掃描 Stable 與 Lazer 資料庫...", 0.05);
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        if (clearLog)
            ClearLog();
        else
            AppendLog("----------------------------------------------");

        try
        {
            var cfgWorking = _cfg.Clone();
            var (refreshedCfg, plan, osuRunning) = await Task.Run(() =>
            {
                cfgWorking.RefreshDetectedPaths();
                var state = SyncState.Load(cfgWorking.StateFile, AppendLog);
                var engine = new SyncEngine(cfgWorking, AppendLog, (s, r) => ReportProgress(opGen, s, r));

                var p = engine.Analyze(state);
                engine.PrintPlanSummary(p);
                engine.Execute(p, state, dryRun: true);

                bool running = SyncEngine.IsOsuRunning(cfgWorking);
                if (!running && cleanOldStaging)
                {
                    int cleaned = engine.CleanOldStaging();
                    if (cleaned > 0)
                        AppendLog($"[清理] 已自動回收 {cleaned} 個舊暫存 .osz 檔。");
                }

                return (cfgWorking, p, running);
            });

            if (!IsLoaded) return;

            // Invalidate any queued progress updates before applying final status
            Interlocked.Increment(ref _progressGeneration);
            _cfg = refreshedCfg;
            UpdatePathSummary();
            UpdateMetrics(plan);
            FlushPendingLogs();

            if (osuRunning)
            {
                StatusText.Text = "偵測到 osu! 正在執行中，同步前請先關閉遊戲視窗。";
                StatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
            else
            {
                string prefix = statusPrefix ?? string.Empty;
                StatusText.Text = plan.HasAnyChanges
                    ? $"{prefix}掃描完成：偵測到待同步差異（Stable {plan.StableBeatmapDiffCount:N0} 難度，Lazer {plan.LazerBeatmapSetCount:N0} 套譜面）"
                    : $"{prefix}兩邊已完全同步（Stable {plan.StableBeatmapDiffCount:N0} 難度，Lazer {plan.LazerBeatmapSetCount:N0} 套譜面）";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            }
            MainProgressBar.Value = 1.0;
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            Interlocked.Increment(ref _progressGeneration);
            StatusText.Text = $"掃描失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] {ex.Message}");
            FlushPendingLogs();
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

        int totalColHashes = plan.CollectionHashesAddedToStable + plan.CollectionHashesAddedToLazer;
        int totalColFolders = plan.CollectionsAddedToStable + plan.CollectionsAddedToLazer;
        MetricColCount.Text = totalColHashes > 0
            ? $"+{totalColHashes} 首"
            : (totalColFolders > 0 ? $"+{totalColFolders} 資料夾" : "已同步");
        MetricColNote.Text = (totalColHashes == 0 && totalColFolders > 0)
            ? $"Stable +{plan.CollectionsAddedToStable} 夾 / Lazer +{plan.CollectionsAddedToLazer} 夾"
            : $"Stable +{plan.CollectionHashesAddedToStable} / Lazer +{plan.CollectionHashesAddedToLazer}";

        int l2sMaps = plan.LazerSetsToHardlinkToStable.Count;
        bool hasStableCol = plan.CollectionsAddedToStable > 0 || plan.CollectionHashesAddedToStable > 0;
        bool hasLazerCol = plan.CollectionsAddedToLazer > 0 || plan.CollectionHashesAddedToLazer > 0;
        bool anyCol = hasStableCol || hasLazerCol;
        string colSummary = totalColHashes > 0
            ? $"+{totalColHashes} 筆收藏"
            : $"+{totalColFolders} 個收藏夾";

        if (l2sMaps > 0 || anyCol)
        {
            var stableParts = new List<string>();
            if (l2sMaps > 0) stableParts.Add($"同步 {l2sMaps} 套譜面");
            if (anyCol) stableParts.Add(colSummary);
            StableLaunchHintText.Text = string.Join("、", stableParts) + "後啟動";
        }
        else
        {
            StableLaunchHintText.Text = "無需寫入變更，直接啟動遊戲";
        }

        int lazerMaps = plan.StableFoldersToPackForLazer.Count;
        int lazerScores = plan.StableReplaysToImportToLazer.Count;
        if (lazerMaps > 0 || lazerScores > 0 || l2sMaps > 0 || anyCol)
        {
            var lazerParts = new List<string>();
            if (lazerMaps > 0) lazerParts.Add($"匯入 {lazerMaps} 套譜面");
            if (lazerScores > 0) lazerParts.Add($"{lazerScores} 筆成績");
            if (l2sMaps > 0) lazerParts.Add($"L→S {l2sMaps} 套");
            if (anyCol) lazerParts.Add(colSummary);
            LazerLaunchHintText.Text = string.Join("、", lazerParts) + "後啟動";
        }
        else
        {
            LazerLaunchHintText.Text = "無需寫入變更，直接啟動遊戲";
        }
    }

    private async Task ExecuteAndLaunchAsync(string? target)
    {
        if (_isBusy) return;
        long opGen = Interlocked.Increment(ref _progressGeneration);
        _isSyncing = true;
        SetBusy(true, "正在執行同步...", 0.05);
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        ClearLog();

        try
        {
            var cfgWorking = _cfg.Clone();
            var (refreshedCfg, lazerQueueCount) = await Task.Run(() =>
            {
                cfgWorking.RefreshDetectedPaths();
                var state = SyncState.Load(cfgWorking.StateFile, AppendLog);
                var engine = new SyncEngine(cfgWorking, AppendLog, (s, r) => ReportProgress(opGen, s, r));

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
                else if (queue.Count > 0)
                {
                    AppendLog($"[提示] Stable -> Lazer 的 {queue.Count} 個待匯入檔案需透過啟動 Lazer 匯入，請點選「同步並啟動 osu!lazer」。");
                }

                return (cfgWorking, queue.Count);
            });

            _isSyncing = false;
            Interlocked.Increment(ref _progressGeneration);
            if (!IsLoaded) return;

            _cfg = refreshedCfg;
            UpdatePathSummary();
            FlushPendingLogs();

            if (target != null)
            {
                StatusText.Text = $"同步完成，已啟動 osu!{target}！";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
                MainProgressBar.Value = 1.0;
                await Task.Delay(750);
                if (IsLoaded)
                    Close();
            }
            else
            {
                StatusText.Text = "同步作業完成！";
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
                MainProgressBar.Value = 1.0;
                SetBusy(false);

                string prefix = lazerQueueCount > 0
                    ? $"同步完成（另有 {lazerQueueCount} 個項目待啟動 Lazer 匯入）；"
                    : "同步完成；";
                await RunAnalyzeAsync(cleanOldStaging: false, clearLog: false, statusPrefix: prefix);
            }
        }
        catch (Exception ex)
        {
            _isSyncing = false;
            Interlocked.Increment(ref _progressGeneration);
            if (!IsLoaded) return;

            StatusText.Text = $"執行失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] {ex.Message}");
            FlushPendingLogs();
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
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await RunAnalyzeAsync();
    private async void LaunchStableBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync("stable");
    private async void LaunchLazerBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync("lazer");
    private async void SyncOnlyBtn_Click(object sender, RoutedEventArgs e) => await ExecuteAndLaunchAsync(null);

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || _isBusy) return;
        if (!TrySaveUiToConfig()) return;

        StatusText.Text = _cfg.LazerToStableMode == LazerToStableBeatmapMode.Osz
            ? "已切換為 .osz 自動匯入模式（不會出現橘框提示，免按 F5）"
            : "已切換為 NTFS 硬連結模式（極致省空間，新增圖需於選歌畫面按一次 F5）";
        StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
    }

    private async void SyncOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || _isBusy) return;
        if (!TrySaveUiToConfig()) return;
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
            string stateFile = _cfg.StateFile;
            int cleared = await Task.Run(() =>
            {
                var state = SyncState.Load(stateFile, AppendLog);
                int count = state.ClearSentReplays();
                state.Save(stateFile);
                return count;
            });
            if (!IsLoaded) return;

            AppendLog($"[狀態] 已清除 {cleared} 筆送出紀錄，重新掃描本機重播...");
            await RunAnalyzeAsync(clearLog: false);
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            StatusText.Text = $"重設送出紀錄失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] 重設送出紀錄失敗：{ex.Message}");
        }
    }

    private async void PickStablePathBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        try
        {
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
                if (string.IsNullOrEmpty(selectedDir))
                    return;

                bool hasStableFiles = File.Exists(Path.Combine(selectedDir, "osu!.db"))
                    || File.Exists(Path.Combine(selectedDir, "osu!.exe"));
                if (!hasStableFiles)
                {
                    StatusText.Text = "所選資料夾內找不到 osu!.db 或 osu!.exe，請選擇正確的 osu!stable 目錄。";
                    StatusText.Foreground = (Brush)FindResource("DangerBrush");
                    return;
                }

                var previous = _cfg.Clone();
                try
                {
                    _cfg.StableDir = selectedDir;
                    _cfg.StableExe = dlg.FileName;
                    _cfg.Save(_configPath);
                }
                catch (Exception saveEx)
                {
                    _cfg = previous;
                    BindConfigToUi();
                    StatusText.Text = $"儲存 Stable 路徑失敗：{saveEx.Message}";
                    StatusText.Foreground = (Brush)FindResource("DangerBrush");
                    AppendLog($"[錯誤] 儲存 Stable 路徑失敗：{saveEx.Message}");
                    return;
                }

                BindConfigToUi();
                await RunAnalyzeAsync();
            }
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            StatusText.Text = $"選擇 Stable 路徑失敗：{ex.Message}";
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            AppendLog($"[錯誤] 選擇 Stable 路徑失敗：{ex.Message}");
        }
    }
}
