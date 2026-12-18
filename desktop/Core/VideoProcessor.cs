using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace SubVeil.Core;

public sealed record VideoMetadata(
    string FilePath,
    int Width,
    int Height,
    double Fps,
    double DurationSec,
    string VideoCodec,
    string PixFmt,
    long VideoBitrateBps,
    long TotalBitrateBps,
    long FileSizeBytes,
    bool HasAudio,
    string AudioSummary
)
{
    public long EstimatedFrames => Math.Max(1L, (long)Math.Round(DurationSec * Fps));
    public string FileSizeText => FormatBytes(FileSizeBytes);
    public string BitrateText => VideoBitrateBps > 0 ? $"{VideoBitrateBps / 1000.0:F0} kbps" : "自动";

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    public static string FormatTime(double sec)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}

public sealed record VideoProcessProgress(
    long ProcessedFrames,
    long TotalFrames,
    double SpeedX,
    double EtaSeconds,
    int ActiveMasks,
    string EncoderLabel
)
{
    public double Percent => TotalFrames > 0 ? Math.Clamp(ProcessedFrames * 100.0 / TotalFrames, 0.0, 100.0) : 0.0;
}

public sealed record VideoProcessResult(
    string OutputPath,
    long OutputSizeBytes,
    double ElapsedSeconds,
    long TotalFrames,
    string EncoderLabel
);

/// <summary>
/// High-quality in-place BGRA frame mask renderer matching SubVeil's live overlay styles
/// (multi-scale frosted blur / solid dark veil / debug box).
/// </summary>
public static class VideoMaskRenderer
{
    public static void ApplyMasksInPlace(
        byte[] bgra,
        int frameW,
        int frameH,
        int stride,
        int roiY,
        IReadOnlyList<TrackedMaskBox> boxes,
        AppSettings settings)
    {
        if (boxes.Count == 0 || frameW <= 0 || frameH <= 0)
            return;

        float opacity = (float)Math.Clamp(settings.MaskOpacity, 0.45, 1.0);
        float cornerR = (float)Math.Clamp(settings.CornerRadius, 0.0, 24.0);
        int blurRadius = Math.Clamp(settings.BlurRadius, 8, 36);

        (byte solidR, byte solidG, byte solidB) = ParseHexColor(settings.MaskColorHex);

        foreach (var box in boxes)
        {
            int x1 = Math.Clamp((int)MathF.Round(box.X1), 0, frameW - 1);
            int y1 = Math.Clamp(roiY + (int)MathF.Round(box.Y1), 0, frameH - 1);
            int x2 = Math.Clamp((int)MathF.Round(box.X2), x1 + 1, frameW);
            int y2 = Math.Clamp(roiY + (int)MathF.Round(box.Y2), y1 + 1, frameH);
            int bw = x2 - x1;
            int bh = y2 - y1;
            if (bw < 6 || bh < 6)
                continue;

            float r = MathF.Min(cornerR, MathF.Min(bw, bh) * 0.5f);

            switch (settings.MaskStyle)
            {
                case MaskStyle.LiveBlur:
                    ApplyFrostedBlurBox(bgra, frameW, frameH, stride, x1, y1, bw, bh, blurRadius, opacity, r);
                    break;
                case MaskStyle.SolidDark:
                    ApplySolidBox(bgra, stride, x1, y1, bw, bh, solidR, solidG, solidB, opacity, r);
                    break;
                case MaskStyle.DebugBox:
                    ApplyDebugBox(bgra, stride, x1, y1, bw, bh, r);
                    break;
            }
        }
    }

    private static void ApplyFrostedBlurBox(
        byte[] bgra, int frameW, int frameH, int stride,
        int x1, int y1, int bw, int bh,
        int blurRadius, float opacity, float cornerR)
    {
        int pad = Math.Max(16, blurRadius);
        int cx1 = Math.Max(0, x1 - pad);
        int cy1 = Math.Max(0, y1 - pad);
        int cx2 = Math.Min(frameW, x1 + bw + pad);
        int cy2 = Math.Min(frameH, y1 + bh + pad);
        int pw = cx2 - cx1;
        int ph = cy2 - cy1;

        int ds = blurRadius >= 26 ? 12 : (blurRadius >= 18 ? 9 : 6);
        int sw = Math.Max(4, pw / ds);
        int sh = Math.Max(2, ph / ds);

        var rBuf = new int[sw * sh];
        var gBuf = new int[sw * sh];
        var bBuf = new int[sw * sh];

        // Area downsample from BGRA patch
        for (int sy = 0; sy < sh; sy++)
        {
            int srcY = cy1 + (sy * ph) / sh;
            int rowOff = srcY * stride;
            int dstRow = sy * sw;
            for (int sx = 0; sx < sw; sx++)
            {
                int srcX = cx1 + (sx * pw) / sw;
                int o = rowOff + (srcX << 2);
                bBuf[dstRow + sx] = bgra[o];
                gBuf[dstRow + sx] = bgra[o + 1];
                rBuf[dstRow + sx] = bgra[o + 2];
            }
        }

        // 4-pass separable box blur on small grid (smooth heavy frosted glass with zero readable strokes)
        var tmpR = new int[sw * sh];
        var tmpG = new int[sw * sh];
        var tmpB = new int[sw * sh];
        int kr = Math.Max(2, blurRadius / 6);

        for (int pass = 0; pass < 4; pass++)
        {
            for (int y = 0; y < sh; y++)
            {
                int row = y * sw;
                for (int x = 0; x < sw; x++)
                {
                    int lx = Math.Max(0, x - kr);
                    int rx = Math.Min(sw - 1, x + kr);
                    int cnt = rx - lx + 1;
                    int sr = 0, sg = 0, sb = 0;
                    for (int k = lx; k <= rx; k++)
                    {
                        sr += rBuf[row + k];
                        sg += gBuf[row + k];
                        sb += bBuf[row + k];
                    }
                    tmpR[row + x] = sr / cnt;
                    tmpG[row + x] = sg / cnt;
                    tmpB[row + x] = sb / cnt;
                }
            }
            for (int x = 0; x < sw; x++)
            {
                for (int y = 0; y < sh; y++)
                {
                    int ty = Math.Max(0, y - kr);
                    int by = Math.Min(sh - 1, y + kr);
                    int cnt = by - ty + 1;
                    int sr = 0, sg = 0, sb = 0;
                    for (int k = ty; k <= by; k++)
                    {
                        int idx = k * sw + x;
                        sr += tmpR[idx];
                        sg += tmpG[idx];
                        sb += tmpB[idx];
                    }
                    int d = y * sw + x;
                    rBuf[d] = sr / cnt;
                    gBuf[d] = sg / cnt;
                    bBuf[d] = sb / cnt;
                }
            }
        }

        // Bilinearly upsample blurred patch back onto the exact rounded box with cool-charcoal frost tint
        float tintW = blurRadius >= 22 ? 0.50f : 0.42f;
        float sceneW = 1f - tintW;
        float scaleX = (float)(sw - 1) / Math.Max(1, pw - 1);
        float scaleY = (float)(sh - 1) / Math.Max(1, ph - 1);
        int offX = x1 - cx1;
        int offY = y1 - cy1;

        for (int dy = 0; dy < bh; dy++)
        {
            float fy = (offY + dy) * scaleY;
            int iy0 = Math.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int iy1 = Math.Min(sh - 1, iy0 + 1);
            float wy = fy - iy0;
            float wy0 = 1f - wy;

            int dstRow = (y1 + dy) * stride;
            int rRow0 = iy0 * sw;
            int rRow1 = iy1 * sw;

            for (int dx = 0; dx < bw; dx++)
            {
                float cov = RoundedRectCoverage(dx, dy, bw, bh, cornerR, out bool isBorder);
                if (cov <= 0f) continue;

                float fx = (offX + dx) * scaleX;
                int ix0 = Math.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int ix1 = Math.Min(sw - 1, ix0 + 1);
                float wx = fx - ix0;
                float wx0 = 1f - wx;

                float w00 = wx0 * wy0, w10 = wx * wy0, w01 = wx0 * wy, w11 = wx * wy;
                int i00 = rRow0 + ix0, i10 = rRow0 + ix1, i01 = rRow1 + ix0, i11 = rRow1 + ix1;

                float br = (rBuf[i00] * w00 + rBuf[i10] * w10 + rBuf[i01] * w01 + rBuf[i11] * w11) * sceneW + 20f * tintW;
                float bg = (gBuf[i00] * w00 + gBuf[i10] * w10 + gBuf[i01] * w01 + gBuf[i11] * w11) * sceneW + 23f * tintW;
                float bb = (bBuf[i00] * w00 + bBuf[i10] * w10 + bBuf[i01] * w01 + bBuf[i11] * w11) * sceneW + 29f * tintW;

                float a = opacity * cov;
                float invA = 1f - a;
                int o = dstRow + ((x1 + dx) << 2);

                float outB = bb * a + bgra[o] * invA;
                float outG = bg * a + bgra[o + 1] * invA;
                float outR = br * a + bgra[o + 2] * invA;

                if (isBorder)
                {
                    outB = outB * 0.82f + 255f * 0.18f;
                    outG = outG * 0.82f + 255f * 0.18f;
                    outR = outR * 0.82f + 255f * 0.18f;
                }

                bgra[o] = (byte)Math.Clamp((int)MathF.Round(outB), 0, 255);
                bgra[o + 1] = (byte)Math.Clamp((int)MathF.Round(outG), 0, 255);
                bgra[o + 2] = (byte)Math.Clamp((int)MathF.Round(outR), 0, 255);
                bgra[o + 3] = 255;
            }
        }
    }

    private static void ApplySolidBox(
        byte[] bgra, int stride,
        int x1, int y1, int bw, int bh,
        byte rCol, byte gCol, byte bCol,
        float opacity, float cornerR)
    {
        for (int dy = 0; dy < bh; dy++)
        {
            int dstRow = (y1 + dy) * stride;
            for (int dx = 0; dx < bw; dx++)
            {
                float cov = RoundedRectCoverage(dx, dy, bw, bh, cornerR, out bool isBorder);
                if (cov <= 0f) continue;

                float a = opacity * cov;
                float invA = 1f - a;
                int o = dstRow + ((x1 + dx) << 2);

                float outB = bCol * a + bgra[o] * invA;
                float outG = gCol * a + bgra[o + 1] * invA;
                float outR = rCol * a + bgra[o + 2] * invA;

                if (isBorder)
                {
                    outB = outB * 0.86f + 255f * 0.14f;
                    outG = outG * 0.86f + 255f * 0.14f;
                    outR = outR * 0.86f + 255f * 0.14f;
                }

                bgra[o] = (byte)Math.Clamp((int)MathF.Round(outB), 0, 255);
                bgra[o + 1] = (byte)Math.Clamp((int)MathF.Round(outG), 0, 255);
                bgra[o + 2] = (byte)Math.Clamp((int)MathF.Round(outR), 0, 255);
                bgra[o + 3] = 255;
            }
        }
    }

    private static void ApplyDebugBox(
        byte[] bgra, int stride,
        int x1, int y1, int bw, int bh, float cornerR)
    {
        for (int dy = 0; dy < bh; dy++)
        {
            int dstRow = (y1 + dy) * stride;
            bool edgeY = dy < 2 || dy >= bh - 2;
            for (int dx = 0; dx < bw; dx++)
            {
                float cov = RoundedRectCoverage(dx, dy, bw, bh, cornerR, out bool isBorder);
                if (cov <= 0f) continue;

                bool edge = isBorder || edgeY || dx < 2 || dx >= bw - 2;
                int o = dstRow + ((x1 + dx) << 2);
                if (edge)
                {
                    bgra[o] = (byte)(200 * 0.9f + bgra[o] * 0.1f);
                    bgra[o + 1] = (byte)(224 * 0.9f + bgra[o + 1] * 0.1f);
                    bgra[o + 2] = (byte)(58 * 0.9f + bgra[o + 2] * 0.1f);
                }
                else
                {
                    bgra[o] = (byte)(166 * 0.24f + bgra[o] * 0.76f);
                    bgra[o + 1] = (byte)(184 * 0.24f + bgra[o + 1] * 0.76f);
                    bgra[o + 2] = (byte)(45 * 0.24f + bgra[o + 2] * 0.76f);
                }
                bgra[o + 3] = 255;
            }
        }
    }

    private static float RoundedRectCoverage(int dx, int dy, int bw, int bh, float r, out bool isBorder)
    {
        isBorder = false;
        if (r <= 0.5f)
        {
            isBorder = dx == 0 || dy == 0 || dx == bw - 1 || dy == bh - 1;
            return 1f;
        }

        float cx = dx < r ? r : (dx >= bw - r ? bw - 1 - r : dx);
        float cy = dy < r ? r : (dy >= bh - r ? bh - 1 - r : dy);
        if (cx == dx && cy == dy)
        {
            isBorder = dx == 0 || dy == 0 || dx == bw - 1 || dy == bh - 1;
            return 1f;
        }

        float dist = MathF.Sqrt((dx - cx) * (dx - cx) + (dy - cy) * (dy - cy));
        float signed = dist - r;
        if (signed > 0.75f) return 0f;
        if (signed >= -1.1f && signed <= 0.4f) isBorder = true;
        return signed <= -0.75f ? 1f : Math.Clamp(0.5f - signed / 1.5f, 0f, 1f);
    }

    private static (byte R, byte G, byte B) ParseHexColor(string hex)
    {
        try
        {
            string s = hex.Trim().TrimStart('#');
            if (s.Length == 6)
            {
                return (
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16)
                );
            }
        }
        catch { }
        return (20, 22, 29);
    }
}

/// <summary>
/// FFmpeg-backed offline video subtitle masking engine:
///  - Probes source codec, bitrate, FPS, resolution, and audio streams via ffprobe.
///  - Extracts individual BGRA frames on demand for instant live preview scrubbing.
///  - Streams clip tests and full-length videos through SubtitleDetector + StreamTracker + VideoMaskRenderer
///    directly into NVENC (or libx264/libx265) while matching source bitrate & stream-copying audio losslessly.
/// </summary>
public sealed class VideoProcessor
{
    public const string OfficialFfmpegPageUrl = "https://www.gyan.dev/ffmpeg/builds/";
    private static readonly string[] FfmpegDownloadUrls =
    {
        "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
    };

    public string? FfmpegPath { get; private set; }
    public string? FfprobePath { get; private set; }
    public bool IsFfmpegAvailable => !string.IsNullOrEmpty(FfmpegPath) && !string.IsNullOrEmpty(FfprobePath);

    private bool? _h264NvencOk;
    private bool? _hevcNvencOk;

    public VideoProcessor(string? preferredDir = null)
    {
        RefreshFfmpegPaths(preferredDir);
    }

    public void RefreshFfmpegPaths(string? preferredDir = null)
    {
        FfmpegPath = LocateBinary("ffmpeg.exe", preferredDir);
        FfprobePath = LocateBinary("ffprobe.exe", preferredDir);
        _h264NvencOk = null;
        _hevcNvencOk = null;
    }

    private static string? LocateBinary(string exeName, string? preferredDir)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredDir))
        {
            candidates.Add(Path.Combine(preferredDir, exeName));
            candidates.Add(Path.Combine(preferredDir, "bin", exeName));
        }

        // Portable local directories beside SubVeil.exe
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", exeName));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg", exeName));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, exeName));

        // User-local built-in fallback install directory
        string localAppFfmpeg = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SubVeil", "ffmpeg", "bin", exeName);
        candidates.Add(localAppFfmpeg);

        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
        }

        string[] extraDirs =
        {
            @"C:\ffmpeg\bin",
            @"D:\ffmpeg\bin",
            @"E:\ffmpeg\bin",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links"),
        };
        foreach (string dir in extraDirs)
        {
            string candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static string ResolveLocalInstallDir()
    {
        string besideExe = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin");
        try
        {
            Directory.CreateDirectory(besideExe);
            string probe = Path.Combine(besideExe, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return besideExe;
        }
        catch
        {
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SubVeil", "ffmpeg", "bin");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    /// <summary>
    /// Downloads official Windows FFmpeg essentials zip and extracts only ffmpeg.exe + ffprobe.exe
    /// into a local directory beside SubVeil.exe (or %LocalAppData%\SubVeil\ffmpeg\bin if read-only).
    /// </summary>
    public async Task<string> InstallFfmpegLocallyAsync(
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        string targetDir = ResolveLocalInstallDir();
        string tempZip = Path.Combine(Path.GetTempPath(), $"subveil_ffmpeg_{Guid.NewGuid():N}.zip");

        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SubVeil/1.2.0");

        Exception? lastError = null;
        bool downloaded = false;

        try
        {
            for (int i = 0; i < FfmpegDownloadUrls.Length && !downloaded; i++)
            {
                string url = FfmpegDownloadUrls[i];
                try
                {
                    progress?.Report((0.0, i == 0 ? "正在连接官方 FFmpeg 下载源..." : "主源连接失败，正在尝试备用 GitHub 源..."));
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    long totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    var buf = new byte[81920];
                    long readTotal = 0;
                    var sw = Stopwatch.StartNew();
                    long lastRep = 0;

                    while (true)
                    {
                        int n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        readTotal += n;

                        long ms = sw.ElapsedMilliseconds;
                        if (ms - lastRep >= 150)
                        {
                            lastRep = ms;
                            double mbDone = readTotal / (1024.0 * 1024.0);
                            double speed = mbDone / Math.Max(0.1, ms / 1000.0);
                            if (totalBytes > 0)
                            {
                                double pct = Math.Clamp(readTotal * 92.0 / totalBytes, 0.0, 92.0);
                                double mbTotal = totalBytes / (1024.0 * 1024.0);
                                progress?.Report((pct, $"正在下载 FFmpeg：{mbDone:F1} / {mbTotal:F1} MB（{speed:F1} MB/s）"));
                            }
                            else
                            {
                                progress?.Report((45.0, $"正在下载 FFmpeg：已下载 {mbDone:F1} MB（{speed:F1} MB/s）"));
                            }
                        }
                    }

                    downloaded = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (File.Exists(tempZip)) { try { File.Delete(tempZip); } catch { } }
                }
            }

            if (!downloaded)
                throw new InvalidOperationException($"FFmpeg 下载失败：{lastError?.Message ?? "请检查网络连接或手动安装。"}");

            progress?.Report((94.0, "下载完成，正在解压 ffmpeg.exe 与 ffprobe.exe 到本地目录..."));

            bool gotFfmpeg = false;
            bool gotFfprobe = false;
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(tempZip);
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = entry.Name;
                    if (name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.ExtractToFile(Path.Combine(targetDir, "ffmpeg.exe"), overwrite: true);
                        gotFfmpeg = true;
                    }
                    else if (name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.ExtractToFile(Path.Combine(targetDir, "ffprobe.exe"), overwrite: true);
                        gotFfprobe = true;
                    }
                }
            }, ct).ConfigureAwait(false);

            if (!gotFfmpeg || !gotFfprobe)
                throw new InvalidOperationException("下载包中未找到完整的 ffmpeg.exe / ffprobe.exe。");

            RefreshFfmpegPaths(targetDir);
            progress?.Report((100.0, $"FFmpeg 已安装到：{targetDir}"));
            return targetDir;
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }
        }
    }

    public async Task<VideoMetadata> ProbeAsync(string videoPath, CancellationToken ct = default)
    {
        EnsureFfmpeg();
        if (!File.Exists(videoPath))
            throw new FileNotFoundException("找不到所选视频文件。", videoPath);

        var psi = new ProcessStartInfo
        {
            FileName = FfprobePath!,
            Arguments = $"-v quiet -print_format json -show_format -show_streams \"{videoPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffprobe。");
        string json = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("ffprobe 解析视频信息失败，请确认文件未损坏。");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        int width = 0, height = 0;
        double fps = 24.0;
        double duration = 0.0;
        string vCodec = "h264";
        string pixFmt = "yuv420p";
        long videoBitrate = 0;
        long totalBitrate = 0;
        long audioBitrateSum = 0;
        bool hasAudio = false;
        string audioSummary = "无音轨";

        if (root.TryGetProperty("format", out var fmt))
        {
            if (fmt.TryGetProperty("duration", out var dEl) && TryParseDouble(dEl.GetString(), out double fd))
                duration = fd;
            if (fmt.TryGetProperty("bit_rate", out var brEl) && TryParseLong(brEl.GetString(), out long fbr))
                totalBitrate = fbr;
        }

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in streams.EnumerateArray())
            {
                string type = st.TryGetProperty("codec_type", out var ctEl) ? (ctEl.GetString() ?? "") : "";
                if (type == "video" && width == 0)
                {
                    if (st.TryGetProperty("width", out var wEl)) width = wEl.GetInt32();
                    if (st.TryGetProperty("height", out var hEl)) height = hEl.GetInt32();
                    if (st.TryGetProperty("codec_name", out var cEl)) vCodec = cEl.GetString() ?? "h264";
                    if (st.TryGetProperty("pix_fmt", out var pEl)) pixFmt = pEl.GetString() ?? "yuv420p";
                    if (st.TryGetProperty("bit_rate", out var vbrEl) && TryParseLong(vbrEl.GetString(), out long vbr))
                        videoBitrate = vbr;
                    if (duration <= 0 && st.TryGetProperty("duration", out var sdEl) && TryParseDouble(sdEl.GetString(), out double sd))
                        duration = sd;

                    string frStr = st.TryGetProperty("avg_frame_rate", out var afr) ? (afr.GetString() ?? "") : "";
                    double parsedFps = ParseFraction(frStr);
                    if (parsedFps < 5 || parsedFps > 125)
                    {
                        string rfrStr = st.TryGetProperty("r_frame_rate", out var rfr) ? (rfr.GetString() ?? "") : "";
                        parsedFps = ParseFraction(rfrStr);
                    }
                    if (parsedFps >= 5 && parsedFps <= 125)
                        fps = parsedFps;
                }
                else if (type == "audio")
                {
                    hasAudio = true;
                    string aCodec = st.TryGetProperty("codec_name", out var acEl) ? (acEl.GetString() ?? "audio") : "audio";
                    long abr = 0;
                    if (st.TryGetProperty("bit_rate", out var abrEl) && TryParseLong(abrEl.GetString(), out long parsedAbr))
                    {
                        abr = parsedAbr;
                        audioBitrateSum += abr;
                    }
                    if (audioSummary == "无音轨")
                        audioSummary = abr > 0 ? $"{aCodec.ToUpperInvariant()} {abr / 1000} kbps" : aCodec.ToUpperInvariant();
                }
            }
        }

        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("未在文件中找到有效的视频流。");

        long fileSize = new FileInfo(videoPath).Length;
        if (totalBitrate <= 0 && duration > 0.1)
            totalBitrate = (long)(fileSize * 8.0 / duration);

        if (videoBitrate <= 0 && totalBitrate > 0)
        {
            long estAudio = audioBitrateSum > 0 ? audioBitrateSum : (hasAudio ? 192_000L : 0L);
            videoBitrate = Math.Max(300_000L, totalBitrate - estAudio);
        }

        return new VideoMetadata(
            FilePath: videoPath,
            Width: width,
            Height: height,
            Fps: fps,
            DurationSec: Math.Max(0.1, duration),
            VideoCodec: vCodec,
            PixFmt: pixFmt,
            VideoBitrateBps: videoBitrate,
            TotalBitrateBps: totalBitrate,
            FileSizeBytes: fileSize,
            HasAudio: hasAudio,
            AudioSummary: audioSummary
        );
    }

    public async Task<byte[]> ExtractFrameBgraAsync(VideoMetadata meta, double timestampSec, CancellationToken ct = default)
    {
        EnsureFfmpeg();
        double ts = Math.Clamp(timestampSec, 0.0, Math.Max(0.0, meta.DurationSec - 0.05));
        string tsStr = ts.ToString("F3", CultureInfo.InvariantCulture);

        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath!,
            Arguments = $"-hide_banner -loglevel error -ss {tsStr} -i \"{meta.FilePath}\" -frames:v 1 -f rawvideo -pix_fmt bgra pipe:1",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg 抽帧。");
        var errTask = proc.StandardError.ReadToEndAsync(ct);

        int expected = meta.Width * meta.Height * 4;
        var buf = new byte[expected];
        int read = await ReadExactAsync(proc.StandardOutput.BaseStream, buf, expected, ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string err = await errTask.ConfigureAwait(false);

        if (read < expected)
            throw new InvalidOperationException($"抽帧失败（已读取 {read}/{expected} 字节）：{err}");

        return buf;
    }

    public async Task<VideoProcessResult> ProcessVideoAsync(
        VideoMetadata meta,
        string outputPath,
        SubtitleDetector detector,
        AppSettings settings,
        double? clipStartSec = null,
        double? clipDurationSec = null,
        IProgress<VideoProcessProgress>? progress = null,
        CancellationToken ct = default)
    {
        EnsureFfmpeg();

        bool isClip = clipStartSec.HasValue && clipDurationSec.HasValue && clipDurationSec.Value > 0.1;
        double startSec = isClip ? Math.Clamp(clipStartSec!.Value, 0.0, Math.Max(0.0, meta.DurationSec - 0.5)) : 0.0;
        double targetDur = isClip
            ? Math.Min(clipDurationSec!.Value, Math.Max(0.5, meta.DurationSec - startSec))
            : meta.DurationSec;
        long estTotalFrames = Math.Max(1L, (long)Math.Round(targetDur * meta.Fps));

        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        (string encArgs, string encLabel) = BuildEncoderArgs(meta, outputPath, settings.UseGpu);

        string fpsStr = meta.Fps.ToString("F4", CultureInfo.InvariantCulture);
        string seekArgs = isClip
            ? $"-ss {startSec.ToString("F3", CultureInfo.InvariantCulture)} -t {targetDur.ToString("F3", CultureInfo.InvariantCulture)} "
            : "";

        string decArgs = $"-hide_banner -loglevel error {seekArgs}-i \"{meta.FilePath}\" -f rawvideo -pix_fmt bgra pipe:1";
        string audioMap = meta.HasAudio ? "-map 0:v:0 -map 1:a? -c:a copy" : "-map 0:v:0 -an";
        string encCmd = $"-y -hide_banner -loglevel error -f rawvideo -pix_fmt bgra -s {meta.Width}x{meta.Height} -r {fpsStr} -i pipe:0 {seekArgs}-i \"{meta.FilePath}\" {audioMap} {encArgs} -shortest \"{outputPath}\"";

        var decPsi = new ProcessStartInfo
        {
            FileName = FfmpegPath!,
            Arguments = decArgs,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var encPsi = new ProcessStartInfo
        {
            FileName = FfmpegPath!,
            Arguments = encCmd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var sw = Stopwatch.StartNew();
        using var decProc = Process.Start(decPsi) ?? throw new InvalidOperationException("无法启动 ffmpeg 解码进程。");
        using var encProc = Process.Start(encPsi) ?? throw new InvalidOperationException("无法启动 ffmpeg 编码进程。");

        var decErrTask = decProc.StandardError.ReadToEndAsync();
        var encErrTask = encProc.StandardError.ReadToEndAsync();

        try
        {
            int frameW = meta.Width;
            int frameH = meta.Height;
            int stride = frameW * 4;
            int frameBytes = stride * frameH;

            double bottomRatio = Math.Clamp(settings.RoiBottomPercent / 100.0, 0.20, 0.45);
            int roiH = Math.Max(64, (int)Math.Round(frameH * bottomRatio));
            int roiY = frameH - roiH;
            int roiBytes = stride * roiH;
            int roiOffset = roiY * stride;

            var frameBuf = new byte[frameBytes];
            var roiBuf = new byte[roiBytes];

            var tracker = new StreamTracker();
            tracker.Options.ConfMin = (float)settings.ConfidenceThreshold;
            tracker.Options.ProtectForeignSubtitles = settings.ProtectForeignSubtitles;
            tracker.Options.ProgressiveLookahead = settings.ProgressiveLookahead;
            tracker.Reset(frameW, roiH);

            int targetDetectFps = Math.Clamp(settings.DetectFps, 1, 60);
            int detectStride = Math.Max(1, (int)Math.Round(meta.Fps / targetDetectFps));

            var decStream = decProc.StandardOutput.BaseStream;
            var encStream = encProc.StandardInput.BaseStream;

            long frameIdx = 0;
            long lastReportMs = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int got = await ReadExactAsync(decStream, frameBuf, frameBytes, ct).ConfigureAwait(false);
                if (got < frameBytes)
                    break;

                double tsSec = frameIdx / meta.Fps;
                List<TrackedMaskBox> boxes;

                if (frameIdx % detectStride == 0)
                {
                    Buffer.BlockCopy(frameBuf, roiOffset, roiBuf, 0, roiBytes);
                    var dets = detector.DetectBgra(roiBuf, frameW, roiH, stride, confThresh: 0.25f, iouThresh: 0.45f);
                    boxes = tracker.Update(dets, roiBuf, frameW, roiH, stride, tsSec);
                }
                else
                {
                    boxes = tracker.GetBoxes(tsSec);
                }

                if (boxes.Count > 0)
                {
                    VideoMaskRenderer.ApplyMasksInPlace(frameBuf, frameW, frameH, stride, roiY, boxes, settings);
                }

                await encStream.WriteAsync(frameBuf, 0, frameBytes, ct).ConfigureAwait(false);
                frameIdx++;

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 160 || frameIdx == estTotalFrames)
                {
                    lastReportMs = nowMs;
                    double elapsedSec = Math.Max(0.05, nowMs / 1000.0);
                    double videoSecDone = frameIdx / meta.Fps;
                    double speedX = videoSecDone / elapsedSec;
                    double remainFrames = Math.Max(0, estTotalFrames - frameIdx);
                    double eta = frameIdx > 0 ? (remainFrames / (frameIdx / elapsedSec)) : 0;

                    progress?.Report(new VideoProcessProgress(
                        ProcessedFrames: frameIdx,
                        TotalFrames: estTotalFrames,
                        SpeedX: speedX,
                        EtaSeconds: eta,
                        ActiveMasks: boxes.Count,
                        EncoderLabel: encLabel
                    ));
                }
            }

            await encStream.FlushAsync(ct).ConfigureAwait(false);
            encStream.Close();

            await decProc.WaitForExitAsync(ct).ConfigureAwait(false);
            await encProc.WaitForExitAsync(ct).ConfigureAwait(false);
            sw.Stop();

            string encErr = await encErrTask.ConfigureAwait(false);
            string decErr = await decErrTask.ConfigureAwait(false);
            if (encProc.ExitCode != 0)
                throw new InvalidOperationException($"视频编码失败（exit={encProc.ExitCode}）：{encErr}\n{decErr}");

            long outBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0;
            return new VideoProcessResult(
                OutputPath: outputPath,
                OutputSizeBytes: outBytes,
                ElapsedSeconds: sw.Elapsed.TotalSeconds,
                TotalFrames: frameIdx,
                EncoderLabel: encLabel
            );
        }
        catch
        {
            TryKill(decProc);
            TryKill(encProc);
            if (File.Exists(outputPath))
            {
                try { File.Delete(outputPath); } catch { }
            }
            throw;
        }
    }

    private (string Args, string Label) BuildEncoderArgs(VideoMetadata meta, string outputPath, bool preferGpu)
    {
        bool sourceIsHevc = meta.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase)
            || meta.VideoCodec.Equals("h265", StringComparison.OrdinalIgnoreCase);
        bool isMp4 = Path.GetExtension(outputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

        long targetBps = meta.VideoBitrateBps > 150_000 ? meta.VideoBitrateBps : 3_500_000L;
        long maxBps = (long)(targetBps * 1.35);
        long bufBps = targetBps * 2;
        string bitrateArgs = $"-b:v {targetBps} -maxrate {maxBps} -bufsize {bufBps}";
        string fastStart = isMp4 ? " -movflags +faststart" : "";

        if (preferGpu)
        {
            if (sourceIsHevc && CheckNvencAvailable("hevc_nvenc", ref _hevcNvencOk))
            {
                string tag = isMp4 ? " -tag:v hvc1" : "";
                return ($"-c:v hevc_nvenc -preset p5 -rc vbr {bitrateArgs} -spatial-aq 1 -temporal-aq 1 -pix_fmt yuv420p{tag}{fastStart}", "HEVC NVENC");
            }
            if (CheckNvencAvailable("h264_nvenc", ref _h264NvencOk))
            {
                return ($"-c:v h264_nvenc -preset p5 -rc vbr {bitrateArgs} -spatial-aq 1 -temporal-aq 1 -pix_fmt yuv420p{fastStart}", "H.264 NVENC");
            }
        }

        if (sourceIsHevc)
        {
            string tag = isMp4 ? " -tag:v hvc1" : "";
            return ($"-c:v libx265 -preset medium {bitrateArgs} -pix_fmt yuv420p{tag}{fastStart}", "HEVC x265");
        }
        return ($"-c:v libx264 -preset medium {bitrateArgs} -pix_fmt yuv420p{fastStart}", "H.264 x264");
    }

    private bool CheckNvencAvailable(string encoderName, ref bool? cache)
    {
        if (cache.HasValue) return cache.Value;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath!,
                Arguments = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:d=0.05 -frames:v 1 -c:v {encoderName} -f null -",
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) { cache = false; return false; }
            p.WaitForExit(5000);
            cache = p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            cache = false;
        }
        return cache.Value;
    }

    private void EnsureFfmpeg()
    {
        if (!IsFfmpegAvailable)
            throw new InvalidOperationException("未检测到 ffmpeg / ffprobe。请安装 FFmpeg 并添加到系统 PATH，或将 ffmpeg.exe 与 ffprobe.exe 放到 SubVeil.exe 同目录。");
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await stream.ReadAsync(buffer, total, count - total, ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    private static double ParseFraction(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        string[] parts = s.Split('/');
        if (parts.Length == 2
            && TryParseDouble(parts[0], out double num)
            && TryParseDouble(parts[1], out double den)
            && den > 0)
            return num / den;
        return TryParseDouble(s, out double val) ? val : 0;
    }

    private static bool TryParseDouble(string? s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    private static bool TryParseLong(string? s, out long val) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
}
