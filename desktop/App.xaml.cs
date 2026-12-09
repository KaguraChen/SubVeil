using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using SubVeil.Core;
using SubVeil.UI;

namespace SubVeil;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 1 && e.Args[0] == "--selftest-wda")
        {
            var mgr = new MaskOverlayManager();
            mgr.EnsureInitialized();
            bool wdaOk = mgr.ExcludeFromCaptureActive;
            using var wgc = new WgcCapturer();
            var mons = ScreenCapturer.EnumerateMonitors();
            ScreenCapturer.TryResolveTargetBounds(mons[0], out var bounds);
            bool started = wgc.EnsureTarget(mons[0], bounds);
            byte[] buf = Array.Empty<byte>();
            int rw = 0, rh = 0, st = 0, fw = 0, fh = 0;
            bool got = false;
            for (int i = 0; i < 30 && started && !got; i++)
            {
                got = wgc.TryGrabBottomRoi(0.35, ref buf, out rw, out rh, out st, out fw, out fh);
                if (!got) Thread.Sleep(50);
            }
            mgr.CloseAll();
            File.WriteAllText(
                Path.Combine(AppContext.BaseDirectory, "selftest_wda.txt"),
                $"WDA={wdaOk} WGC={started && got} roi={rw}x{rh} full={fw}x{fh} err='{wgc.LastError}'\n"
            );
            Shutdown(wdaOk && started && got ? 0 : 2);
            return;
        }

        // Optional CLI self-test mode: SubVeil.exe --selftest <image_path> [model_path]
        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            RunSelfTest(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null);
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    private static void RunSelfTest(string imagePath, string? modelOverride)
    {
        var settings = AppSettings.Load();
        string modelPath = modelOverride ?? settings.ModelPath;
        using var det = new SubtitleDetector(modelPath, useGpu: true);
        using var bmp = new Bitmap(imagePath);
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] buf = new byte[data.Stride * h];
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        // Warmup (DirectML compiles shaders on first 2-3 runs) + 20-run avg benchmark
        for (int i = 0; i < 5; i++) _ = det.DetectBgra(buf, w, h, data.Stride);
        var sw = Stopwatch.StartNew();
        List<Detection> boxes = new();
        for (int i = 0; i < 20; i++) boxes = det.DetectBgra(buf, w, h, data.Stride);
        sw.Stop();

        string log = $"SELFTEST provider=[{det.ProviderLabel}] gpu={det.IsUsingGpu} gpu_err=[{det.LastGpuError}] image={Path.GetFileName(imagePath)} ({w}x{h}) avg_latency={sw.Elapsed.TotalMilliseconds / 20.0:F2}ms dets={boxes.Count}\n";
        foreach (var b in boxes)
            log += $"  cls={b.ClassId} conf={b.Conf:F3} box=[{b.X1:F1}, {b.Y1:F1}, {b.X2:F1}, {b.Y2:F1}]\n";
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest_out.txt"), log);
    }
}
