using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SubVeil.Core;

namespace SubVeil.UI;

public partial class VideoProcessWindow : Window
{
    private readonly AppSettings _settings;
    private readonly VideoProcessor _processor;

    private SubtitleDetector? _detector;
    private bool _detectorUseGpu;
    private VideoMetadata? _meta;

    // Cached raw BGRA frame & detections at current preview timestamp so visual tweaks re-render in <15ms
    private byte[]? _previewRawBgra;
    private byte[]? _previewRenderBuf;
    private WriteableBitmap? _previewBitmap;
    private List<TrackedMaskBox> _previewBoxes = new();
    private int _previewRoiY;
    private int _previewOtherCount;
    private double _previewDetectMs;

    private CancellationTokenSource? _seekCts;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _ffmpegInstallCts;
    private string? _lastClipPath;
    private string? _lastOutputPath;
    private bool _uiReady;
    private bool _isProcessing;
    private bool _isInstallingFfmpeg;

    public VideoProcessWindow(AppSettings sharedSettings)
    {
        InitializeComponent();
        _settings = sharedSettings;
        _processor = new VideoProcessor(_settings.FfmpegDir);
        Icon = TrayIconHelper.CreateWindowIconSource();

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.EnableDarkTitleBar(hwnd);
        };
        Loaded += (_, _) =>
        {
            SyncControlsFromSettings();
            _uiReady = true;
            RefreshFfmpegBanner();
        };
        Closing += VideoProcessWindow_Closing;
    }

    private void RefreshFfmpegBanner()
    {
        if (_processor.IsFfmpegAvailable)
        {
            FfmpegMissingBanner.Visibility = Visibility.Collapsed;
            ProgressStatusText.Foreground = (SolidColorBrush)FindResource("TextSecondary");
            if (_meta == null)
                ProgressStatusText.Text = "先预览画面或生成测试片段，确认遮挡效果满意后再处理完整视频";
        }
        else
        {
            FfmpegMissingBanner.Visibility = Visibility.Visible;
            ProgressStatusText.Text = "离线视频处理需要先配置 FFmpeg（可点击上方「一键内置安装」自动下载到本地目录）";
            ProgressStatusText.Foreground = (SolidColorBrush)FindResource("TextSecondary");
        }
    }

    private async Task<bool> EnsureFfmpegBeforeVideoActionAsync()
    {
        if (_processor.IsFfmpegAvailable) return true;
        if (_isInstallingFfmpeg)
        {
            System.Windows.MessageBox.Show("正在后台下载并安装 FFmpeg，请稍候完成后再试。", "SubVeil", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var res = System.Windows.MessageBox.Show(
            "当前未检测到 FFmpeg 组件（不影响实时屏幕遮挡，仅离线视频处理需要）。\n\n是否立即使用内置安装器将 FFmpeg 下载并解压到 SubVeil 本地目录？\n\n• 点击「是」：自动下载安装（约 115 MB）\n• 点击「否」：你也可以在上方横幅手动指定本地 ffmpeg.exe 或自行安装",
            "SubVeil · 需要 FFmpeg",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (res == MessageBoxResult.Yes)
        {
            await RunBuiltInFfmpegInstallAsync();
            return _processor.IsFfmpegAvailable;
        }
        return false;
    }

    private async void InstallFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstallingFfmpeg)
        {
            _ffmpegInstallCts?.Cancel();
            return;
        }
        await RunBuiltInFfmpegInstallAsync();
    }

    private async Task RunBuiltInFfmpegInstallAsync()
    {
        if (_isInstallingFfmpeg) return;
        _isInstallingFfmpeg = true;
        _ffmpegInstallCts = new CancellationTokenSource();
        var ct = _ffmpegInstallCts.Token;

        InstallFfmpegButton.Background = (SolidColorBrush)FindResource("DangerBrush");
        InstallFfmpegBtnText.Text = "取消下载";
        LocateFfmpegButton.IsEnabled = false;
        SelectVideoButton.IsEnabled = false;
        FfmpegProgressRow.Visibility = Visibility.Visible;
        SetFfmpegProgressRatio(0);

        try
        {
            var prog = new Progress<(double Percent, string Status)>(p =>
            {
                SetFfmpegProgressRatio(p.Percent / 100.0);
                FfmpegInstallStatusText.Text = p.Status;
            });

            string installedDir = await _processor.InstallFfmpegLocallyAsync(prog, ct);
            _settings.FfmpegDir = installedDir;
            _settings.Save();

            RefreshFfmpegBanner();
            ProgressStatusText.Text = $"FFmpeg 内置安装完成（{installedDir}），现在可以选择或拖入视频开始预览";
        }
        catch (OperationCanceledException)
        {
            FfmpegInstallStatusText.Text = "已取消内置安装，你可以稍后重试或手动指定本地 ffmpeg.exe。";
            FfmpegProgressRow.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            FfmpegInstallStatusText.Text = $"内置安装失败：{ex.Message}";
            FfmpegProgressRow.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show(
                $"内置安装 FFmpeg 失败：{ex.Message}\n\n你也可以点击「官网下载」或运行 `winget install Gyan.FFmpeg` 手动安装。",
                "SubVeil",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _isInstallingFfmpeg = false;
            _ffmpegInstallCts?.Dispose();
            _ffmpegInstallCts = null;
            InstallFfmpegButton.Background = (SolidColorBrush)FindResource("AccentBrush");
            InstallFfmpegBtnText.Text = "一键内置安装";
            LocateFfmpegButton.IsEnabled = true;
            SelectVideoButton.IsEnabled = true;
        }
    }

    private void SetFfmpegProgressRatio(double ratio)
    {
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        if (FfmpegProgressFill.Parent is Grid g && g.ActualWidth > 0)
            FfmpegProgressFill.Width = g.ActualWidth * ratio;
    }

    private void LocateFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本机已安装的 ffmpeg.exe",
            Filter = "ffmpeg.exe|ffmpeg.exe|可执行文件 (*.exe)|*.exe",
        };
        if (dlg.ShowDialog(this) != true) return;

        string? dir = Path.GetDirectoryName(dlg.FileName);
        if (string.IsNullOrWhiteSpace(dir)) return;

        _processor.RefreshFfmpegPaths(dir);
        if (_processor.IsFfmpegAvailable)
        {
            _settings.FfmpegDir = dir;
            _settings.Save();
            RefreshFfmpegBanner();
            ProgressStatusText.Text = $"已关联本地 FFmpeg：{dir}";
        }
        else
        {
            System.Windows.MessageBox.Show(
                "所选目录中需要同时包含 ffmpeg.exe 与 ffprobe.exe，请重新选择 FFmpeg 的 bin 目录。",
                "SubVeil",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OpenFfmpegDocs_Click(object sender, RoutedEventArgs e) =>
        OpenWithShell(VideoProcessor.OfficialFfmpegPageUrl);

    private void SyncControlsFromSettings()
    {
        StyleBlurRadio.IsChecked = _settings.MaskStyle == MaskStyle.LiveBlur;
        StyleSolidRadio.IsChecked = _settings.MaskStyle == MaskStyle.SolidDark;
        StyleDebugRadio.IsChecked = _settings.MaskStyle == MaskStyle.DebugBox;
        UpdateMaskStyleRows();

        OpacitySlider.Value = Math.Clamp(Math.Round(_settings.MaskOpacity * 100), 45, 100);
        OpacityValueText.Text = $"{(int)OpacitySlider.Value}%";

        BlurSlider.Value = Math.Clamp(_settings.BlurRadius, 8, 36);
        BlurValueText.Text = $"{(int)BlurSlider.Value}";

        RadiusSlider.Value = Math.Clamp(_settings.CornerRadius, 0, 16);
        RadiusValueText.Text = $"{(int)RadiusSlider.Value}px";

        RoiSlider.Value = Math.Clamp(_settings.RoiBottomPercent, 20, 45);
        RoiValueText.Text = $"{(int)RoiSlider.Value}%";

        FpsTextBox.Text = Math.Clamp(_settings.DetectFps, 1, 60).ToString();
        UseGpuCheck.IsChecked = _settings.UseGpu;
        ForeignProtectCheck.IsChecked = _settings.ProtectForeignSubtitles;
        LookaheadCheck.IsChecked = _settings.ProgressiveLookahead;
    }

    private void UpdateMaskStyleRows()
    {
        if (BlurRow == null || ColorRow == null) return;
        BlurRow.Visibility = _settings.MaskStyle == MaskStyle.LiveBlur ? Visibility.Visible : Visibility.Collapsed;
        ColorRow.Visibility = _settings.MaskStyle == MaskStyle.SolidDark ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<SubtitleDetector> EnsureDetectorAsync()
    {
        if (_detector != null && _detectorUseGpu == _settings.UseGpu)
            return _detector;

        _settings.ResolveDefaultModelIfMissing();
        if (string.IsNullOrWhiteSpace(_settings.ModelPath) || !File.Exists(_settings.ModelPath))
            throw new FileNotFoundException("未找到 best.onnx 模型文件，请先在主窗口配置模型。");

        _detector?.Dispose();
        _detector = null;

        string path = _settings.ModelPath;
        bool useGpu = _settings.UseGpu;
        _detector = await Task.Run(() => new SubtitleDetector(path, useGpu));
        _detectorUseGpu = useGpu;
        return _detector;
    }

    // --- Video Selection & Drag-Drop ---

    private async void SelectVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || _isInstallingFfmpeg) return;
        if (!await EnsureFfmpegBeforeVideoActionAsync()) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要添加字幕遮挡的视频",
            Filter = "视频文件 (*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.ts)|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.ts|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true)
            await LoadVideoAsync(dlg.FileName);
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!_isProcessing && !_isInstallingFfmpeg && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (_isProcessing || _isInstallingFfmpeg || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (!await EnsureFfmpegBeforeVideoActionAsync()) return;
            await LoadVideoAsync(files[0]);
        }
    }

    private async Task LoadVideoAsync(string path)
    {
        try
        {
            ProgressStatusText.Text = "正在解析视频信息并加载检测模型...";
            ProgressStatusText.Foreground = (SolidColorBrush)FindResource("TextSecondary");

            var meta = await _processor.ProbeAsync(path);
            await EnsureDetectorAsync();

            _meta = meta;
            _lastClipPath = null;
            _previewRawBgra = null;
            _previewRenderBuf = new byte[meta.Width * meta.Height * 4];
            _previewBitmap = new WriteableBitmap(meta.Width, meta.Height, 96, 96, PixelFormats.Bgra32, null);
            PreviewImage.Source = _previewBitmap;

            FileNameText.Text = Path.GetFileName(meta.FilePath);
            MetaInfoText.Text = $"{meta.Width}×{meta.Height} · {meta.Fps:F2} FPS · {meta.VideoCodec.ToUpperInvariant()} · {meta.BitrateText} · {meta.FileSizeText} · 音轨 {meta.AudioSummary}";

            string dir = Path.GetDirectoryName(meta.FilePath) ?? Environment.CurrentDirectory;
            string stem = Path.GetFileNameWithoutExtension(meta.FilePath);
            string ext = Path.GetExtension(meta.FilePath);
            if (string.IsNullOrWhiteSpace(ext) || !(ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)))
                ext = ".mp4";
            OutputPathTextBox.Text = Path.Combine(dir, $"{stem}_subveil{ext}");

            _uiReady = false;
            TimelineSlider.Minimum = 0;
            TimelineSlider.Maximum = Math.Max(0.1, meta.DurationSec);
            double initTs = Math.Min(meta.DurationSec * 0.15, Math.Max(0.0, meta.DurationSec - 1.0));
            TimelineSlider.Value = initTs;
            _uiReady = true;

            ClipStartTextBox.Text = VideoMetadata.FormatTime(initTs);
            UpdateTimeLabel(initTs);

            EmptyDropHint.Visibility = Visibility.Collapsed;
            PreviewModeBar.Visibility = Visibility.Visible;
            PreviewStatsBadge.Visibility = Visibility.Visible;
            SetVideoLoadedControlsEnabled(true);
            PlayClipButton.IsEnabled = false;
            OpenOutputDirBtn.Visibility = Visibility.Collapsed;
            SetProgressRatio(0);

            await SeekAndPreviewAsync(initTs);
            ProgressStatusText.Text = "已加载视频 · 拖动进度条或调节右侧参数可即时预览遮挡效果";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"加载视频失败：{ex.Message}", "SubVeil", MessageBoxButton.OK, MessageBoxImage.Error);
            ProgressStatusText.Text = $"加载失败：{ex.Message}";
        }
    }

    private void SetVideoLoadedControlsEnabled(bool enabled)
    {
        TimelineSlider.IsEnabled = enabled;
        StepBack5Btn.IsEnabled = enabled;
        StepBack1Btn.IsEnabled = enabled;
        StepFwd1Btn.IsEnabled = enabled;
        StepFwd5Btn.IsEnabled = enabled;
        UseCurrentTimeBtn.IsEnabled = enabled;
        RenderClipButton.IsEnabled = enabled;
        BrowseOutputBtn.IsEnabled = enabled;
        StartFullExportButton.IsEnabled = enabled;
    }

    // --- Interactive Frame Preview ---

    private async Task SeekAndPreviewAsync(double tsSec)
    {
        var meta = _meta;
        if (meta == null) return;

        _seekCts?.Cancel();
        _seekCts = new CancellationTokenSource();
        var ct = _seekCts.Token;

        try
        {
            var raw = await _processor.ExtractFrameBgraAsync(meta, tsSec, ct);
            if (ct.IsCancellationRequested) return;
            _previewRawBgra = raw;
            await DetectAndRenderPreviewAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PreviewStatsText.Text = $"抽帧失败：{ex.Message}";
        }
    }

    private async Task DetectAndRenderPreviewAsync(CancellationToken ct = default)
    {
        var meta = _meta;
        var raw = _previewRawBgra;
        if (meta == null || raw == null) return;

        var det = await EnsureDetectorAsync();
        double bottomRatio = Math.Clamp(_settings.RoiBottomPercent / 100.0, 0.20, 0.45);
        int roiH = Math.Max(64, (int)Math.Round(meta.Height * bottomRatio));
        int roiY = meta.Height - roiH;
        int stride = meta.Width * 4;
        int roiBytes = stride * roiH;

        var (boxes, otherCnt, ms) = await Task.Run(() =>
        {
            var roiBuf = new byte[roiBytes];
            Buffer.BlockCopy(raw, roiY * stride, roiBuf, 0, roiBytes);

            var sw = Stopwatch.StartNew();
            var dets = det.DetectBgra(roiBuf, meta.Width, roiH, stride, confThresh: 0.25f, iouThresh: 0.45f);
            sw.Stop();

            // Run StreamTracker twice on single preview frame so confirmed boxes match steady video playback
            var tracker = new StreamTracker();
            tracker.Options.ConfMin = (float)_settings.ConfidenceThreshold;
            tracker.Options.ProtectForeignSubtitles = _settings.ProtectForeignSubtitles;
            tracker.Options.ProgressiveLookahead = false;
            tracker.Reset(meta.Width, roiH);
            tracker.Update(dets, roiBuf, meta.Width, roiH, stride, 0.0);
            var confirmed = tracker.Update(dets, roiBuf, meta.Width, roiH, stride, 0.2);

            int ot = dets.Count(d => d.ClassId == Detection.ClsOtherSub && d.Conf >= 0.35f);
            return (confirmed, ot, sw.Elapsed.TotalMilliseconds);
        }, ct);

        if (ct.IsCancellationRequested) return;
        _previewBoxes = boxes;
        _previewRoiY = roiY;
        _previewOtherCount = otherCnt;
        _previewDetectMs = ms;

        RedrawCachedPreview();
    }

    private void RedrawCachedPreview()
    {
        var meta = _meta;
        var raw = _previewRawBgra;
        var renderBuf = _previewRenderBuf;
        var wb = _previewBitmap;
        if (meta == null || raw == null || renderBuf == null || wb == null) return;

        int stride = meta.Width * 4;
        Buffer.BlockCopy(raw, 0, renderBuf, 0, raw.Length);

        bool showOriginal = ViewOriginalRadio.IsChecked == true;
        bool showSplit = ViewSplitRadio.IsChecked == true;

        if (!showOriginal && _previewBoxes.Count > 0)
        {
            VideoMaskRenderer.ApplyMasksInPlace(
                renderBuf, meta.Width, meta.Height, stride, _previewRoiY, _previewBoxes, _settings
            );

            if (showSplit)
            {
                // Restore left half from original raw BGRA + draw crisp 2px vertical divider line
                int midX = meta.Width / 2;
                int leftBytes = midX * 4;
                for (int y = 0; y < meta.Height; y++)
                {
                    int row = y * stride;
                    Buffer.BlockCopy(raw, row, renderBuf, row, leftBytes);
                    int div = row + leftBytes;
                    if (div + 7 < renderBuf.Length)
                    {
                        renderBuf[div] = 180; renderBuf[div + 1] = 210; renderBuf[div + 2] = 65; renderBuf[div + 3] = 255;
                        renderBuf[div + 4] = 180; renderBuf[div + 5] = 210; renderBuf[div + 6] = 65; renderBuf[div + 7] = 255;
                    }
                }
            }
        }

        wb.WritePixels(new Int32Rect(0, 0, meta.Width, meta.Height), renderBuf, stride, 0);

        string dev = _detector?.ProviderLabel ?? "CPU";
        string splitHint = showSplit ? " · 左：原画面 / 右：遮挡后" : "";
        PreviewStatsText.Text = $"{dev} ({_previewDetectMs:F1}ms) · 遮挡 {_previewBoxes.Count} 行中文 / 保护 {_previewOtherCount} 行外文{splitHint}";
    }

    private void UpdateTimeLabel(double ts)
    {
        double dur = _meta?.DurationSec ?? 0;
        TimeDisplayText.Text = $"{VideoMetadata.FormatTime(ts)} / {VideoMetadata.FormatTime(dur)}";
    }

    // --- Clip Test & Full Export ---

    private async void RenderClip_Click(object sender, RoutedEventArgs e)
    {
        if (_meta == null || _isProcessing) return;

        double startSec = ParseTimeInput(ClipStartTextBox.Text, TimelineSlider.Value);
        startSec = Math.Clamp(startSec, 0.0, Math.Max(0.0, _meta.DurationSec - 1.0));
        ClipStartTextBox.Text = VideoMetadata.FormatTime(startSec);

        double clipDur = 10.0;
        if (ClipDurationCombo.SelectedItem is ComboBoxItem cbi && double.TryParse(cbi.Tag?.ToString(), out double parsedDur))
            clipDur = parsedDur;

        string tempDir = Path.Combine(Path.GetTempPath(), "SubVeil_Preview");
        Directory.CreateDirectory(tempDir);
        string ext = Path.GetExtension(OutputPathTextBox.Text);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        string clipPath = Path.Combine(tempDir, $"{Path.GetFileNameWithoutExtension(_meta.FilePath)}_clip_{(int)startSec}s_{(int)clipDur}s{ext}");

        await RunExportJobAsync(clipPath, clipStartSec: startSec, clipDurationSec: clipDur, isClip: true);
    }

    private void PlayClip_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastClipPath) && File.Exists(_lastClipPath))
            OpenWithShell(_lastClipPath);
    }

    private async void StartFullExport_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing)
        {
            _exportCts?.Cancel();
            return;
        }
        if (_meta == null) return;

        string outPath = OutputPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            System.Windows.MessageBox.Show("请指定输出视频路径。", "SubVeil");
            return;
        }
        if (string.Equals(Path.GetFullPath(outPath), Path.GetFullPath(_meta.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            System.Windows.MessageBox.Show("输出路径不能与源视频相同，请修改输出文件名。", "SubVeil");
            return;
        }

        await RunExportJobAsync(outPath, clipStartSec: null, clipDurationSec: null, isClip: false);
    }

    private async Task RunExportJobAsync(string outputPath, double? clipStartSec, double? clipDurationSec, bool isClip)
    {
        var meta = _meta;
        if (meta == null) return;

        _isProcessing = true;
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;

        SetProcessingUi(true, isClip);
        SetProgressRatio(0);
        ProgressStatusText.Foreground = (SolidColorBrush)FindResource("TextSecondary");
        ProgressStatusText.Text = isClip ? "正在生成测试片段..." : "正在初始化完整视频遮挡导出...";

        try
        {
            var det = await EnsureDetectorAsync();
            var prog = new Progress<VideoProcessProgress>(p =>
            {
                SetProgressRatio(p.Percent / 100.0);
                string tag = isClip ? "测试片段" : "完整视频";
                ProgressStatusText.Text = $"{tag} {p.ProcessedFrames:N0} / {p.TotalFrames:N0} 帧 ({p.Percent:F1}%) · {p.SpeedX:F2}x · 剩余 {VideoMetadata.FormatTime(p.EtaSeconds)} · {p.EncoderLabel}";
            });

            var result = await _processor.ProcessVideoAsync(
                meta: meta,
                outputPath: outputPath,
                detector: det,
                settings: _settings,
                clipStartSec: clipStartSec,
                clipDurationSec: clipDurationSec,
                progress: prog,
                ct: ct
            );

            SetProgressRatio(1.0);
            if (isClip)
            {
                _lastClipPath = result.OutputPath;
                PlayClipButton.IsEnabled = true;
                ProgressStatusText.Text = $"测试片段已生成（{VideoMetadata.FormatBytes(result.OutputSizeBytes)} · 耗时 {result.ElapsedSeconds:F1}s · {result.EncoderLabel}），已自动打开播放预览";
                OpenWithShell(result.OutputPath);
            }
            else
            {
                _lastOutputPath = result.OutputPath;
                OpenOutputDirBtn.Visibility = Visibility.Visible;
                double sizeRatio = meta.FileSizeBytes > 0 ? (result.OutputSizeBytes * 100.0 / meta.FileSizeBytes) : 100.0;
                ProgressStatusText.Text = $"完整视频处理完成！输出 {VideoMetadata.FormatBytes(result.OutputSizeBytes)}（原体积 {sizeRatio:F0}% · 耗时 {VideoMetadata.FormatTime(result.ElapsedSeconds)} · {result.EncoderLabel}）";
            }
        }
        catch (OperationCanceledException)
        {
            SetProgressRatio(0);
            ProgressStatusText.Text = "已取消处理";
        }
        catch (Exception ex)
        {
            SetProgressRatio(0);
            ProgressStatusText.Text = $"处理失败：{ex.Message}";
            ProgressStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            System.Windows.MessageBox.Show($"处理失败：{ex.Message}", "SubVeil", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isProcessing = false;
            _exportCts?.Dispose();
            _exportCts = null;
            SetProcessingUi(false, isClip);
        }
    }

    private void SetProcessingUi(bool busy, bool isClip)
    {
        SelectVideoButton.IsEnabled = !busy;
        RenderClipButton.IsEnabled = !busy && _meta != null;
        BrowseOutputBtn.IsEnabled = !busy && _meta != null;
        TimelineSlider.IsEnabled = !busy && _meta != null;
        StepBack5Btn.IsEnabled = !busy && _meta != null;
        StepBack1Btn.IsEnabled = !busy && _meta != null;
        StepFwd1Btn.IsEnabled = !busy && _meta != null;
        StepFwd5Btn.IsEnabled = !busy && _meta != null;
        UseCurrentTimeBtn.IsEnabled = !busy && _meta != null;
        UseGpuCheck.IsEnabled = !busy;

        if (busy)
        {
            StartFullExportButton.IsEnabled = true;
            StartFullExportButton.Background = (SolidColorBrush)FindResource("DangerBrush");
            StartFullExportText.Text = isClip ? "取消片段" : "取消处理";
        }
        else
        {
            StartFullExportButton.IsEnabled = _meta != null;
            StartFullExportButton.Background = (SolidColorBrush)FindResource("AccentBrush");
            StartFullExportText.Text = "确认并处理完整视频";
        }
    }

    private void SetProgressRatio(double ratio)
    {
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        if (ProgressFill.Parent is Grid g && g.ActualWidth > 0)
            ProgressFill.Width = g.ActualWidth * ratio;
    }

    // --- UI Event Handlers ---

    private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        UpdateTimeLabel(TimelineSlider.Value);
    }

    private async void TimelineSlider_Commit(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_uiReady || _meta == null || _isProcessing) return;
        await SeekAndPreviewAsync(TimelineSlider.Value);
    }

    private async void StepTime_Click(object sender, RoutedEventArgs e)
    {
        if (_meta == null || _isProcessing) return;
        if (sender is System.Windows.Controls.Button btn && double.TryParse(btn.Tag?.ToString(), out double delta))
        {
            double next = Math.Clamp(TimelineSlider.Value + delta, 0.0, Math.Max(0.0, _meta.DurationSec - 0.1));
            _uiReady = false;
            TimelineSlider.Value = next;
            _uiReady = true;
            UpdateTimeLabel(next);
            await SeekAndPreviewAsync(next);
        }
    }

    private void UseCurrentTime_Click(object sender, RoutedEventArgs e)
    {
        if (_meta == null) return;
        ClipStartTextBox.Text = VideoMetadata.FormatTime(TimelineSlider.Value);
    }

    private void PreviewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        RedrawCachedPreview();
    }

    private void StyleOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (StyleBlurRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.LiveBlur;
        else if (StyleSolidRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.SolidDark;
        else if (StyleDebugRadio.IsChecked == true) _settings.MaskStyle = MaskStyle.DebugBox;
        UpdateMaskStyleRows();
        _settings.Save();
        RedrawCachedPreview();
    }

    private void VisualSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.MaskOpacity = OpacitySlider.Value / 100.0;
        OpacityValueText.Text = $"{(int)OpacitySlider.Value}%";
        _settings.BlurRadius = (int)BlurSlider.Value;
        BlurValueText.Text = $"{_settings.BlurRadius}";
        _settings.CornerRadius = RadiusSlider.Value;
        RadiusValueText.Text = $"{(int)RadiusSlider.Value}px";
        _settings.Save();
        RedrawCachedPreview();
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _settings.MaskColorHex = hex;
            _settings.Save();
            RedrawCachedPreview();
        }
    }

    private async void RoiSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _settings.RoiBottomPercent = Math.Round(RoiSlider.Value);
        RoiValueText.Text = $"{(int)_settings.RoiBottomPercent}%";
        _settings.Save();
        if (!_isProcessing && _previewRawBgra != null)
            await DetectAndRenderPreviewAsync();
    }

    private async void DetectOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.ProtectForeignSubtitles = ForeignProtectCheck.IsChecked == true;
        _settings.ProgressiveLookahead = LookaheadCheck.IsChecked == true;
        _settings.Save();
        if (!_isProcessing && _previewRawBgra != null)
            await DetectAndRenderPreviewAsync();
    }

    private async void GpuSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.UseGpu = UseGpuCheck.IsChecked == true;
        _settings.Save();
        if (!_isProcessing && _previewRawBgra != null)
            await DetectAndRenderPreviewAsync();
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

    private void FpsTextBox_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsDigit);

    private void FpsTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady) return;
        if (int.TryParse(FpsTextBox.Text.Trim(), out int val) && val >= 1 && val <= 60)
        {
            _settings.DetectFps = val;
            _settings.Save();
        }
    }

    private void FpsTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        int val = int.TryParse(FpsTextBox.Text.Trim(), out int p) ? Math.Clamp(p, 1, 60) : _settings.DetectFps;
        _settings.DetectFps = val;
        FpsTextBox.Text = val.ToString();
        _settings.Save();
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (_meta == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "选择导出视频位置",
            Filter = "MP4 视频 (*.mp4)|*.mp4|MKV 视频 (*.mkv)|*.mkv",
            FileName = Path.GetFileName(OutputPathTextBox.Text),
            InitialDirectory = Path.GetDirectoryName(OutputPathTextBox.Text),
        };
        if (dlg.ShowDialog(this) == true)
            OutputPathTextBox.Text = dlg.FileName;
    }

    private void OpenOutputDir_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastOutputPath) && File.Exists(_lastOutputPath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastOutputPath}\"") { UseShellExecute = true });
        }
    }

    private void VideoProcessWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isProcessing || _isInstallingFfmpeg)
        {
            string msg = _isInstallingFfmpeg ? "正在下载安装 FFmpeg，确定要取消并关闭吗？" : "视频正在处理中，确定要取消并关闭吗？";
            var r = System.Windows.MessageBox.Show(msg, "SubVeil", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _exportCts?.Cancel();
            _ffmpegInstallCts?.Cancel();
        }
        _seekCts?.Cancel();
        _detector?.Dispose();
        _detector = null;
    }

    private static double ParseTimeInput(string text, double fallbackSec)
    {
        string s = text.Trim();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct))
            return direct;
        string[] parts = s.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            return m * 60 + sec;
        if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int mm) && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ss))
            return h * 3600 + mm * 60 + ss;
        return fallbackSec;
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }
}
