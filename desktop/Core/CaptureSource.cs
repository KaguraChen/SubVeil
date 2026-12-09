using System.Text;
using System.Windows.Forms;

namespace SubVeil.Core;

public sealed record CaptureTarget(
    string DisplayName,
    bool IsMonitor,
    int MonitorIndex,
    IntPtr WindowHandle
)
{
    public override string ToString() => DisplayName;
}

public sealed record CaptureRect(int X, int Y, int Width, int Height);

/// <summary>
/// Fast physical-pixel bottom-ROI screen/window capturer via GDI BitBlt.
/// Works reliably across multi-monitor setups and Optimus hybrid laptops,
/// and respects WDA_EXCLUDEFROMCAPTURE so the SubVeil overlay is invisible to capture.
/// </summary>
public sealed class ScreenCapturer : IDisposable
{
    private IntPtr _memDc = IntPtr.Zero;
    private IntPtr _hBitmap = IntPtr.Zero;
    private IntPtr _oldObj = IntPtr.Zero;
    private int _allocW;
    private int _allocH;

    public static List<CaptureTarget> EnumerateMonitors()
    {
        var list = new List<CaptureTarget>();
        var screens = Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            string primary = s.Primary ? " [主屏]" : "";
            list.Add(new CaptureTarget(
                $"显示器 {i + 1}{primary} ({s.Bounds.Width}×{s.Bounds.Height})",
                IsMonitor: true,
                MonitorIndex: i,
                WindowHandle: IntPtr.Zero
            ));
        }
        return list;
    }

    public static List<CaptureTarget> EnumerateWindows(IntPtr excludeSelfHwnd, IntPtr excludeOverlayHwnd)
    {
        var list = new List<CaptureTarget>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeSelfHwnd || hwnd == excludeOverlayHwnd)
                return true;
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
                return true;
            int len = NativeMethods.GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title) || title == "Program Manager")
                return true;

            if (!NativeMethods.TryGetWindowBounds(hwnd, out var rect))
                return true;
            if (rect.Width < 260 || rect.Height < 180)
                return true;

            string shortTitle = title.Length > 42 ? title[..42] + "..." : title;
            list.Add(new CaptureTarget(
                $"窗口: {shortTitle} ({rect.Width}×{rect.Height})",
                IsMonitor: false,
                MonitorIndex: -1,
                WindowHandle: hwnd
            ));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static bool TryResolveTargetBounds(CaptureTarget target, out CaptureRect bounds)
    {
        if (target.IsMonitor)
        {
            var screens = Screen.AllScreens;
            int idx = Math.Clamp(target.MonitorIndex, 0, Math.Max(0, screens.Length - 1));
            var b = screens[idx].Bounds;
            bounds = new CaptureRect(b.X, b.Y, b.Width, b.Height);
            return b.Width > 0 && b.Height > 0;
        }

        if (target.WindowHandle == IntPtr.Zero ||
            !NativeMethods.IsWindow(target.WindowHandle) ||
            !NativeMethods.IsWindowVisible(target.WindowHandle) ||
            NativeMethods.IsIconic(target.WindowHandle))
        {
            bounds = new CaptureRect(0, 0, 0, 0);
            return false;
        }

        if (!NativeMethods.TryGetWindowBounds(target.WindowHandle, out var rect) ||
            rect.Width < 120 || rect.Height < 100)
        {
            bounds = new CaptureRect(0, 0, 0, 0);
            return false;
        }

        bounds = new CaptureRect(rect.Left, rect.Top, rect.Width, rect.Height);
        return true;
    }

    /// <summary>
    /// Capture the specified physical screen rectangle into a 32bpp BGRA byte buffer.
    /// </summary>
    public bool CaptureRegionBgra(CaptureRect roi, ref byte[] buffer, out int stride)
    {
        int w = roi.Width;
        int h = roi.Height;
        stride = w * 4;
        if (w <= 0 || h <= 0) return false;

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        try
        {
            EnsureSurface(screenDc, w, h);
            bool ok = NativeMethods.BitBlt(
                _memDc, 0, 0, w, h,
                screenDc, roi.X, roi.Y,
                NativeMethods.SRCCOPY
            );
            if (!ok) return false;

            int needed = stride * h;
            if (buffer.Length < needed)
                buffer = new byte[needed];

            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h; // Negative height = top-down BGRA (matches screen order directly)
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB

            unsafe
            {
                fixed (byte* dstPtr = buffer)
                {
                    int rows = NativeMethods.GetDIBits(_memDc, _hBitmap, 0, (uint)h, (IntPtr)dstPtr, ref bmi, 0);
                    return rows > 0;
                }
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void EnsureSurface(IntPtr screenDc, int w, int h)
    {
        if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero && _allocW == w && _allocH == h)
            return;

        ReleaseSurface();
        _memDc = NativeMethods.CreateCompatibleDC(screenDc);
        _hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, w, h);
        _oldObj = NativeMethods.SelectObject(_memDc, _hBitmap);
        _allocW = w;
        _allocH = h;
    }

    private void ReleaseSurface()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero)
                NativeMethods.SelectObject(_memDc, _oldObj);
            if (_hBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(_hBitmap);
            NativeMethods.DeleteDC(_memDc);
        }
        _memDc = IntPtr.Zero;
        _hBitmap = IntPtr.Zero;
        _oldObj = IntPtr.Zero;
        _allocW = 0;
        _allocH = 0;
    }

    public void Dispose() => ReleaseSurface();
}
