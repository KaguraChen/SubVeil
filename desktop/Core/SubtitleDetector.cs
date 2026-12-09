using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SubVeil.Core;

public readonly record struct Detection(
    float X1,
    float Y1,
    float X2,
    float Y2,
    float Conf,
    int ClassId
)
{
    public const int ClsZhSub = 0;
    public const int ClsOtherSub = 1;

    public float Width => Math.Max(0f, X2 - X1);
    public float Height => Math.Max(0f, Y2 - Y1);
    public float Cx => 0.5f * (X1 + X2);
    public float Cy => 0.5f * (Y1 + Y2);
}

/// <summary>
/// High-speed ONNX Runtime YOLO11n detector with DirectML GPU acceleration (auto-selecting
/// the discrete GPU on hybrid Optimus laptops) and automatic CPU fallback.
/// Coordinates returned are in ROI-local pixel space [0..roiW, 0..roiH].
/// </summary>
public sealed class SubtitleDetector : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inputH;
    private readonly int _inputW;
    private readonly float[] _inputBuffer;
    private readonly DenseTensor<float> _inputTensor;
    private readonly NamedOnnxValue[] _inputs;

    public int InputHeight => _inputH;
    public int InputWidth => _inputW;
    public bool IsUsingGpu { get; }
    public string ProviderLabel { get; }
    public string LastGpuError { get; } = string.Empty;

    public SubtitleDetector(string onnxModelPath, bool useGpu = true, int? intraOpThreads = null)
    {
        if (!System.IO.File.Exists(onnxModelPath))
            throw new System.IO.FileNotFoundException("ONNX model not found.", onnxModelPath);

        InferenceSession? session = null;
        bool gpuActive = false;
        string label = "CPU";
        string gpuErr = string.Empty;

        if (useGpu)
        {
            // Preload the bundled DirectML.dll BEFORE ONNX Runtime calls LoadLibrary("DirectML.dll"),
            // including the .NET single-file extraction folder in NATIVE_DLL_SEARCH_DIRECTORIES,
            // so Windows doesn't pick an older inbox C:\Windows\System32\DirectML.dll.
            TryPreloadBundledDirectMl();

            var (bestIdx, bestName) = FindBestDirectMlAdapter();
            if (bestIdx >= 0)
            {
                try
                {
                    var dmlOpts = new SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                        EnableMemoryPattern = false, // Required by DirectML Execution Provider
                    };
                    dmlOpts.AppendExecutionProvider_DML(bestIdx);
                    session = new InferenceSession(onnxModelPath, dmlOpts);
                    gpuActive = true;
                    label = $"GPU · {ShortenGpuName(bestName)}";
                }
                catch (Exception ex)
                {
                    gpuErr = $"idx={bestIdx} ({bestName}): {ex.GetType().Name}: {ex.Message}";
                    session = null;
                }
            }
        }

        if (session == null)
        {
            var cpuOpts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = intraOpThreads ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            };
            session = new InferenceSession(onnxModelPath, cpuOpts);
            gpuActive = false;
            label = "CPU";
        }

        _session = session;
        IsUsingGpu = gpuActive;
        ProviderLabel = label;
        LastGpuError = gpuErr;

        var meta = _session.InputMetadata.First();
        _inputName = meta.Key;
        var dims = meta.Value.Dimensions;
        _inputH = (dims.Length == 4 && dims[2] > 0) ? dims[2] : 256;
        _inputW = (dims.Length == 4 && dims[3] > 0) ? dims[3] : 960;

        _inputBuffer = new float[3 * _inputH * _inputW];
        _inputTensor = new DenseTensor<float>(_inputBuffer, new[] { 1, 3, _inputH, _inputW });
        _inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, _inputTensor) };
    }

    public List<Detection> DetectBgra(
        byte[] bgra,
        int roiW,
        int roiH,
        int stride,
        float confThresh = 0.25f,
        float iouThresh = 0.45f)
    {
        if (roiW <= 0 || roiH <= 0)
            return new List<Detection>();

        PreprocessLetterboxBgra(bgra, roiW, roiH, stride, out float ratio, out int padX, out int padY);

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session.Run(_inputs);
        var output = results[0].AsTensor<float>();
        var dims = output.Dimensions; // [1, 4 + nc, N]
        if (dims.Length != 3 || dims[1] < 5)
            return new List<Detection>();

        int channels = dims[1];
        int numAnchors = dims[2];
        int numClasses = channels - 4;

        ReadOnlySpan<float> raw = output is DenseTensor<float> dt
            ? dt.Buffer.Span
            : output.ToArray();

        var candidates = new List<Detection>(32);
        float invRatio = 1.0f / ratio;

        for (int a = 0; a < numAnchors; a++)
        {
            int bestCls = 0;
            float bestScore = raw[4 * numAnchors + a];
            for (int c = 1; c < numClasses; c++)
            {
                float sc = raw[(4 + c) * numAnchors + a];
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestCls = c;
                }
            }

            if (bestScore < confThresh)
                continue;

            float cx = raw[0 * numAnchors + a];
            float cy = raw[1 * numAnchors + a];
            float bw = raw[2 * numAnchors + a];
            float bh = raw[3 * numAnchors + a];

            float x1 = Math.Clamp((cx - 0.5f * bw - padX) * invRatio, 0f, roiW);
            float y1 = Math.Clamp((cy - 0.5f * bh - padY) * invRatio, 0f, roiH);
            float x2 = Math.Clamp((cx + 0.5f * bw - padX) * invRatio, 0f, roiW);
            float y2 = Math.Clamp((cy + 0.5f * bh - padY) * invRatio, 0f, roiH);

            if (x2 - x1 < 4f || y2 - y1 < 4f)
                continue;

            candidates.Add(new Detection(x1, y1, x2, y2, bestScore, bestCls));
        }

        if (candidates.Count <= 1)
            return candidates;

        return AgnosticNms(candidates, iouThresh);
    }

    private unsafe void PreprocessLetterboxBgra(
        byte[] bgra, int srcW, int srcH, int stride,
        out float ratio, out int padLeft, out int padTop)
    {
        ratio = Math.Min((float)_inputH / srcH, (float)_inputW / srcW);
        int newW = Math.Clamp((int)MathF.Round(srcW * ratio), 1, _inputW);
        int newH = Math.Clamp((int)MathF.Round(srcH * ratio), 1, _inputH);
        padLeft = (_inputW - newW) / 2;
        padTop = (_inputH - newH) / 2;

        const float padVal = 114f / 255f;
        int planeSize = _inputH * _inputW;
        Array.Fill(_inputBuffer, padVal);

        float scaleX = (float)srcW / newW;
        float scaleY = (float)srcH / newH;
        const float inv255 = 1.0f / 255.0f;

        fixed (byte* srcPtr = bgra)
        fixed (float* dstPtr = _inputBuffer)
        {
            float* dstR = dstPtr;
            float* dstG = dstPtr + planeSize;
            float* dstB = dstPtr + 2 * planeSize;

            for (int dy = 0; dy < newH; dy++)
            {
                float sy = (dy + 0.5f) * scaleY - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(sy), 0, srcH - 1);
                int y1 = Math.Min(y0 + 1, srcH - 1);
                float wy = Math.Clamp(sy - y0, 0f, 1f);
                float wy0 = 1f - wy;

                byte* row0 = srcPtr + y0 * stride;
                byte* row1 = srcPtr + y1 * stride;
                int dstRowOff = (padTop + dy) * _inputW + padLeft;

                for (int dx = 0; dx < newW; dx++)
                {
                    float sx = (dx + 0.5f) * scaleX - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(sx), 0, srcW - 1);
                    int x1 = Math.Min(x0 + 1, srcW - 1);
                    float wx = Math.Clamp(sx - x0, 0f, 1f);
                    float wx0 = 1f - wx;

                    float w00 = wx0 * wy0;
                    float w10 = wx * wy0;
                    float w01 = wx0 * wy;
                    float w11 = wx * wy;

                    byte* p00 = row0 + (x0 << 2);
                    byte* p10 = row0 + (x1 << 2);
                    byte* p01 = row1 + (x0 << 2);
                    byte* p11 = row1 + (x1 << 2);

                    int dIdx = dstRowOff + dx;
                    dstB[dIdx] = (p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11) * inv255;
                    dstG[dIdx] = (p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11) * inv255;
                    dstR[dIdx] = (p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11) * inv255;
                }
            }
        }
    }

    private static List<Detection> AgnosticNms(List<Detection> dets, float iouThresh)
    {
        dets.Sort((a, b) => b.Conf.CompareTo(a.Conf));
        var kept = new List<Detection>(dets.Count);
        Span<bool> suppressed = dets.Count <= 256 ? stackalloc bool[dets.Count] : new bool[dets.Count];

        for (int i = 0; i < dets.Count; i++)
        {
            if (suppressed[i]) continue;
            var a = dets[i];
            kept.Add(a);
            float areaA = a.Width * a.Height;

            for (int j = i + 1; j < dets.Count; j++)
            {
                if (suppressed[j]) continue;
                var b = dets[j];
                float ix1 = Math.Max(a.X1, b.X1);
                float iy1 = Math.Max(a.Y1, b.Y1);
                float ix2 = Math.Min(a.X2, b.X2);
                float iy2 = Math.Min(a.Y2, b.Y2);
                float inter = Math.Max(0f, ix2 - ix1) * Math.Max(0f, iy2 - iy1);
                if (inter <= 0f) continue;

                float areaB = b.Width * b.Height;
                float iou = inter / (areaA + areaB - inter + 1e-6f);
                if (iou > iouThresh)
                    suppressed[j] = true;
            }
        }
        return kept;
    }

    // --- Minimal DXGI hardware GPU enumeration so hybrid laptops auto-pick discrete RTX/RX GPU ---

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    private static (int Index, string Name) FindBestDirectMlAdapter()
    {
        int bestIdx = -1;
        string bestName = "DirectML";
        ulong bestVram = 0;

        try
        {
            Guid iid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(ref iid, out IntPtr factory) < 0 || factory == IntPtr.Zero)
                return (0, "DirectML");

            try
            {
                // IDXGIFactory1::EnumAdapters1 is vtable slot 12
                IntPtr vtable = Marshal.ReadIntPtr(factory);
                var enumFn = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                    Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size)
                );

                for (uint i = 0; i < 8; i++)
                {
                    if (enumFn(factory, i, out IntPtr adapter) < 0 || adapter == IntPtr.Zero)
                        break;

                    try
                    {
                        // IDXGIAdapter1::GetDesc1 is vtable slot 10
                        IntPtr aVtable = Marshal.ReadIntPtr(adapter);
                        var descFn = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                            Marshal.ReadIntPtr(aVtable, 10 * IntPtr.Size)
                        );
                        if (descFn(adapter, out var desc) >= 0)
                        {
                            if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                                continue;
                            ulong vram = desc.DedicatedVideoMemory;
                            if (bestIdx < 0 || vram > bestVram)
                            {
                                bestIdx = (int)i;
                                bestVram = vram;
                                bestName = desc.Description?.Trim() ?? $"GPU {i}";
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapter);
                    }
                }
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        catch
        {
            return (0, "DirectML");
        }

        return bestIdx >= 0 ? (bestIdx, bestName) : (0, "DirectML");
    }

    private static void TryPreloadBundledDirectMl()
    {
        var searchDirs = new List<string> { AppContext.BaseDirectory };
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeDirs)
        {
            foreach (string dir in nativeDirs.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim();
                if (trimmed.Length > 0 && !searchDirs.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    searchDirs.Add(trimmed);
            }
        }

        foreach (string dir in searchDirs)
        {
            string candidate = System.IO.Path.Combine(dir, "DirectML.dll");
            if (System.IO.File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out _))
                return;
        }
    }

    private static string ShortenGpuName(string name)
    {
        return name
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon ", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    public void Dispose() => _session.Dispose();
}
