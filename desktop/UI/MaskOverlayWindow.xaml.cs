using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SubVeil.Core;

namespace SubVeil.UI;

/// <summary>
/// Pure native Win32/GDI overlay tile (no WPF DirectX/MilCore MPO clash, no SetWindowRgn flash,
/// no SW_HIDE/Show DWM teardown). Uses:
///   - Win11 DWMWA_WINDOW_CORNER_PREFERENCE for hardware rounded corners
///   - WDA_EXCLUDEFROMCAPTURE set once at HWND creation and never dropped
///   - Atomic LWA_ALPHA = 0 hiding instead of SW_HIDE
///   - WM_ERASEBKGND suppression + direct SetDIBitsToDevice painting for LiveBlur
/// </summary>
internal sealed class NativeMaskTile : Form
{
    private const uint DebugColorKeyBgr = 0x00FF00FF; // Pure magenta transparent interior for DebugBox

    private bool _visibleState;
    private int _lastX = -32000, _lastY = -32000, _lastW = 10, _lastH = 10;
    private int _lastCornerPref = -1;
    private byte _lastAlpha = 255;
    private bool _lastColorKeyMode;
    private long _lastTopmostTick;

    private MaskStyle _curStyle = MaskStyle.SolidDark;
    private Color _curSolidColor = Color.FromArgb(20, 22, 29);
    private bool _curCoasted;

    private byte[] _blurDst = Array.Empty<byte>();
    private byte[] _blurTmp = Array.Empty<byte>();
    private int _blurW;
    private int _blurH;
    private int _lastBlurRadius = -1;
    private bool _hasBlurPixels;

    public bool ExcludeFromCaptureActive { get; private set; }
    public int BoundTrackId { get; set; } = -1;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_LAYERED
                        | NativeMethods.WS_EX_TRANSPARENT
                        | NativeMethods.WS_EX_TOOLWINDOW
                        | NativeMethods.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public NativeMaskTile()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = _curSolidColor;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        DoubleBuffered = false; // We paint full rect directly in OnPaint with WM_ERASEBKGND suppressed
        Bounds = new Rectangle(-32000, -32000, 10, 10);
    }

    public void EnsureCreated()
    {
        if (IsHandleCreated) return;
        CreateHandle();
        IntPtr hwnd = Handle;
        // Start completely invisible via alpha=0 (stays live in DWM forever; zero SW_HIDE teardown!)
        NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 0, NativeMethods.LWA_ALPHA);
        _lastAlpha = 0;
        _lastColorKeyMode = false;
        ExcludeFromCaptureActive = NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        _visibleState = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_ERASEBKGND)
        {
            m.Result = (IntPtr)1; // Suppress GDI erase flash completely
            return;
        }
        if (m.Msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)NativeMethods.MA_NOACTIVATE;
            return;
        }
        if (m.Msg == NativeMethods.WM_NCHITTEST)
        {
            m.Result = (IntPtr)NativeMethods.HTTRANSPARENT;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Suppressed intentionally to avoid flicker
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;

        if (_curStyle == MaskStyle.DebugBox)
        {
            using var keyBrush = new SolidBrush(Color.FromArgb(255, 0, 255));
            e.Graphics.FillRectangle(keyBrush, 0, 0, w, h);
            using var pen = new Pen(_curCoasted ? Color.FromArgb(56, 196, 184) : Color.FromArgb(58, 214, 110), 3f);
            e.Graphics.DrawRectangle(pen, 1, 1, Math.Max(1, w - 3), Math.Max(1, h - 3));
            return;
        }

        if (_curStyle == MaskStyle.LiveBlur && _hasBlurPixels && _blurW == w && _blurH == h)
        {
            IntPtr hdc = e.Graphics.GetHdc();
            try
            {
                var bmi = new NativeMethods.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
                bmi.bmiHeader.biWidth = w;
                bmi.bmiHeader.biHeight = -h; // Top-down BGRA
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                unsafe
                {
                    fixed (byte* pBits = _blurDst)
                    {
                        NativeMethods.SetDIBitsToDevice(
                            hdc, 0, 0, (uint)w, (uint)h,
                            0, 0, 0, (uint)h,
                            (IntPtr)pBits, ref bmi, 0
                        );
                    }
                }
            }
            finally
            {
                e.Graphics.ReleaseHdc(hdc);
            }
            return;
        }

        using var solidBrush = new SolidBrush(_curSolidColor);
        e.Graphics.FillRectangle(solidBrush, 0, 0, w, h);
    }

    public void HideTile()
    {
        BoundTrackId = -1;
        if (!_visibleState || !IsHandleCreated) return;
        // Hide atomically by setting alpha=0 (keeps DWM surface & WDA_EXCLUDEFROMCAPTURE permanently intact!)
        NativeMethods.SetLayeredWindowAttributes(Handle, 0, 0, NativeMethods.LWA_ALPHA);
        _lastAlpha = 0;
        _lastColorKeyMode = false;
        _visibleState = false;
    }

    public void ShowBox(
        int absX, int absY, int w, int h,
        int relX1, int relY1,
        byte[]? capturedBgra, int roiW, int roiH, int srcStride,
        AppSettings settings,
        bool coasted,
        bool hasNewFrame)
    {
        EnsureCreated();
        if (w < 8 || h < 8) return;

        IntPtr hwnd = Handle;
        MaskStyle targetStyle = settings.MaskStyle;
        if (targetStyle == MaskStyle.LiveBlur && (capturedBgra == null || capturedBgra.Length < srcStride * roiH))
            targetStyle = MaskStyle.SolidDark;

        bool isDebug = targetStyle == MaskStyle.DebugBox;
        byte targetAlpha = isDebug
            ? (byte)245
            : (byte)Math.Clamp((int)Math.Round(settings.MaskOpacity * 255.0), 40, 255);

        // 1. Hardware DWM rounded corners on Windows 11 (zero SetWindowRgn GDI flicker!)
        int cornerPref = isDebug || settings.CornerRadius < 2
            ? NativeMethods.DWMWCP_DONOTROUND
            : (settings.CornerRadius <= 6 ? NativeMethods.DWMWCP_ROUNDSMALL : NativeMethods.DWMWCP_ROUND);
        if (cornerPref != _lastCornerPref)
        {
            _lastCornerPref = cornerPref;
            int pref = cornerPref;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }

        // 2. Prepare visual content BEFORE moving/revealing so first painted frame is never stale
        bool needRepaint = false;
        if (_curStyle != targetStyle)
        {
            _curStyle = targetStyle;
            needRepaint = true;
        }

        if (targetStyle == MaskStyle.DebugBox)
        {
            if (_curCoasted != coasted)
            {
                _curCoasted = coasted;
                needRepaint = true;
            }
        }
        else if (targetStyle == MaskStyle.LiveBlur)
        {
            if (hasNewFrame || !_visibleState || _blurW != w || _blurH != h || _lastBlurRadius != settings.BlurRadius || !_hasBlurPixels)
            {
                ComputeBlurredPatch(capturedBgra!, roiW, roiH, srcStride, relX1, relY1, w, h, settings.BlurRadius);
                _lastBlurRadius = settings.BlurRadius;
                needRepaint = true;
            }
        }
        else
        {
            var col = ParseHexColor(settings.MaskColorHex);
            if (_curSolidColor != col)
            {
                _curSolidColor = col;
                needRepaint = true;
            }
        }

        // 3. Move/resize ONLY when coordinates actually change (ignore sub-pixel noise)
        long nowTick = Environment.TickCount64;
        bool geomChanged = !_visibleState || absX != _lastX || absY != _lastY || w != _lastW || h != _lastH;
        if (geomChanged)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                absX, absY, w, h,
                NativeMethods.SWP_NOACTIVATE
            );
            _lastX = absX;
            _lastY = absY;
            _lastW = w;
            _lastH = h;
            _lastTopmostTick = nowTick;
            needRepaint = true;
        }
        else if (nowTick - _lastTopmostTick > 1500)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
            );
            _lastTopmostTick = nowTick;
        }

        if (needRepaint)
        {
            Invalidate();
            Update(); // Synchronous direct GDI paint before alpha reveal -> zero stale-frame flash
        }

        // 4. Reveal or update opacity atomically via SetLayeredWindowAttributes
        if (!_visibleState || targetAlpha != _lastAlpha || isDebug != _lastColorKeyMode)
        {
            if (isDebug)
                NativeMethods.SetLayeredWindowAttributes(hwnd, DebugColorKeyBgr, targetAlpha, NativeMethods.LWA_COLORKEY | NativeMethods.LWA_ALPHA);
            else
                NativeMethods.SetLayeredWindowAttributes(hwnd, 0, targetAlpha, NativeMethods.LWA_ALPHA);

            _lastAlpha = targetAlpha;
            _lastColorKeyMode = isDebug;
            _visibleState = true;
        }
    }

    private unsafe void ComputeBlurredPatch(
        byte[] src, int roiW, int roiH, int srcStride,
        int x1, int y1, int bw, int bh, int blurRadius)
    {
        int dstStride = bw * 4;
        if (_blurDst.Length < dstStride * bh)
            _blurDst = new byte[dstStride * bh];

        // Multi-scale 1/4-res 3-pass separable box blur ≈ heavy creamy Gaussian blur (σ ≈ 20..65px)
        // Completely obliterates CJK character strokes even on 2K/4K high-DPI screens in < 0.2ms.
        const int ds = 4;
        int br = Math.Clamp(blurRadius, 8, 36);
        int rSmall = Math.Clamp(br / 3, 3, 14);
        int padFull = Math.Min(96, br * 2);

        int x2 = Math.Min(roiW, x1 + bw);
        int y2 = Math.Min(roiH, y1 + bh);
        int sx1 = Math.Max(0, x1 - padFull);
        int sy1 = Math.Max(0, y1 - padFull);
        int sx2 = Math.Min(roiW, x2 + padFull);
        int sy2 = Math.Min(roiH, y2 + padFull);
        int sw = Math.Max(1, sx2 - sx1);
        int sh = Math.Max(1, sy2 - sy1);

        int dw = Math.Max(2, (sw + ds - 1) / ds);
        int dh = Math.Max(2, (sh + ds - 1) / ds);
        int smallRowStride = dw * 4;
        int smallBytes = smallRowStride * dh;

        if (_blurTmp.Length < smallBytes * 2)
            _blurTmp = new byte[smallBytes * 2];

        fixed (byte* pSrc = src)
        fixed (byte* pTmp = _blurTmp)
        fixed (byte* pDst = _blurDst)
        {
            byte* bufA = pTmp;
            byte* bufB = pTmp + smallBytes;

            // 1. Area-averaged 4x downsample from source ROI into bufA
            for (int y = 0; y < dh; y++)
            {
                int fy0 = sy1 + y * ds;
                int fy1 = Math.Min(sy2, fy0 + ds);
                byte* dRow = bufA + y * smallRowStride;
                for (int x = 0; x < dw; x++)
                {
                    int fx0 = sx1 + x * ds;
                    int fx1 = Math.Min(sx2, fx0 + ds);
                    int sb = 0, sg = 0, sr = 0, cnt = 0;
                    for (int fy = fy0; fy < fy1; fy++)
                    {
                        byte* sRow = pSrc + fy * srcStride;
                        for (int fx = fx0; fx < fx1; fx++)
                        {
                            int off = fx << 2;
                            sb += sRow[off + 0];
                            sg += sRow[off + 1];
                            sr += sRow[off + 2];
                            cnt++;
                        }
                    }
                    int d = x << 2;
                    if (cnt > 0)
                    {
                        dRow[d + 0] = (byte)(sb / cnt);
                        dRow[d + 1] = (byte)(sg / cnt);
                        dRow[d + 2] = (byte)(sr / cnt);
                    }
                }
            }

            // 2. Three passes of separable box blur on 1/4-res grid (converges cleanly to true Gaussian)
            int win = rSmall * 2 + 1;
            for (int pass = 0; pass < 3; pass++)
            {
                for (int y = 0; y < dh; y++)
                {
                    byte* sRow = bufA + y * smallRowStride;
                    byte* dRow = bufB + y * smallRowStride;
                    int sumB = 0, sumG = 0, sumR = 0;
                    for (int k = -rSmall; k <= rSmall; k++)
                    {
                        int cx = Math.Clamp(k, 0, dw - 1) << 2;
                        sumB += sRow[cx + 0];
                        sumG += sRow[cx + 1];
                        sumR += sRow[cx + 2];
                    }
                    for (int x = 0; x < dw; x++)
                    {
                        int d = x << 2;
                        dRow[d + 0] = (byte)(sumB / win);
                        dRow[d + 1] = (byte)(sumG / win);
                        dRow[d + 2] = (byte)(sumR / win);
                        int oldX = Math.Clamp(x - rSmall, 0, dw - 1) << 2;
                        int newX = Math.Clamp(x + rSmall + 1, 0, dw - 1) << 2;
                        sumB += sRow[newX + 0] - sRow[oldX + 0];
                        sumG += sRow[newX + 1] - sRow[oldX + 1];
                        sumR += sRow[newX + 2] - sRow[oldX + 2];
                    }
                }

                for (int x = 0; x < dw; x++)
                {
                    int xOff = x << 2;
                    int sumB = 0, sumG = 0, sumR = 0;
                    for (int k = -rSmall; k <= rSmall; k++)
                    {
                        int cy = Math.Clamp(k, 0, dh - 1) * smallRowStride + xOff;
                        sumB += bufB[cy + 0];
                        sumG += bufB[cy + 1];
                        sumR += bufB[cy + 2];
                    }
                    for (int y = 0; y < dh; y++)
                    {
                        int d = y * smallRowStride + xOff;
                        bufA[d + 0] = (byte)(sumB / win);
                        bufA[d + 1] = (byte)(sumG / win);
                        bufA[d + 2] = (byte)(sumR / win);
                        int oldY = Math.Clamp(y - rSmall, 0, dh - 1) * smallRowStride + xOff;
                        int newY = Math.Clamp(y + rSmall + 1, 0, dh - 1) * smallRowStride + xOff;
                        sumB += bufB[newY + 0] - bufB[oldY + 0];
                        sumG += bufB[newY + 1] - bufB[oldY + 1];
                        sumR += bufB[newY + 2] - bufB[oldY + 2];
                    }
                }
            }

            // 3. Smooth bilinear upsample back to full box resolution + subtle frosted glass veil
            float ox = x1 - sx1;
            float oy = y1 - sy1;
            float invDs = 1.0f / ds;

            for (int y = 0; y < bh; y++)
            {
                float sy = (oy + y + 0.5f) * invDs - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(sy), 0, dh - 1);
                int y1i = Math.Min(y0 + 1, dh - 1);
                float wy = Math.Clamp(sy - y0, 0f, 1f);
                float wy0 = 1f - wy;

                byte* row0 = bufA + y0 * smallRowStride;
                byte* row1 = bufA + y1i * smallRowStride;
                byte* dRow = pDst + y * dstStride;

                for (int x = 0; x < bw; x++)
                {
                    float sx = (ox + x + 0.5f) * invDs - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(sx), 0, dw - 1);
                    int x1i = Math.Min(x0 + 1, dw - 1);
                    float wx = Math.Clamp(sx - x0, 0f, 1f);
                    float wx0 = 1f - wx;

                    float w00 = wx0 * wy0;
                    float w10 = wx * wy0;
                    float w01 = wx0 * wy;
                    float w11 = wx * wy;

                    byte* p00 = row0 + (x0 << 2);
                    byte* p10 = row0 + (x1i << 2);
                    byte* p01 = row1 + (x0 << 2);
                    byte* p11 = row1 + (x1i << 2);

                    int fb = (int)(p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11);
                    int fg = (int)(p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11);
                    int fr = (int)(p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11);

                    // Blend 20% soft dark-frosted tint to completely suppress remaining bright-text contrast
                    int off = x << 2;
                    dRow[off + 0] = (byte)((fb * 204 + 28 * 52) >> 8);
                    dRow[off + 1] = (byte)((fg * 204 + 26 * 52) >> 8);
                    dRow[off + 2] = (byte)((fr * 204 + 24 * 52) >> 8);
                    dRow[off + 3] = 255;
                }
            }
        }

        _blurW = bw;
        _blurH = bh;
        _hasBlurPixels = true;
    }

    private static Color ParseHexColor(string hex)
    {
        try
        {
            string s = hex.Trim().TrimStart('#');
            if (s.Length == 6)
                return Color.FromArgb(Convert.ToByte(s[0..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16));
        }
        catch { }
        return Color.FromArgb(20, 22, 29);
    }
}

/// <summary>
/// Manages a pool of NativeMaskTile windows with sticky TrackId-to-Tile assignment so boxes
/// never teleport or swap windows when multiple lines appear/disappear.
/// </summary>
public sealed class MaskOverlayManager
{
    private const int MaxTiles = 6;
    private readonly List<NativeMaskTile> _tiles = new(MaxTiles);
    private bool _initialized;

    public bool ExcludeFromCaptureActive =>
        _tiles.Count > 0 && _tiles.All(t => t.ExcludeFromCaptureActive);

    public void EnsureInitialized()
    {
        if (_initialized) return;
        for (int i = 0; i < MaxTiles; i++)
        {
            var tile = new NativeMaskTile();
            tile.EnsureCreated();
            _tiles.Add(tile);
        }
        _initialized = true;
    }

    public void RenderMasks(
        CaptureRect roi,
        List<TrackedMaskBox> boxes,
        byte[]? capturedBgra,
        int roiW,
        int roiH,
        int srcStride,
        AppSettings settings,
        bool isPeeking,
        bool hasNewFrame)
    {
        EnsureInitialized();

        if (isPeeking || boxes.Count == 0 || roiW <= 0 || roiH <= 0)
        {
            HideAll();
            return;
        }

        // Sticky assignment: keep each TrackId on its existing tile to avoid window swapping
        var activeTrackIds = new HashSet<int>();
        foreach (var b in boxes) activeTrackIds.Add(b.TrackId);

        // Release tiles whose track ended
        foreach (var t in _tiles)
        {
            if (t.BoundTrackId >= 0 && !activeTrackIds.Contains(t.BoundTrackId))
                t.HideTile();
        }

        foreach (var b in boxes)
        {
            NativeMaskTile? tile = _tiles.Find(t => t.BoundTrackId == b.TrackId)
                                ?? _tiles.Find(t => t.BoundTrackId < 0);
            if (tile == null) break;

            tile.BoundTrackId = b.TrackId;
            int x1 = Math.Clamp((int)MathF.Floor(b.X1), 0, roiW - 1);
            int y1 = Math.Clamp((int)MathF.Floor(b.Y1), 0, roiH - 1);
            int x2 = Math.Clamp((int)MathF.Ceiling(b.X2), x1 + 1, roiW);
            int y2 = Math.Clamp((int)MathF.Ceiling(b.Y2), y1 + 1, roiH);

            tile.ShowBox(
                roi.X + x1, roi.Y + y1, x2 - x1, y2 - y1,
                x1, y1,
                capturedBgra, roiW, roiH, srcStride,
                settings,
                b.Coasted,
                hasNewFrame
            );
        }
    }

    public void HideAll()
    {
        foreach (var t in _tiles)
            t.HideTile();
    }

    public void CloseAll()
    {
        foreach (var t in _tiles)
        {
            try { t.Close(); t.Dispose(); } catch { }
        }
        _tiles.Clear();
        _initialized = false;
    }
}
