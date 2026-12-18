using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SubVeil.Core;

namespace SubVeil.UI;

public partial class MainWindow : Window
{
    private const int HotkeyToggleId = 0x5101;

    private readonly AppSettings _settings;
    private readonly MaskOverlayManager _overlay = new();
    private readonly TrayIconHelper _tray;
    private readonly StreamTracker _tracker = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private SubtitleDetector? _detector;
    private CaptureTarget? _selectedTarget;
    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private readonly DispatcherTimer _renderTimer;

    // Shared snapshot between background detection worker and 60-FPS UI render timer
    private readonly object _stateLock = new();
    private byte[]? _latestFrameBgra;
    private int _latestW;
    private int _latestH;
    private int _latestStride;
    private CaptureRect _latestRoi = new(0, 0, 0, 0);
    private double _avgDetectMs;
    private int _activeBoxCount;
    private int _lastRawZhCount;
    private long _frameSeq;
    private long _renderedSeq;
    private bool _usingWgc;
    private bool _isRunning;
    private bool _isInitializing;
    private bool _uiReady;
    private bool _allowClose;

    private IntPtr _selfHwnd = IntPtr.Zero;
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();
        Icon = TrayIconHelper.CreateWindowIconSource();
        _settings = AppSettings.Load();
        _tray = new TrayIconHelper();

        _tray.ShowRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _tray.ToggleRequested += () => Dispatcher.Invoke(() => _ = ToggleRunningAsync());
        _tray.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16), // ~60 FPS smooth gliding & instant hold-to-peek
        };
        _renderTimer.Tick += RenderTimer_Tick;

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _selfHwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.EnableDarkTitleBar(_selfHwnd);

        _hwndSource = HwndSource.FromHwnd(_selfHwnd);
        _hwndSource?.AddHook(WndProc);

        // Register global Ctrl+Shift+H hotkey
        NativeMethods.RegisterHotKey(
            _selfHwnd,
            HotkeyToggleId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT,
            (uint)System.Windows.Forms.Keys.H
        );
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplySettingsToUi();
        RefreshTargetList();
        UpdateModelFooter();
        _uiReady = true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyToggleId)
        {
            handled = true;
            _ = ToggleRunningAsync();
        }
        return IntPtr.Zero;
    }

    private void ApplySettingsToUi()
    {
        RoiSlider.Value = Math.Clamp(_settings.RoiBottomPercent, 20, 45);
        RoiValueText.Text = $"{(int)RoiSlider.Value}%";

        OpacitySlider.Value = Math.Clamp(Math.Round(_settings.MaskOpacity * 100), 45, 100);
        OpacityValueText.Text = $"{(int)OpacitySlider.Value}%";

        BlurSlider.Value = Math.Clamp(_settings.BlurRadius, 8, 36);
        BlurValueText.Text = $"{(int)BlurSlider.Value}";

        RadiusSlider.Value = Math.Clamp(_settings.CornerRadius, 0, 16);
        RadiusValueText.Text = $"{(int)RadiusSlider.Value}px";

        StyleBlurRadio.IsChecked = _settings.MaskStyle == MaskStyle.LiveBlur;
        StyleSolidRadio.IsChecked = _settings.MaskStyle == MaskStyle.SolidDark;
        StyleDebugRadio.IsChecked = _settings.MaskStyle == MaskStyle.DebugBox;
        UpdateMaskStyleRows();

        FpsTextBox.Text = Math.Clamp(_settings.DetectFps, 1, 60).ToString();
        UseGpuCheck.IsChecked = _settings.UseGpu;

        PeekKeyCombo.SelectedIndex = Math.Clamp((int)_settings.PeekKey, 0, PeekKeyCombo.Items.Count - 1);
        ForeignProtectCheck.IsChecked = _settings.ProtectForeignSubtitles;
        LookaheadCheck.IsChecked = _settings.ProgressiveLookahead;
        SyncTrackerOptions();
    }

    private void SyncTrackerOptions()
    {
        lock (_stateLock)
        {
            _tracker.Options.ConfMin = (float)_settings.ConfidenceThreshold;
            _tracker.Options.ProtectForeignSubtitles = _settings.ProtectForeignSubtitles;
            _tracker.Options.ProgressiveLookahead = _settings.ProgressiveLookahead;
        }
    }

    private void UpdateMaskStyleRows()
    {
        if (BlurRow == null || ColorRow == null) return;
        BlurRow.Visibility = _settings.MaskStyle == MaskStyle.LiveBlur ? Visibility.Visible : Visibility.Collapsed;
        ColorRow.Visibility = _settings.MaskStyle == MaskStyle.SolidDark ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshTargetList()
    {
        bool monitorMode = ModeMonitorRadio.IsChecked == true;
        var items = monitorMode
            ? ScreenCapturer.EnumerateMonitors()
            : ScreenCapturer.EnumerateWindows(_selfHwnd, IntPtr.Zero);

        var prevHandle = _selectedTarget?.WindowHandle ?? IntPtr.Zero;
        int prevMon = _selectedTarget?.MonitorIndex ?? 0;

        TargetCombo.ItemsSource = items;
        if (items.Count > 0)
        {
            int idx = 0;
            if (monitorMode)
                idx = Math.Clamp(prevMon, 0, items.Count - 1);
            else if (prevHandle != IntPtr.Zero)
            {
                int found = items.FindIndex(x => x.WindowHandle == prevHandle);
                if (found >= 0) idx = found;
            }
            TargetCombo.SelectedIndex = idx;
            _selectedTarget = items[idx];
        }
        else
        {
            _selectedTarget = null;
        }
    }

    private void UpdateModelFooter()
    {
        _settings.ResolveDefaultModelIfMissing();
        if (!string.IsNullOrWhiteSpace(_settings.ModelPath) && File.Exists(_settings.ModelPath))
        {
            var fi = new FileInfo(_settings.ModelPath);
            ModelNameText.Text = $"{fi.Name} ({fi.Length / (1024.0 * 1024.0):F1} MB)";
            ModelNameText.Foreground = (SolidColorBrush)FindResource("TextPrimary");
            if (!_isRunning)
                StatsLineText.Text = "模型已就绪 · 点击上方按钮或按 Ctrl+Shift+H 启动";
        }
        else
        {
            ModelNameText.Text = "未找到 best.onnx 模型文件";
            ModelNameText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            StatsLineText.Text = "请将 best.onnx 放在程序同目录，或点击右侧手动选择";
        }
    }

    private async void ToggleRunButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleRunningAsync();
    }

    private VideoProcessWindow? _videoWindow;

    private void OpenVideoStudio_Click(object sender, RoutedEventArgs e)
    {
        if (_videoWindow != null && _videoWindow.IsVisible)
        {
            _videoWindow.Activate();
            return;
        }
        _videoWindow = new VideoProcessWindow(_settings) { Owner = this };
        _videoWindow.Closed += (_, _) =>
        {
            _videoWindow = null;
            _uiReady = false;
            ApplySettingsToUi();
            _uiReady = true;
        };
        _videoWindow.Show();
    }

    private async Task ToggleRunningAsync()
    {
        if (_isInitializing) return;
        if (_isRunning)
        {
            await StopMaskingAsync();
        }
        else
        {
            await StartMaskingAsync();
        }
    }

    private async Task StartMaskingAsync()
    {
        _settings.ResolveDefaultModelIfMissing();
        if (string.IsNullOrWhiteSpace(_settings.ModelPath) || !File.Exists(_settings.ModelPath))
        {
            System.Windows.MessageBox.Show(
                "未找到 ONNX 模型文件（best.onnx）。\n请将 best.onnx 放到 SubVeil.exe 同目录，或点击下方「选择模型」。",
                "SubVeil", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_selectedTarget == null)
        {
            RefreshTargetList();
            if (_selectedTarget == null)
            {
                System.Windows.MessageBox.Show("当前没有可捕获的屏幕或窗口。", "SubVeil");
                return;
            }
        }

        _isInitializing = true;
        ToggleRunButton.IsEnabled = false;
        StatusText.Text = "加载模型...";

        try
        {
            if (_detector == null)
            {
                string modelPath = _settings.ModelPath;
                bool useGpu = _settings.UseGpu;
                _detector = await Task.Run(() => new SubtitleDetector(modelPath, useGpu));
            }

            lock (_stateLock)
            {
                _tracker.Reset(1, 1);
                _latestFrameBgra = null;
                _avgDetectMs = 0;
                _activeBoxCount = 0;
            }

            // Pre-initialize WDA_EXCLUDEFROMCAPTURE mask tile pool before capture begins
            _overlay.EnsureInitialized();

            _workerCts = new CancellationTokenSource();
            var ct = _workerCts.Token;
            _isRunning = true;
            _workerTask = Task.Run(() => DetectionWorkerLoop(ct), ct);
            _renderTimer.Start();

            UpdateRunningUi(true);
        }
        catch (Exception ex)
        {
            _isRunning = false;
            System.Windows.MessageBox.Show($"启动失败：{ex.Message}", "SubVeil", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateRunningUi(false);
        }
        finally
        {
            _isInitializing = false;
            ToggleRunButton.IsEnabled = true;
        }
    }

    private async Task StopMaskingAsync()
    {
        _isRunning = false;
        _renderTimer.Stop();

        if (_workerCts != null)
        {
            _workerCts.Cancel();
            if (_workerTask != null)
            {
                try { await _workerTask; } catch { }
            }
            _workerCts.Dispose();
            _workerCts = null;
            _workerTask = null;
        }

        _overlay.HideAll();
        UpdateRunningUi(false);
    }

    private void UpdateRunningUi(bool running)
    {
        _tray.SetRunningState(running);
        if (running)
        {
            ToggleRunButton.Background = (SolidColorBrush)FindResource("DangerBrush");
            ToggleButtonText.Text = "停止实时遮挡";
            ToggleIcon.Data = Geometry.Parse("M 0 0 H 10 V 10 H 0 Z");
            StatusDot.Fill = (SolidColorBrush)FindResource("AccentBrush");
            StatusText.Text = "运行中";
            StatusText.Foreground = (SolidColorBrush)FindResource("TextPrimary");
        }
        else
        {
            ToggleRunButton.Background = (SolidColorBrush)FindResource("AccentBrush");
            ToggleButtonText.Text = "开始实时遮挡";
            ToggleIcon.Data = Geometry.Parse("M 0 0 L 9 5.5 L 0 11 Z");
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(98, 104, 118));
            StatusText.Text = "待机中";
            StatusText.Foreground = (SolidColorBrush)FindResource("TextSecondary");
            StatsLineText.Text = "模型已就绪 · 点击上方按钮或按 Ctrl+Shift+H 启动";
        }
    }

    private CaptureRect ComputeBottomRoi(CaptureRect fullBounds)
    {
        double ratio = Math.Clamp(_settings.RoiBottomPercent / 100.0, 0.20, 0.45);
        int roiH = Math.Max(64, (int)Math.Round(fullBounds.Height * ratio));
        int roiY = fullBounds.Y + fullBounds.Height - roiH;
        return new CaptureRect(fullBounds.X, roiY, fullBounds.Width, roiH);
    }

    private void DetectionWorkerLoop(CancellationToken ct)
    {
        WgcCapturer? wgc = null;
        try
        {
            wgc = new WgcCapturer();
        }
        catch
        {
            wgc = null;
        }

        using var fallbackCapturer = new ScreenCapturer();
        using var _wgcDispose = wgc;

        byte[] capBufA = Array.Empty<byte>();
        byte[] capBufB = Array.Empty<byte>();
        bool useA = true;
        var sw = new Stopwatch();

        while (!ct.IsCancellationRequested)
        {
            int targetFps = Math.Clamp(_settings.DetectFps, 1, 60);
            double frameBudgetMs = 1000.0 / targetFps;
            sw.Restart();

            var target = _selectedTarget;
            if (target == null || !ScreenCapturer.TryResolveTargetBounds(target, out var fullBounds))
            {
                wgc?.StopSession();
                lock (_stateLock)
                {
                    _tracker.Reset(1, 1);
                    _activeBoxCount = 0;
                }
                Thread.Sleep(150);
                continue;
            }

            double bottomRatio = Math.Clamp(_settings.RoiBottomPercent / 100.0, 0.20, 0.45);
            ref byte[] curBuf = ref (useA ? ref capBufA : ref capBufB);

            bool capturedNewFrame = false;
            int roiW = 0, roiH = 0, stride = 0;
            CaptureRect roi = ComputeBottomRoi(fullBounds);

            if (wgc != null && wgc.EnsureTarget(target, fullBounds))
            {
                _usingWgc = true;
                if (wgc.TryGrabBottomRoi(bottomRatio, ref curBuf, out roiW, out roiH, out stride, out int fw, out int fh))
                {
                    capturedNewFrame = true;
                    // For WGC window capture, align to GetWindowRect (matches WGC ContentSize including window frame)
                    int baseX = fullBounds.X;
                    int baseBottom = fullBounds.Y + fullBounds.Height;
                    if (!target.IsMonitor && NativeMethods.GetWindowRect(target.WindowHandle, out var rawRect))
                    {
                        baseX = rawRect.Left;
                        baseBottom = rawRect.Bottom;
                    }
                    roi = new CaptureRect(baseX, baseBottom - roiH, roiW, roiH);
                }
                // Note: if WGC has no new frame (screen/video is static or paused), keep existing masks steady!
            }
            else
            {
                _usingWgc = false;
                if (fallbackCapturer.CaptureRegionBgra(roi, ref curBuf, out stride))
                {
                    capturedNewFrame = true;
                    roiW = roi.Width;
                    roiH = roi.Height;
                }
            }

            if (capturedNewFrame && _detector != null && roiW > 0 && roiH > 0)
            {
                var detSw = Stopwatch.StartNew();
                var dets = _detector.DetectBgra(curBuf, roiW, roiH, stride, confThresh: 0.25f, iouThresh: 0.45f);
                detSw.Stop();

                double nowSec = _clock.Elapsed.TotalSeconds;
                lock (_stateLock)
                {
                    var boxes = _tracker.Update(dets, curBuf, roiW, roiH, stride, nowSec);
                    _latestFrameBgra = curBuf;
                    _latestW = roiW;
                    _latestH = roiH;
                    _latestStride = stride;
                    _latestRoi = roi;
                    _activeBoxCount = boxes.Count;
                    _lastRawZhCount = dets.Count(d => d.ClassId == Detection.ClsZhSub);
                    _frameSeq++;
                    double ms = detSw.Elapsed.TotalMilliseconds;
                    _avgDetectMs = _avgDetectMs <= 0 ? ms : (0.85 * _avgDetectMs + 0.15 * ms);
                }
                useA = !useA;
            }
            else if (_usingWgc)
            {
                // Even if screen is static, keep overlay bounds synced if user drags a paused window
                lock (_stateLock)
                {
                    if (_latestW > 0 && _latestH > 0)
                    {
                        int alignedY = fullBounds.Y + fullBounds.Height - _latestH;
                        _latestRoi = new CaptureRect(fullBounds.X, alignedY, _latestW, _latestH);
                    }
                }
            }

            int sleepMs = (int)Math.Max(2, frameBudgetMs - sw.Elapsed.TotalMilliseconds);
            if (sleepMs > 0)
            {
                try { Task.Delay(sleepMs, ct).Wait(ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void RenderTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isRunning) return;

        int peekVk = _settings.GetPeekVirtualKey();
        bool peeking = peekVk != 0 && NativeMethods.IsKeyDown(peekVk);

        List<TrackedMaskBox> boxes;
        byte[]? frameBgra;
        int w, h, stride;
        CaptureRect roi;
        double avgMs;
        long seq;

        lock (_stateLock)
        {
            roi = _latestRoi;
            w = _latestW;
            h = _latestH;
            stride = _latestStride;
            frameBgra = _latestFrameBgra;
            avgMs = _avgDetectMs;
            seq = _frameSeq;
            boxes = w > 0 && h > 0 ? _tracker.GetBoxes(_clock.Elapsed.TotalSeconds) : new List<TrackedMaskBox>();
        }

        bool hasNewFrame = seq != _renderedSeq;
        _renderedSeq = seq;

        if (roi.Width > 0 && roi.Height > 0)
        {
            _overlay.RenderMasks(roi, boxes, frameBgra, w, h, stride, _settings, peeking, hasNewFrame);
        }

        if (peeking)
        {
            StatusText.Text = "临时透视中";
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(235, 180, 72));
        }
        else
        {
            StatusText.Text = avgMs > 0 ? $"运行中 · {avgMs:F0}ms" : "运行中";
            StatusDot.Fill = (SolidColorBrush)FindResource("AccentBrush");
        }

        string capTag = _usingWgc ? "WGC" : "GDI";
        string devTag = _detector?.ProviderLabel ?? (_settings.UseGpu ? "GPU" : "CPU");
        StatsLineText.Text = $"{devTag} · {capTag} · 检出 {_lastRawZhCount} / 遮挡 {boxes.Count} 行 · {_settings.DetectFps} FPS";
    }

    // --- UI Event Handlers ---

    private void CaptureMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        RefreshTargetList();
    }

    private void RefreshTargets_Click(object sender, RoutedEventArgs e) => RefreshTargetList();

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedTarget = TargetCombo.SelectedItem as CaptureTarget;
        lock (_stateLock) { _tracker.Reset(1, 1); }
    }

    private void RoiSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.RoiBottomPercent = Math.Round(RoiSlider.Value);
        RoiValueText.Text = $"{(int)_settings.RoiBottomPercent}%";
        _settings.Save();
    }

    private void MaskStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (StyleBlurRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.LiveBlur;
        else if (StyleSolidRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.SolidDark;
        else if (StyleDebugRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.DebugBox;
        UpdateMaskStyleRows();
        _settings.Save();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.MaskOpacity = OpacitySlider.Value / 100.0;
        OpacityValueText.Text = $"{(int)OpacitySlider.Value}%";
        _settings.Save();
    }

    private void BlurSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.BlurRadius = (int)BlurSlider.Value;
        BlurValueText.Text = $"{_settings.BlurRadius}";
        _settings.Save();
    }

    private void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.CornerRadius = RadiusSlider.Value;
        RadiusValueText.Text = $"{(int)RadiusSlider.Value}px";
        _settings.Save();
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _settings.MaskColorHex = hex;
            _settings.Save();
        }
    }

    private void CommitFpsText()
    {
        if (int.TryParse(FpsTextBox.Text.Trim(), out int val))
        {
            val = Math.Clamp(val, 1, 60);
            _settings.DetectFps = val;
            FpsTextBox.Text = val.ToString();
            _settings.Save();
        }
        else
        {
            FpsTextBox.Text = Math.Clamp(_settings.DetectFps, 1, 60).ToString();
        }
    }

    private void FpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int fps))
        {
            _settings.DetectFps = Math.Clamp(fps, 1, 60);
            FpsTextBox.Text = _settings.DetectFps.ToString();
            _settings.Save();
        }
    }

    private void FpsTextBox_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    private void FpsTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady) return;
        if (int.TryParse(FpsTextBox.Text.Trim(), out int val) && val >= 1 && val <= 60)
        {
            _settings.DetectFps = val;
            _settings.Save();
        }
    }

    private void FpsTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            CommitFpsText();
            System.Windows.Input.Keyboard.ClearFocus();
        }
    }

    private void FpsTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        CommitFpsText();
    }

    private async void UseGpuCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.UseGpu = UseGpuCheck.IsChecked == true;
        _settings.Save();

        bool wasRunning = _isRunning;
        if (wasRunning) await StopMaskingAsync();
        _detector?.Dispose();
        _detector = null;
        if (wasRunning) await StartMaskingAsync();
    }

    private void PeekKeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || PeekKeyCombo.SelectedIndex < 0) return;
        _settings.PeekKey = (PeekKeyOption)PeekKeyCombo.SelectedIndex;
        _settings.Save();
    }

    private void OptionSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.ProtectForeignSubtitles = ForeignProtectCheck.IsChecked == true;
        _settings.ProgressiveLookahead = LookaheadCheck.IsChecked == true;
        SyncTrackerOptions();
        _settings.Save();
    }

    private async void BrowseModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 SubVeil ONNX 模型",
            Filter = "ONNX Model (*.onnx)|*.onnx|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        bool wasRunning = _isRunning;
        if (wasRunning) await StopMaskingAsync();

        _detector?.Dispose();
        _detector = null;
        _settings.ModelPath = dlg.FileName;
        _settings.Save();
        UpdateModelFooter();

        if (wasRunning) await StartMaskingAsync();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settings.MinimizeToTray)
            Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose && _isRunning && _settings.MinimizeToTray)
        {
            // Hide to tray cleanly while masking is active; exit via tray menu or stop first
            e.Cancel = true;
            Hide();
            return;
        }

        _renderTimer.Stop();
        if (_workerCts != null)
        {
            _workerCts.Cancel();
            try { if (_workerTask != null) await _workerTask; } catch { }
            _workerCts.Dispose();
        }

        if (_selfHwnd != IntPtr.Zero)
            NativeMethods.UnregisterHotKey(_selfHwnd, HotkeyToggleId);
        _hwndSource?.RemoveHook(WndProc);

        _overlay.CloseAll();
        _detector?.Dispose();
        _tray.Dispose();
    }
}
