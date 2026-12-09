using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace SubVeil.Core;

/// <summary>
/// Hardware-accelerated Windows Graphics Capture (WGC) capturer using minimal D3D11 COM interop.
/// Unlike legacy GDI BitBlt (which renders WDA_EXCLUDEFROMCAPTURE windows as black holes on Windows 11),
/// WGC genuinely omits WDA_EXCLUDEFROMCAPTURE overlays so underlying subtitles remain 100% visible,
/// completely eliminating self-capture flickering.
/// </summary>
public sealed class WgcCapturer : IDisposable
{
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_GraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForWindowDelegate(IntPtr interop, IntPtr window, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForMonitorDelegate(IntPtr interop, IntPtr monitor, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiAccessGetInterfaceDelegate(IntPtr access, ref Guid iid, out IntPtr result);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", PreserveSig = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint left, top, front, right, bottom, back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    // D3D11 COM vtable delegates
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(
        IntPtr device, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopySubresourceRegionDelegate(
        IntPtr ctx, IntPtr dstRes, uint dstSub, uint dstX, uint dstY, uint dstZ,
        IntPtr srcRes, uint srcSub, ref D3D11_BOX srcBox);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(
        IntPtr ctx, IntPtr res, uint sub, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(IntPtr ctx, IntPtr res, uint sub);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetDescDelegate(IntPtr tex, out D3D11_TEXTURE2D_DESC desc);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private IntPtr _d3dDevice = IntPtr.Zero;
    private IntPtr _d3dContext = IntPtr.Zero;
    private IDirect3DDevice? _winrtDevice;

    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;

    private IntPtr _stagingTex = IntPtr.Zero;
    private int _stagingW;
    private int _stagingH;

    private CaptureTarget? _activeTarget;
    private bool _isMonitorTarget;

    public bool IsActive => _session != null && _framePool != null;
    public string LastError { get; private set; } = string.Empty;

    public WgcCapturer()
    {
        InitD3D();
    }

    private void InitD3D()
    {
        int hr = D3D11CreateDevice(
            IntPtr.Zero,
            D3D_DRIVER_TYPE_HARDWARE,
            IntPtr.Zero,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            IntPtr.Zero,
            0,
            D3D11_SDK_VERSION,
            out _d3dDevice,
            out _,
            out _d3dContext
        );
        if (hr < 0 || _d3dDevice == IntPtr.Zero)
            throw new COMException("D3D11CreateDevice failed", hr);

        Guid dxgiGuid = IID_IDXGIDevice;
        hr = Marshal.QueryInterface(_d3dDevice, ref dxgiGuid, out IntPtr dxgiDev);
        if (hr < 0 || dxgiDev == IntPtr.Zero)
            throw new COMException("QueryInterface(IDXGIDevice) failed", hr);

        try
        {
            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDev, out IntPtr inspectable);
            if (hr < 0 || inspectable == IntPtr.Zero)
                throw new COMException("CreateDirect3D11DeviceFromDXGIDevice failed", hr);
            try
            {
                _winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }
        finally
        {
            Marshal.Release(dxgiDev);
        }
    }

    public bool EnsureTarget(CaptureTarget target, CaptureRect fullBounds)
    {
        if (_activeTarget != null &&
            _activeTarget.IsMonitor == target.IsMonitor &&
            _activeTarget.MonitorIndex == target.MonitorIndex &&
            _activeTarget.WindowHandle == target.WindowHandle &&
            _session != null)
        {
            return true;
        }

        StopSession();
        LastError = string.Empty;

        try
        {
            const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
            int hr = WindowsCreateString(className, className.Length, out IntPtr hstr);
            if (hr < 0)
            {
                LastError = $"WindowsCreateString failed (0x{hr:X8})";
                return false;
            }

            IntPtr interopPtr = IntPtr.Zero;
            IntPtr itemPtr = IntPtr.Zero;
            try
            {
                Guid factoryIid = IID_IGraphicsCaptureItemInterop;
                hr = RoGetActivationFactory(hstr, ref factoryIid, out interopPtr);
                if (hr < 0 || interopPtr == IntPtr.Zero)
                {
                    LastError = $"RoGetActivationFactory failed (0x{hr:X8})";
                    return false;
                }

                Guid itemIid = IID_GraphicsCaptureItem;
                if (target.IsMonitor)
                {
                    var center = new POINT
                    {
                        X = fullBounds.X + fullBounds.Width / 2,
                        Y = fullBounds.Y + fullBounds.Height / 2,
                    };
                    IntPtr hMon = MonitorFromPoint(center, 2 /* MONITOR_DEFAULTTONEAREST */);
                    // IGraphicsCaptureItemInterop: IUnknown (0,1,2), CreateForWindow (3), CreateForMonitor (4)
                    var createMon = GetVTableMethod<CreateForMonitorDelegate>(interopPtr, 4);
                    hr = createMon(interopPtr, hMon, ref itemIid, out itemPtr);
                }
                else
                {
                    var createWin = GetVTableMethod<CreateForWindowDelegate>(interopPtr, 3);
                    hr = createWin(interopPtr, target.WindowHandle, ref itemIid, out itemPtr);
                }
            }
            finally
            {
                if (interopPtr != IntPtr.Zero) Marshal.Release(interopPtr);
                WindowsDeleteString(hstr);
            }

            if (hr < 0 || itemPtr == IntPtr.Zero)
            {
                LastError = $"WGC CreateForTarget failed (0x{hr:X8})";
                return false;
            }

            try
            {
                _item = WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(itemPtr);
            }

            _poolSize = _item.Size;
            if (_poolSize.Width <= 0 || _poolSize.Height <= 0)
            {
                StopSession();
                return false;
            }

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice!,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _poolSize
            );
            _session = _framePool.CreateCaptureSession(_item);

            // Disable cursor and yellow capture border where supported (Windows 11 / Win10 2004+)
            try { _session.IsCursorCaptureEnabled = false; } catch { }
            try { _session.IsBorderRequired = false; } catch { }

            _session.StartCapture();
            _activeTarget = target;
            _isMonitorTarget = target.IsMonitor;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StopSession();
            return false;
        }
    }

    /// <summary>
    /// Pull the latest captured WGC frame, GPU-copy only the bottom ROI strip into a staging texture,
    /// and copy into `buffer` as top-down BGRA32. Returns false if no new frame is ready yet.
    /// </summary>
    public bool TryGrabBottomRoi(
        double bottomRatio,
        ref byte[] buffer,
        out int roiW,
        out int roiH,
        out int stride,
        out int actualFullW,
        out int actualFullH)
    {
        roiW = roiH = stride = actualFullW = actualFullH = 0;
        if (_framePool == null || _d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero)
            return false;

        // Drain queued frames so we always process the freshest frame with minimal latency
        Direct3D11CaptureFrame? latest = null;
        while (true)
        {
            var next = _framePool.TryGetNextFrame();
            if (next == null) break;
            latest?.Dispose();
            latest = next;
        }

        if (latest == null)
            return false;

        using (latest)
        {
            var contentSize = latest.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
                return false;

            // Recreate frame pool if target window resized
            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                _poolSize = contentSize;
                _framePool.Recreate(
                    _winrtDevice!,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    _poolSize
                );
            }

            IntPtr srcTex = GetTextureFromSurface(latest.Surface);
            if (srcTex == IntPtr.Zero)
                return false;

            try
            {
                // Query actual texture dimensions to guard against out-of-bounds CopySubresourceRegion
                var desc = GetTextureDesc(srcTex);
                int texW = (int)Math.Min(desc.Width, (uint)contentSize.Width);
                int texH = (int)Math.Min(desc.Height, (uint)contentSize.Height);
                if (texW < 32 || texH < 32)
                    return false;

                actualFullW = texW;
                actualFullH = texH;

                roiW = texW;
                roiH = Math.Clamp((int)Math.Round(texH * bottomRatio), 32, texH);
                int roiY = texH - roiH;
                stride = roiW * 4;

                EnsureStagingTexture(roiW, roiH);

                var srcBox = new D3D11_BOX
                {
                    left = 0,
                    top = (uint)roiY,
                    front = 0,
                    right = (uint)roiW,
                    bottom = (uint)(roiY + roiH),
                    back = 1,
                };

                // ID3D11DeviceContext::CopySubresourceRegion is vtable slot 46
                var copyFn = GetVTableMethod<CopySubresourceRegionDelegate>(_d3dContext, 46);
                copyFn(_d3dContext, _stagingTex, 0, 0, 0, 0, srcTex, 0, ref srcBox);

                // ID3D11DeviceContext::Map is vtable slot 14; Unmap is slot 15
                var mapFn = GetVTableMethod<MapDelegate>(_d3dContext, 14);
                var unmapFn = GetVTableMethod<UnmapDelegate>(_d3dContext, 15);

                int hr = mapFn(_d3dContext, _stagingTex, 0, D3D11_MAP_READ, 0, out var mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero)
                    return false;

                try
                {
                    int needed = stride * roiH;
                    if (buffer.Length < needed)
                        buffer = new byte[needed];

                    unsafe
                    {
                        byte* srcPtr = (byte*)mapped.pData;
                        int srcPitch = (int)mapped.RowPitch;
                        fixed (byte* dstPtr = buffer)
                        {
                            if (srcPitch == stride)
                            {
                                Buffer.MemoryCopy(srcPtr, dstPtr, needed, needed);
                            }
                            else
                            {
                                for (int y = 0; y < roiH; y++)
                                {
                                    Buffer.MemoryCopy(srcPtr + y * srcPitch, dstPtr + y * stride, stride, stride);
                                }
                            }
                        }
                    }
                    return true;
                }
                finally
                {
                    unmapFn(_d3dContext, _stagingTex, 0);
                }
            }
            finally
            {
                Marshal.Release(srcTex);
            }
        }
    }

    private static IntPtr GetTextureFromSurface(IDirect3DSurface surface)
    {
        IntPtr abi = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        if (abi == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            Guid accessIid = IID_IDirect3DDxgiInterfaceAccess;
            int hr = Marshal.QueryInterface(abi, ref accessIid, out IntPtr accessPtr);
            if (hr < 0 || accessPtr == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                Guid texIid = IID_ID3D11Texture2D;
                // IDirect3DDxgiInterfaceAccess: IUnknown (0,1,2), GetInterface (3)
                var getIf = GetVTableMethod<DxgiAccessGetInterfaceDelegate>(accessPtr, 3);
                hr = getIf(accessPtr, ref texIid, out IntPtr texPtr);
                return hr >= 0 ? texPtr : IntPtr.Zero;
            }
            finally
            {
                Marshal.Release(accessPtr);
            }
        }
        finally
        {
            Marshal.Release(abi);
        }
    }

    private static D3D11_TEXTURE2D_DESC GetTextureDesc(IntPtr tex)
    {
        // ID3D11Texture2D::GetDesc is vtable slot 10
        var fn = GetVTableMethod<GetDescDelegate>(tex, 10);
        fn(tex, out var desc);
        return desc;
    }

    private void EnsureStagingTexture(int w, int h)
    {
        if (_stagingTex != IntPtr.Zero && _stagingW == w && _stagingH == h)
            return;

        if (_stagingTex != IntPtr.Zero)
        {
            Marshal.Release(_stagingTex);
            _stagingTex = IntPtr.Zero;
        }

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };

        // ID3D11Device::CreateTexture2D is vtable slot 5
        var createTex = GetVTableMethod<CreateTexture2DDelegate>(_d3dDevice, 5);
        int hr = createTex(_d3dDevice, ref desc, IntPtr.Zero, out _stagingTex);
        if (hr < 0 || _stagingTex == IntPtr.Zero)
            throw new COMException("CreateTexture2D(staging) failed", hr);

        _stagingW = w;
        _stagingH = h;
    }

    private static T GetVTableMethod<T>(IntPtr comObj, int slot) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObj);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    public void StopSession()
    {
        try { _session?.Dispose(); } catch { }
        try { _framePool?.Dispose(); } catch { }
        _session = null;
        _framePool = null;
        _item = null;
        _activeTarget = null;
    }

    public void Dispose()
    {
        StopSession();
        if (_stagingTex != IntPtr.Zero) { Marshal.Release(_stagingTex); _stagingTex = IntPtr.Zero; }
        _winrtDevice?.Dispose();
        _winrtDevice = null;
        if (_d3dContext != IntPtr.Zero) { Marshal.Release(_d3dContext); _d3dContext = IntPtr.Zero; }
        if (_d3dDevice != IntPtr.Zero) { Marshal.Release(_d3dDevice); _d3dDevice = IntPtr.Zero; }
    }
}
