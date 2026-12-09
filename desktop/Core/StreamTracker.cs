namespace SubVeil.Core;

public sealed class TrackerOptions
{
    public float ConfMin { get; set; } = 0.32f;
    public float ConfInstant { get; set; } = 0.55f;
    public float ConfOther { get; set; } = 0.35f;
    public int ConfirmHits { get; set; } = 2;

    public double HoldGraceSec { get; set; } = 0.32;
    public float PixelMaeDropThresh { get; set; } = 55.0f;
    public int ForeignHoldSteps { get; set; } = 2;

    public float MinBoxW { get; set; } = 14f;
    public float MinBoxH { get; set; } = 12f;
    public float MaxBoxHRatio { get; set; } = 0.45f;
    public float MinCyRoiRatio { get; set; } = 0.14f;

    public float EmaAlphaY { get; set; } = 0.30f;
    public float EmaAlphaXSteady { get; set; } = 0.35f;
    public float EmaAlphaXExpand { get; set; } = 0.95f;
    public float EmaAlphaXShrink { get; set; } = 0.85f;
    public float ShrinkResetRatio { get; set; } = 0.72f;
    public float DeadbandPx { get; set; } = 4.0f;

    public bool ProgressiveLookahead { get; set; } = true;
    public float GrowthVelThresh { get; set; } = 25f;
    public float LookaheadSec { get; set; } = 0.08f;
    public float MaxLookaheadPx { get; set; } = 30f;

    public float PadX { get; set; } = 4f;
    public float PadY { get; set; } = 1.5f;
    public bool ProtectForeignSubtitles { get; set; } = true;
    public float ForeignMarginPx { get; set; } = 3f;
}

public readonly record struct TrackedMaskBox(
    int TrackId,
    float X1,
    float Y1,
    float X2,
    float Y2,
    float Conf,
    bool Coasted
);

/// <summary>
/// Strictly causal temporal tracker for real-time Chinese subtitle masking.
/// Port of training/stream_tracker.py operating in ROI-local coordinates [0..roiW, 0..roiH].
/// </summary>
public sealed class StreamTracker
{
    private sealed class TrackState
    {
        public int Id;
        public float X1, Y1, X2, Y2, Conf;
        public double LastTs;
        public int Hits = 1;
        public int Misses;
        public bool Confirmed;
        public float Vx1, Vx2;
        public byte[]? LastPatch;

        public float W => Math.Max(0f, X2 - X1);
        public float H => Math.Max(0f, Y2 - Y1);
        public float Cx => 0.5f * (X1 + X2);
        public float Cy => 0.5f * (Y1 + Y2);
    }

    private sealed class ForeignState
    {
        public float X1, Y1, X2, Y2, Conf;
        public int Misses;
        public float Cy => 0.5f * (Y1 + Y2);
    }

    private int _roiW;
    private int _roiH;
    private int _nextId = 1;
    private double _lastUpdateTs;
    private List<TrackState> _zhTracks = new();
    private List<ForeignState> _foreignBoxes = new();

    private float? _zhBandY;
    private float _zhBandH = 36f;
    private int _zhBandCount;
    private float? _otherBandY;
    private int _otherBandCount;

    public TrackerOptions Options { get; } = new();

    public void Reset(int roiW, int roiH)
    {
        _roiW = Math.Max(1, roiW);
        _roiH = Math.Max(1, roiH);
        _zhTracks.Clear();
        _foreignBoxes.Clear();
        _zhBandY = null;
        _zhBandH = 36f;
        _zhBandCount = 0;
        _otherBandY = null;
        _otherBandCount = 0;
    }

    public List<TrackedMaskBox> Update(
        List<Detection> detections,
        byte[] roiBgra,
        int roiW,
        int roiH,
        int stride,
        double ts)
    {
        if (Math.Abs(roiW - _roiW) > 16 || Math.Abs(roiH - _roiH) > 16)
            Reset(roiW, roiH);

        _roiW = Math.Max(1, roiW);
        _roiH = Math.Max(1, roiH);
        _lastUpdateTs = ts;

        var rawZh = new List<Detection>(8);
        var rawOther = new List<Detection>(8);
        foreach (var d in detections)
        {
            if (d.ClassId == Detection.ClsZhSub) rawZh.Add(d);
            else if (d.ClassId == Detection.ClsOtherSub) rawOther.Add(d);
        }

        // 1. Update foreign subtitle protection zones
        UpdateForeignBoxes(rawOther);

        // 2. Filter candidate zh_sub detections
        var validZh = new List<Detection>(rawZh.Count);
        foreach (var d in rawZh)
        {
            if (d.Conf < Options.ConfMin) continue;
            if (!IsGeometricallyValid(d)) continue;
            if (Options.ProtectForeignSubtitles && IsForeignBandConflict(d)) continue;
            validZh.Add(d);
        }

        // 3. Greedy best-pair row-aware association
        var pairs = new List<(float Score, int Ti, int Di)>();
        for (int ti = 0; ti < _zhTracks.Count; ti++)
        {
            for (int di = 0; di < validZh.Count; di++)
            {
                float sc = MatchScore(_zhTracks[ti], validZh[di]);
                if (sc > 0f) pairs.Add((sc, ti, di));
            }
        }
        pairs.Sort((a, b) => b.Score.CompareTo(a.Score));

        var matchedT = new HashSet<int>();
        var matchedD = new HashSet<int>();
        foreach (var (_, ti, di) in pairs)
        {
            if (matchedT.Contains(ti) || matchedD.Contains(di)) continue;
            matchedT.Add(ti);
            matchedD.Add(di);
            UpdateMatchedTrack(_zhTracks[ti], validZh[di], roiBgra, stride, ts);
        }

        // 4. Unmatched tracks: pixel-MAE-guarded short coasting vs instant scene-cut drop
        var surviving = new List<TrackState>(_zhTracks.Count + validZh.Count);
        for (int ti = 0; ti < _zhTracks.Count; ti++)
        {
            var trk = _zhTracks[ti];
            if (matchedT.Contains(ti))
            {
                surviving.Add(trk);
                continue;
            }
            if (!trk.Confirmed)
                continue; // Drop 1-frame unconfirmed glitch

            trk.Misses++;
            trk.Vx1 = 0f;
            trk.Vx2 = 0f;
            if ((ts - trk.LastTs) > Options.HoldGraceSec)
                continue;

            byte[]? curPatch = ExtractSmallLumaPatch(roiBgra, _roiW, _roiH, stride, trk.X1, trk.Y1, trk.X2, trk.Y2);
            if (curPatch != null && trk.LastPatch != null && ComputeMae(curPatch, trk.LastPatch) >= Options.PixelMaeDropThresh)
                continue; // Scene cut or subtitle cleared -> drop immediately

            surviving.Add(trk);
        }

        // 5. Spawn new tracks (two-tier hysteresis birth)
        for (int di = 0; di < validZh.Count; di++)
        {
            if (matchedD.Contains(di)) continue;
            var det = validZh[di];
            bool instantConfirm = det.Conf >= Options.ConfInstant && IsInZhBand(det);
            var trk = new TrackState
            {
                Id = _nextId++,
                X1 = det.X1,
                Y1 = det.Y1,
                X2 = det.X2,
                Y2 = det.Y2,
                Conf = det.Conf,
                LastTs = ts,
                Hits = 1,
                Misses = 0,
                Confirmed = instantConfirm,
                LastPatch = ExtractSmallLumaPatch(roiBgra, _roiW, _roiH, stride, det.X1, det.Y1, det.X2, det.Y2),
            };
            surviving.Add(trk);
        }

        _zhTracks = surviving;

        // 6. Update running Chinese vertical band prior
        foreach (var trk in _zhTracks)
        {
            if (trk.Confirmed && trk.Misses == 0 && trk.Conf >= 0.65f)
            {
                if (_zhBandY == null)
                {
                    _zhBandY = trk.Cy;
                    _zhBandH = trk.H;
                }
                else
                {
                    _zhBandY = 0.94f * _zhBandY.Value + 0.06f * trk.Cy;
                    _zhBandH = 0.94f * _zhBandH + 0.06f * trk.H;
                }
                _zhBandCount++;
            }
        }

        return GetBoxes(ts);
    }

    public List<TrackedMaskBox> GetBoxes(double ts)
    {
        float dtSub = (float)Math.Clamp(ts - _lastUpdateTs, 0.0, 0.25);
        var outputs = new List<TrackedMaskBox>(_zhTracks.Count);

        foreach (var trk in _zhTracks)
        {
            if (!trk.Confirmed) continue;

            float extraRight = 0f;
            float extraLeft = 0f;
            if (Options.ProgressiveLookahead && trk.Misses == 0)
            {
                if (trk.Vx2 >= Options.GrowthVelThresh)
                    extraRight = Math.Min(Options.MaxLookaheadPx, trk.Vx2 * (Options.LookaheadSec + 0.5f * dtSub));
                if (trk.Vx1 <= -Options.GrowthVelThresh)
                    extraLeft = Math.Min(Options.MaxLookaheadPx, (-trk.Vx1) * (Options.LookaheadSec + 0.5f * dtSub));
            }

            float x1 = Math.Max(0f, trk.X1 - Options.PadX - extraLeft);
            float y1 = Math.Max(0f, trk.Y1 - Options.PadY);
            float x2 = Math.Min(_roiW, trk.X2 + Options.PadX + extraRight);
            float y2 = Math.Min(_roiH, trk.Y2 + Options.PadY);

            if (Options.ProtectForeignSubtitles)
            {
                if (!TryClipAgainstForeign(ref x1, ref y1, ref x2, ref y2))
                    continue;
            }

            outputs.Add(new TrackedMaskBox(trk.Id, x1, y1, x2, y2, trk.Conf, trk.Misses > 0));
        }

        return outputs;
    }

    private bool IsGeometricallyValid(Detection d)
    {
        if (d.Width < Options.MinBoxW || d.Height < Options.MinBoxH) return false;
        if (d.Height > _roiH * Options.MaxBoxHRatio) return false;
        if (d.Cy / _roiH < Options.MinCyRoiRatio) return false;
        return true;
    }

    private bool IsInZhBand(Detection d)
    {
        if (_zhBandY == null || _zhBandCount < 3)
            return (d.Cy / _roiH) >= 0.25f;
        return Math.Abs(d.Cy - _zhBandY.Value) <= Math.Max(2.6f * _zhBandH, 95f);
    }

    private bool IsForeignBandConflict(Detection d)
    {
        if (_zhBandY == null || _otherBandY == null || _zhBandCount < 5 || _otherBandCount < 5)
            return false;
        float sep = Math.Abs(_zhBandY.Value - _otherBandY.Value);
        if (sep < 22f) return false;
        float distOther = Math.Abs(d.Cy - _otherBandY.Value);
        float distZh = Math.Abs(d.Cy - _zhBandY.Value);
        return d.Conf < 0.62f && distOther < 0.35f * sep && distZh > 0.65f * sep;
    }

    private void UpdateForeignBoxes(List<Detection> otherDets)
    {
        var matchedPrev = new HashSet<int>();
        var next = new List<ForeignState>(otherDets.Count + _foreignBoxes.Count);

        foreach (var d in otherDets)
        {
            if (d.Conf < Options.ConfOther || !IsGeometricallyValid(d)) continue;
            int bestI = -1;
            float bestScore = 0f;
            for (int i = 0; i < _foreignBoxes.Count; i++)
            {
                if (matchedPrev.Contains(i)) continue;
                var fb = _foreignBoxes[i];
                float vOv = VerticalOverlapRatio(d.Y1, d.Y2, fb.Y1, fb.Y2);
                if (vOv >= 0.45f && HorizontalOverlap(d.X1, d.X2, fb.X1, fb.X2) > -40f && vOv > bestScore)
                {
                    bestScore = vOv;
                    bestI = i;
                }
            }

            if (bestI >= 0)
            {
                matchedPrev.Add(bestI);
                var fb = _foreignBoxes[bestI];
                next.Add(new ForeignState
                {
                    X1 = Math.Min(d.X1, 0.7f * d.X1 + 0.3f * fb.X1),
                    Y1 = 0.6f * d.Y1 + 0.4f * fb.Y1,
                    X2 = Math.Max(d.X2, 0.7f * d.X2 + 0.3f * fb.X2),
                    Y2 = 0.6f * d.Y2 + 0.4f * fb.Y2,
                    Conf = d.Conf,
                    Misses = 0,
                });
            }
            else
            {
                next.Add(new ForeignState { X1 = d.X1, Y1 = d.Y1, X2 = d.X2, Y2 = d.Y2, Conf = d.Conf });
            }

            if (d.Conf >= 0.55f)
            {
                _otherBandY = _otherBandY == null ? d.Cy : 0.92f * _otherBandY.Value + 0.08f * d.Cy;
                _otherBandCount++;
            }
        }

        for (int i = 0; i < _foreignBoxes.Count; i++)
        {
            var fb = _foreignBoxes[i];
            if (!matchedPrev.Contains(i) && fb.Misses < Options.ForeignHoldSteps && fb.Conf >= 0.50f)
            {
                next.Add(new ForeignState
                {
                    X1 = fb.X1, Y1 = fb.Y1, X2 = fb.X2, Y2 = fb.Y2,
                    Conf = fb.Conf * 0.85f, Misses = fb.Misses + 1,
                });
            }
        }

        _foreignBoxes = next;
    }

    private static float MatchScore(TrackState trk, Detection det)
    {
        float vOv = VerticalOverlapRatio(trk.Y1, trk.Y2, det.Y1, det.Y2);
        float cyDist = Math.Abs(trk.Cy - det.Cy);
        float minH = Math.Max(12f, Math.Min(trk.H, det.Height));
        if (vOv < 0.45f && cyDist > 0.60f * minH) return -1f;

        float hOv = HorizontalOverlap(trk.X1, trk.X2, det.X1, det.X2);
        bool leftClose = Math.Abs(det.X1 - trk.X1) <= 45f;
        bool centerClose = Math.Abs(det.Cx - trk.Cx) <= 85f;
        if (hOv <= -20f && !leftClose && !centerClose) return -1f;

        float hRatio = Math.Max(0f, hOv) / Math.Max(1f, Math.Min(trk.W, det.Width));
        float anchorBonus = leftClose ? 0.4f : (centerClose ? 0.25f : 0f);
        return vOv + 0.6f * hRatio + anchorBonus - 0.002f * cyDist;
    }

    private void UpdateMatchedTrack(TrackState trk, Detection det, byte[] roiBgra, int stride, double ts)
    {
        float dt = (float)Math.Max(0.05, ts - trk.LastTs);
        float dx2 = det.X2 - trk.X2;
        float dx1 = det.X1 - trk.X1;

        if (dx2 > Options.DeadbandPx && det.Width >= trk.W * 0.95f)
        {
            float inst = dx2 / dt;
            trk.Vx2 = trk.Vx2 > 0f ? 0.6f * inst + 0.4f * trk.Vx2 : inst;
        }
        else trk.Vx2 *= 0.25f;

        if (dx1 < -Options.DeadbandPx && det.Width >= trk.W * 0.95f)
        {
            float inst = dx1 / dt;
            trk.Vx1 = trk.Vx1 < 0f ? 0.6f * inst + 0.4f * trk.Vx1 : inst;
        }
        else trk.Vx1 *= 0.25f;

        bool isNewShorter = det.Width < trk.W * Options.ShrinkResetRatio;

        if (det.X1 < trk.X1 - Options.DeadbandPx)
            trk.X1 = Options.EmaAlphaXExpand * det.X1 + (1f - Options.EmaAlphaXExpand) * trk.X1;
        else if (isNewShorter)
            trk.X1 = Options.EmaAlphaXShrink * det.X1 + (1f - Options.EmaAlphaXShrink) * trk.X1;
        else if (Math.Abs(det.X1 - trk.X1) > Options.DeadbandPx)
            trk.X1 = Options.EmaAlphaXSteady * det.X1 + (1f - Options.EmaAlphaXSteady) * trk.X1;

        if (det.X2 > trk.X2 + Options.DeadbandPx)
            trk.X2 = Options.EmaAlphaXExpand * det.X2 + (1f - Options.EmaAlphaXExpand) * trk.X2;
        else if (isNewShorter)
            trk.X2 = Options.EmaAlphaXShrink * det.X2 + (1f - Options.EmaAlphaXShrink) * trk.X2;
        else if (Math.Abs(det.X2 - trk.X2) > Options.DeadbandPx)
            trk.X2 = Options.EmaAlphaXSteady * det.X2 + (1f - Options.EmaAlphaXSteady) * trk.X2;

        if (Math.Abs(det.Y1 - trk.Y1) > Options.DeadbandPx)
            trk.Y1 = Options.EmaAlphaY * det.Y1 + (1f - Options.EmaAlphaY) * trk.Y1;
        if (Math.Abs(det.Y2 - trk.Y2) > Options.DeadbandPx)
            trk.Y2 = Options.EmaAlphaY * det.Y2 + (1f - Options.EmaAlphaY) * trk.Y2;

        trk.Conf = 0.7f * det.Conf + 0.3f * trk.Conf;
        trk.Hits++;
        trk.Misses = 0;
        trk.LastTs = ts;
        trk.LastPatch = ExtractSmallLumaPatch(roiBgra, _roiW, _roiH, stride, trk.X1, trk.Y1, trk.X2, trk.Y2);

        if (!trk.Confirmed && (trk.Hits >= Options.ConfirmHits || det.Conf >= Options.ConfInstant))
            trk.Confirmed = true;
    }

    private bool TryClipAgainstForeign(ref float x1, ref float y1, ref float x2, ref float y2)
    {
        float margin = Options.ForeignMarginPx;
        float zCy = 0.5f * (y1 + y2);

        foreach (var fb in _foreignBoxes)
        {
            if (HorizontalOverlap(x1, x2, fb.X1, fb.X2) <= -8f) continue;
            if (y2 > fb.Y1 - margin && y1 < fb.Y2 + margin)
            {
                if (zCy <= fb.Cy)
                    y2 = Math.Min(y2, fb.Y1 - margin);
                else
                    y1 = Math.Max(y1, fb.Y2 + margin);
            }
        }
        return (y2 - y1) >= 10f && (x2 - x1) >= 10f;
    }

    private static float VerticalOverlapRatio(float ay1, float ay2, float by1, float by2)
    {
        float inter = Math.Max(0f, Math.Min(ay2, by2) - Math.Max(ay1, by1));
        float minH = Math.Max(1e-6f, Math.Min(ay2 - ay1, by2 - by1));
        return inter / minH;
    }

    private static float HorizontalOverlap(float ax1, float ax2, float bx1, float bx2)
        => Math.Min(ax2, bx2) - Math.Max(ax1, bx1);

    private static byte[]? ExtractSmallLumaPatch(
        byte[] bgra, int roiW, int roiH, int stride,
        float x1, float y1, float x2, float y2)
    {
        int ix1 = Math.Clamp((int)x1, 0, roiW - 1);
        int ix2 = Math.Clamp((int)x2, ix1 + 1, roiW);
        int iy1 = Math.Clamp((int)y1, 0, roiH - 1);
        int iy2 = Math.Clamp((int)y2, iy1 + 1, roiH);
        int bw = ix2 - ix1;
        int bh = iy2 - iy1;
        if (bw <= 0 || bh <= 0) return null;

        const int pw = 32;
        const int ph = 8;
        var patch = new byte[pw * ph];
        for (int py = 0; py < ph; py++)
        {
            int sy = iy1 + (py * bh) / ph;
            int rowOff = sy * stride;
            for (int px = 0; px < pw; px++)
            {
                int sx = ix1 + (px * bw) / pw;
                int off = rowOff + (sx << 2);
                // Fast luma approximation from BGRA
                patch[py * pw + px] = (byte)((bgra[off] + (bgra[off + 1] << 1) + bgra[off + 2]) >> 2);
            }
        }
        return patch;
    }

    private static float ComputeMae(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n == 0) return 0f;
        int sum = 0;
        for (int i = 0; i < n; i++)
            sum += Math.Abs(a[i] - b[i]);
        return (float)sum / n;
    }
}
