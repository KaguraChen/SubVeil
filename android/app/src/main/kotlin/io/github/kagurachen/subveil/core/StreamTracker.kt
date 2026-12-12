package io.github.kagurachen.subveil.core

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

data class TrackerOptions(
    var confMin: Float = 0.35f,
    var confInstant: Float = 0.68f,
    var confOther: Float = 0.35f,
    var confirmHits: Int = 2,
    var maxMissSteps: Int = 1,
    var pixelMaeDropThresh: Float = 16.0f,
    var foreignHoldSteps: Int = 1,
    var minBoxW: Float = 14f,
    var minBoxH: Float = 12f,
    var maxBoxHRatio: Float = 0.45f,
    var minCyRoiRatio: Float = 0.14f,
    var emaAlphaY: Float = 0.30f,
    var emaAlphaXSteady: Float = 0.35f,
    var emaAlphaXExpand: Float = 0.95f,
    var emaAlphaXShrink: Float = 0.85f,
    var shrinkResetRatio: Float = 0.72f,
    var deadbandPx: Float = 3.0f,
    var growthVelThresh: Float = 25.0f,
    var lookaheadSec: Float = 0.08f,
    var maxLookaheadPx: Float = 30.0f,
    var padX: Float = 5.0f,
    var padY: Float = 2.0f,
    var foreignMarginPx: Float = 3.0f,
    var protectForeignSubtitles: Boolean = true,
    var progressiveLookahead: Boolean = true,
)

data class TrackedMaskBox(
    val trackId: Int,
    val x1: Float,
    val y1: Float,
    val x2: Float,
    val y2: Float,
    val conf: Float,
    val coasted: Boolean,
) {
    val width: Float get() = max(0f, x2 - x1)
    val height: Float get() = max(0f, y2 - y1)
}

/**
 * Strictly causal streaming subtitle tracker (1:1 port of SubVeil desktop/training tracker).
 * Operates in ROI-local coordinates [0..roiW, 0..roiH]:
 *  1. Two-tier hysteresis suppresses 1-frame background glitches without slowing real subtitles.
 *  2. Luma-patch MAE scene-cut guard holds across 1-step misses while dropping immediately on cuts.
 *  3. Asymmetric horizontal EMA + rightward velocity lookahead follows progressive subtitles smoothly.
 *  4. Strict vertical clipping against tracked `other_sub` protects Japanese/English subtitles.
 */
class StreamTracker(val options: TrackerOptions = TrackerOptions()) {

    private class TrackBox(
        val id: Int,
        var x1: Float,
        var y1: Float,
        var x2: Float,
        var y2: Float,
        var conf: Float,
        var lastTs: Double,
        var hits: Int = 1,
        var misses: Int = 0,
        var confirmed: Boolean = false,
        var vx1: Float = 0f,
        var vx2: Float = 0f,
        var lumaPatch: ByteArray? = null,
    ) {
        val w: Float get() = max(0f, x2 - x1)
        val h: Float get() = max(0f, y2 - y1)
        val cx: Float get() = 0.5f * (x1 + x2)
        val cy: Float get() = 0.5f * (y1 + y2)
    }

    private class ForeignBox(
        var x1: Float,
        var y1: Float,
        var x2: Float,
        var y2: Float,
        var conf: Float,
        var misses: Int = 0,
    ) {
        val cy: Float get() = 0.5f * (y1 + y2)
    }

    private val zhTracks = ArrayList<TrackBox>(8)
    private val foreignBoxes = ArrayList<ForeignBox>(8)
    private var nextId = 1
    private var roiW = 1
    private var roiH = 1
    private var lastUpdateTs = 0.0

    private var zhBandY: Float? = null
    private var zhBandH = 36f
    private var zhBandCount = 0
    private var otherBandY: Float? = null
    private var otherBandCount = 0

    fun reset(newRoiW: Int, newRoiH: Int) {
        roiW = max(1, newRoiW)
        roiH = max(1, newRoiH)
        zhTracks.clear()
        foreignBoxes.clear()
        zhBandY = null
        zhBandH = 36f
        zhBandCount = 0
        otherBandY = null
        otherBandCount = 0
        lastUpdateTs = 0.0
    }

    fun update(
        detections: List<Detection>,
        roiRgba: ByteArray,
        w: Int,
        h: Int,
        rowStride: Int,
        tsSec: Double,
    ): List<TrackedMaskBox> {
        if (w != roiW || h != roiH) reset(w, h)
        lastUpdateTs = tsSec

        val rawZh = detections.filter { it.classId == Detection.CLS_ZH_SUB }
        val rawOther = detections.filter { it.classId == Detection.CLS_OTHER_SUB }

        updateForeignBoxes(rawOther)

        val validZh = ArrayList<Detection>(rawZh.size)
        for (d in rawZh) {
            if (d.conf < options.confMin) continue
            if (!isGeometricallyValid(d)) continue
            if (isBilingualForeignBandConflict(d)) continue
            validZh.add(d)
        }

        // Greedy best-pair association
        data class MatchPair(val score: Float, val ti: Int, val di: Int)
        val pairs = ArrayList<MatchPair>(zhTracks.size * validZh.size)
        for (ti in zhTracks.indices) {
            for (di in validZh.indices) {
                val sc = matchScore(zhTracks[ti], validZh[di])
                if (sc > 0f) pairs.add(MatchPair(sc, ti, di))
            }
        }
        pairs.sortByDescending { it.score }

        val matchedT = BooleanArray(zhTracks.size)
        val matchedD = BooleanArray(validZh.size)
        for (p in pairs) {
            if (matchedT[p.ti] || matchedD[p.di]) continue
            matchedT[p.ti] = true
            matchedD[p.di] = true
            updateMatchedTrack(zhTracks[p.ti], validZh[p.di], roiRgba, rowStride, tsSec)
        }

        // Handle unmatched tracks (anti-flicker coasting guarded by pixel MAE)
        val survivors = ArrayList<TrackBox>(zhTracks.size + validZh.size)
        for (ti in zhTracks.indices) {
            val trk = zhTracks[ti]
            if (matchedT[ti]) {
                survivors.add(trk)
                continue
            }
            if (!trk.confirmed) continue

            trk.misses++
            if (trk.misses > options.maxMissSteps) continue

            val curPatch = sampleLumaPatch(roiRgba, rowStride, trk.x1, trk.y1, trk.x2, trk.y2)
            if (trk.lumaPatch != null && curPatch != null) {
                val mae = computeMae(trk.lumaPatch!!, curPatch)
                if (mae >= options.pixelMaeDropThresh) continue
            }

            trk.vx1 = 0f
            trk.vx2 = 0f
            survivors.add(trk)
        }

        // Spawn tracks for unmatched detections
        for (di in validZh.indices) {
            if (matchedD[di]) continue
            val det = validZh[di]
            val inBand = isInZhBand(det)
            val instant = det.conf >= options.confInstant && inBand
            val trk = TrackBox(
                id = nextId++,
                x1 = det.x1,
                y1 = det.y1,
                x2 = det.x2,
                y2 = det.y2,
                conf = det.conf,
                lastTs = tsSec,
                hits = 1,
                misses = 0,
                confirmed = instant,
                lumaPatch = sampleLumaPatch(roiRgba, rowStride, det.x1, det.y1, det.x2, det.y2),
            )
            if (instant) updateZhBand(det)
            survivors.add(trk)
        }

        zhTracks.clear()
        zhTracks.addAll(survivors)
        return getBoxes(tsSec)
    }

    fun getBoxes(nowSec: Double): List<TrackedMaskBox> {
        val dt = (nowSec - lastUpdateTs).coerceIn(0.0, 0.25).toFloat()
        val out = ArrayList<TrackedMaskBox>(zhTracks.size)

        for (trk in zhTracks) {
            if (!trk.confirmed) continue
            var x1 = trk.x1
            var y1 = trk.y1
            var x2 = trk.x2
            var y2 = trk.y2

            if (options.progressiveLookahead && trk.misses == 0) {
                val horizon = dt + options.lookaheadSec
                if (trk.vx2 > options.growthVelThresh) {
                    x2 += min(options.maxLookaheadPx, trk.vx2 * horizon)
                }
                if (trk.vx1 < -options.growthVelThresh) {
                    x1 -= min(options.maxLookaheadPx, abs(trk.vx1) * horizon)
                }
            }

            x1 = max(0f, x1 - options.padX)
            x2 = min(roiW.toFloat(), x2 + options.padX)
            y1 = max(0f, y1 - options.padY)
            y2 = min(roiH.toFloat(), y2 + options.padY)

            if (options.protectForeignSubtitles) {
                val clipped = clipAgainstForeign(x1, y1, x2, y2) ?: continue
                x1 = clipped[0]
                y1 = clipped[1]
                x2 = clipped[2]
                y2 = clipped[3]
            }

            if (x2 - x1 >= 10f && y2 - y1 >= 10f) {
                out.add(TrackedMaskBox(trk.id, x1, y1, x2, y2, trk.conf, trk.misses > 0))
            }
        }
        return out
    }

    private fun isGeometricallyValid(d: Detection): Boolean {
        if (d.width < options.minBoxW || d.height < options.minBoxH) return false
        if (d.height > roiH * options.maxBoxHRatio) return false
        val cyRatio = d.cy / roiH
        return cyRatio >= options.minCyRoiRatio
    }

    private fun isInZhBand(d: Detection): Boolean {
        val bandY = zhBandY
        if (bandY == null || zhBandCount < 3) {
            return (d.cy / roiH) >= 0.25f
        }
        return abs(d.cy - bandY) <= max(2.6f * zhBandH, 95f)
    }

    private fun isBilingualForeignBandConflict(d: Detection): Boolean {
        val zY = zhBandY ?: return false
        val oY = otherBandY ?: return false
        if (zhBandCount < 5 || otherBandCount < 5) return false
        val sep = abs(zY - oY)
        if (sep < 22f) return false
        val distOther = abs(d.cy - oY)
        val distZh = abs(d.cy - zY)
        return d.conf < 0.62f && distOther < 0.35f * sep && distZh > 0.65f * sep
    }

    private fun updateZhBand(d: Detection) {
        val cur = zhBandY
        if (cur == null) {
            zhBandY = d.cy
            zhBandH = d.height
        } else {
            zhBandY = 0.90f * cur + 0.10f * d.cy
            zhBandH = 0.90f * zhBandH + 0.10f * d.height
        }
        zhBandCount++
    }

    private fun updateForeignBoxes(rawOther: List<Detection>) {
        val next = ArrayList<ForeignBox>(rawOther.size + foreignBoxes.size)
        val matchedPrev = BooleanArray(foreignBoxes.size)

        for (d in rawOther) {
            if (d.conf < options.confOther || !isGeometricallyValid(d)) continue
            otherBandY = if (otherBandY == null) d.cy else 0.90f * otherBandY!! + 0.10f * d.cy
            otherBandCount++

            var bestIdx = -1
            var bestScore = 0f
            for (i in foreignBoxes.indices) {
                if (matchedPrev[i]) continue
                val fb = foreignBoxes[i]
                val vOvl = verticalOverlapRatio(fb.y1, fb.y2, d.y1, d.y2)
                if (vOvl > 0.35f && vOvl > bestScore) {
                    bestScore = vOvl
                    bestIdx = i
                }
            }

            if (bestIdx >= 0) {
                matchedPrev[bestIdx] = true
                val fb = foreignBoxes[bestIdx]
                next.add(
                    ForeignBox(
                        x1 = 0.4f * fb.x1 + 0.6f * d.x1,
                        y1 = 0.4f * fb.y1 + 0.6f * d.y1,
                        x2 = 0.4f * fb.x2 + 0.6f * d.x2,
                        y2 = 0.4f * fb.y2 + 0.6f * d.y2,
                        conf = d.conf,
                        misses = 0,
                    )
                )
            } else {
                next.add(ForeignBox(d.x1, d.y1, d.x2, d.y2, d.conf, 0))
            }
        }

        for (i in foreignBoxes.indices) {
            if (matchedPrev[i]) continue
            val fb = foreignBoxes[i]
            if (fb.misses < options.foreignHoldSteps) {
                fb.misses++
                next.add(fb)
            }
        }

        foreignBoxes.clear()
        foreignBoxes.addAll(next)
    }

    private fun matchScore(trk: TrackBox, det: Detection): Float {
        val vOvl = verticalOverlapRatio(trk.y1, trk.y2, det.y1, det.y2)
        val rowDist = abs(trk.cy - det.cy) / max(1f, min(trk.h, det.height))
        if (vOvl < 0.25f && rowDist > 0.65f) return -1f

        val iou = boxIou(trk.x1, trk.y1, trk.x2, trk.y2, det.x1, det.y1, det.x2, det.y2)
        val hInter = max(0f, min(trk.x2, det.x2) - max(trk.x1, det.x1))
        val hOvl = hInter / max(1f, min(trk.w, det.width))
        val leftDiff = abs(trk.x1 - det.x1)
        val rightDiff = abs(trk.x2 - det.x2)
        val centerDiff = abs(trk.cx - det.cx)
        val anchorMatch = leftDiff < 55f || rightDiff < 55f || centerDiff < 120f

        if (iou >= 0.15f) return 2.0f + iou + 0.5f * vOvl
        if (vOvl >= 0.40f && (hOvl >= 0.20f || anchorMatch)) {
            return 1.0f + 0.5f * vOvl + 0.5f * hOvl + (if (anchorMatch) 0.2f else 0f)
        }
        return -1f
    }

    private fun updateMatchedTrack(
        trk: TrackBox,
        det: Detection,
        roiRgba: ByteArray,
        rowStride: Int,
        tsSec: Double,
    ) {
        val dt = max(0.05, tsSec - trk.lastTs).toFloat()
        val dx2 = det.x2 - trk.x2
        val dx1 = det.x1 - trk.x1

        if (dx2 > options.deadbandPx && det.width >= trk.w * 0.95f) {
            val instVx2 = dx2 / dt
            trk.vx2 = if (trk.vx2 > 0f) 0.6f * instVx2 + 0.4f * trk.vx2 else instVx2
        } else {
            trk.vx2 *= 0.25f
        }

        if (dx1 < -options.deadbandPx && det.width >= trk.w * 0.95f) {
            val instVx1 = dx1 / dt
            trk.vx1 = if (trk.vx1 < 0f) 0.6f * instVx1 + 0.4f * trk.vx1 else instVx1
        } else {
            trk.vx1 *= 0.25f
        }

        val isNewShorter = det.width < trk.w * options.shrinkResetRatio

        trk.x1 = when {
            det.x1 < trk.x1 - options.deadbandPx ->
                (1f - options.emaAlphaXExpand) * trk.x1 + options.emaAlphaXExpand * det.x1
            det.x1 > trk.x1 + options.deadbandPx -> {
                val a = if (isNewShorter) options.emaAlphaXShrink else options.emaAlphaXSteady
                (1f - a) * trk.x1 + a * det.x1
            }
            else -> trk.x1
        }

        trk.x2 = when {
            det.x2 > trk.x2 + options.deadbandPx ->
                (1f - options.emaAlphaXExpand) * trk.x2 + options.emaAlphaXExpand * det.x2
            det.x2 < trk.x2 - options.deadbandPx -> {
                val a = if (isNewShorter) options.emaAlphaXShrink else options.emaAlphaXSteady
                (1f - a) * trk.x2 + a * det.x2
            }
            else -> trk.x2
        }

        if (abs(det.y1 - trk.y1) > options.deadbandPx) {
            trk.y1 = (1f - options.emaAlphaY) * trk.y1 + options.emaAlphaY * det.y1
        }
        if (abs(det.y2 - trk.y2) > options.deadbandPx) {
            trk.y2 = (1f - options.emaAlphaY) * trk.y2 + options.emaAlphaY * det.y2
        }

        trk.conf = 0.5f * trk.conf + 0.5f * det.conf
        trk.hits++
        trk.misses = 0
        trk.lastTs = tsSec
        if (!trk.confirmed && trk.hits >= options.confirmHits) trk.confirmed = true
        if (trk.confirmed) updateZhBand(det)
        trk.lumaPatch = sampleLumaPatch(roiRgba, rowStride, trk.x1, trk.y1, trk.x2, trk.y2)
    }

    private fun clipAgainstForeign(x1In: Float, y1In: Float, x2In: Float, y2In: Float): FloatArray? {
        var x1 = x1In
        var y1 = y1In
        var x2 = x2In
        var y2 = y2In
        val zhCy = 0.5f * (y1 + y2)
        val margin = options.foreignMarginPx

        for (fb in foreignBoxes) {
            val hInter = min(x2, fb.x2) - max(x1, fb.x1)
            if (hInter <= 0f) continue
            val vInter = min(y2, fb.y2) - max(y1, fb.y1)
            if (vInter <= -margin) continue

            val fCy = fb.cy
            val minH = max(1f, min(y2 - y1, fb.y2 - fb.y1))
            if (vInter / minH > 0.65f && abs(zhCy - fCy) < 0.35f * minH) {
                return null
            }

            if (zhCy < fCy) {
                y2 = min(y2, fb.y1 - margin)
            } else {
                y1 = max(y1, fb.y2 + margin)
            }
        }

        if (y2 - y1 < 10f || x2 - x1 < 10f) return null
        return floatArrayOf(x1, y1, x2, y2)
    }

    private fun sampleLumaPatch(
        rgba: ByteArray,
        rowStride: Int,
        x1: Float,
        y1: Float,
        x2: Float,
        y2: Float,
    ): ByteArray? {
        val ix1 = x1.roundToInt().coerceIn(0, roiW - 1)
        val iy1 = y1.roundToInt().coerceIn(0, roiH - 1)
        val ix2 = x2.roundToInt().coerceIn(ix1 + 1, roiW)
        val iy2 = y2.roundToInt().coerceIn(iy1 + 1, roiH)
        val bw = ix2 - ix1
        val bh = iy2 - iy1
        if (bw < 2 || bh < 2) return null

        val gw = 64
        val gh = 16
        val patch = ByteArray(gw * gh)
        for (py in 0 until gh) {
            val sy = iy1 + (py * bh) / gh
            val rowOff = sy * rowStride
            val dstRow = py * gw
            for (px in 0 until gw) {
                val sx = ix1 + (px * bw) / gw
                val off = rowOff + (sx shl 2)
                if (off + 2 >= rgba.size) continue
                val r = rgba[off].toInt() and 0xFF
                val g = rgba[off + 1].toInt() and 0xFF
                val b = rgba[off + 2].toInt() and 0xFF
                patch[dstRow + px] = ((77 * r + 150 * g + 29 * b) shr 8).toByte()
            }
        }
        return patch
    }

    private fun computeMae(a: ByteArray, b: ByteArray): Float {
        val n = min(a.size, b.size)
        if (n == 0) return 0f
        var sum = 0L
        for (i in 0 until n) {
            sum += abs((a[i].toInt() and 0xFF) - (b[i].toInt() and 0xFF))
        }
        return sum.toFloat() / n
    }

    private fun verticalOverlapRatio(ay1: Float, ay2: Float, by1: Float, by2: Float): Float {
        val inter = max(0f, min(ay2, by2) - max(ay1, by1))
        val minH = max(1e-6f, min(ay2 - ay1, by2 - by1))
        return inter / minH
    }

    private fun boxIou(
        ax1: Float, ay1: Float, ax2: Float, ay2: Float,
        bx1: Float, by1: Float, bx2: Float, by2: Float,
    ): Float {
        val inter = max(0f, min(ax2, bx2) - max(ax1, bx1)) * max(0f, min(ay2, by2) - max(ay1, by1))
        if (inter <= 0f) return 0f
        val areaA = max(0f, ax2 - ax1) * max(0f, ay2 - ay1)
        val areaB = max(0f, bx2 - bx1) * max(0f, by2 - by1)
        return inter / (areaA + areaB - inter + 1e-6f)
    }
}
