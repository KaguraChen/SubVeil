package io.github.kagurachen.subveil.service

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Rect
import android.graphics.RectF
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import io.github.kagurachen.subveil.core.AppSettings
import io.github.kagurachen.subveil.core.MaskStyle
import io.github.kagurachen.subveil.core.TrackedMaskBox
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Pool of tight-fitted, per-subtitle floating mask windows (up to 4 simultaneous lines).
 *
 * Why tight-fitted per-box windows WITHOUT FLAG_NOT_TOUCHABLE instead of a fullscreen MATCH_PARENT overlay:
 *  1. Android 12–15 & HyperOS/MIUI clamp or block opaque (alpha > 0.8) TYPE_APPLICATION_OVERLAY windows
 *     when FLAG_NOT_TOUCHABLE is set (anti-tapjacking). Omitting FLAG_NOT_TOUCHABLE on tight subtitle tiles
 *     guarantees TRUE 100% solid opacity with zero forced translucency!
 *  2. 95%+ of the screen has NO overlay window over it, so video player controls (play/pause/seek/volume)
 *     remain 100% responsive.
 *  3. Pressing & holding directly on a subtitle tile lets the user peek underneath immediately.
 */
class MaskOverlayController(
    private val context: Context,
    private val windowManager: WindowManager,
    private val onDirectPeekChanged: (Boolean) -> Unit,
) {
    private val mainHandler = Handler(Looper.getMainLooper())
    private val density = context.resources.displayMetrics.density

    private class TileSlot(
        val view: MaskTileView,
        val lp: WindowManager.LayoutParams,
        var attached: Boolean = false,
        var boundTrackId: Int = -1,
        var lastX: Int = Int.MIN_VALUE,
        var lastY: Int = Int.MIN_VALUE,
        var lastW: Int = -1,
        var lastH: Int = -1,
        var lastFormat: Int = PixelFormat.TRANSLUCENT,
    )

    private val tiles = ArrayList<TileSlot>(MAX_TILES)
    private var probeView: View? = null

    @Volatile private var isHiddenForCapture = false
    @Volatile private var isPeeking = false
    @Volatile private var isPaused = false

    fun initialize() {
        mainHandler.post {
            if (tiles.isNotEmpty()) return@post
            repeat(MAX_TILES) {
                val view = MaskTileView(context, density) { holding ->
                    onDirectPeekChanged(holding)
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    view.isForceDarkAllowed = false
                }
                val lp = createTileLayoutParams(PixelFormat.TRANSLUCENT)
                val slot = TileSlot(view = view, lp = lp)
                try {
                    view.visibility = View.GONE
                    windowManager.addView(view, lp)
                    slot.attached = true
                } catch (_: Throwable) {
                }
                tiles.add(slot)
            }
        }
    }

    private fun createTileLayoutParams(format: Int): WindowManager.LayoutParams {
        return WindowManager.LayoutParams(
            1,
            1,
            WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            // Deliberately NO FLAG_NOT_TOUCHABLE so Android 12–15 / HyperOS never clamps alpha <= 0.8!
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
            format,
        ).apply {
            gravity = Gravity.TOP or Gravity.START
            alpha = 1.0f
            x = -2000
            y = -2000
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }
    }

    /**
     * Temporarily displays a 24dp pure #FF00FF square near bottom-center (away from rounded display corners)
     * to deterministically test whether MediaProjection excludes TYPE_APPLICATION_OVERLAY.
     */
    fun setMagentaProbe(enabled: Boolean, screenW: Int, screenH: Int) {
        mainHandler.post {
            if (enabled) {
                removeProbeInternal()
                val sizePx = (24f * density).roundToInt().coerceAtLeast(24)
                val v = View(context).apply {
                    setBackgroundColor(Color.rgb(255, 0, 255))
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) isForceDarkAllowed = false
                }
                val lp = WindowManager.LayoutParams(
                    sizePx,
                    sizePx,
                    WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                        WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or
                        WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
                    PixelFormat.OPAQUE,
                ).apply {
                    gravity = Gravity.TOP or Gravity.START
                    alpha = 1.0f
                    x = (screenW - sizePx) / 2
                    y = max(0, screenH - (56f * density).roundToInt() - sizePx)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                        layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                    }
                }
                try {
                    windowManager.addView(v, lp)
                    probeView = v
                } catch (_: Throwable) {
                }
            } else {
                removeProbeInternal()
            }
        }
    }

    private fun removeProbeInternal() {
        val pv = probeView
        probeView = null
        if (pv != null) {
            try {
                windowManager.removeView(pv)
            } catch (_: Throwable) {
            }
        }
    }

    private data class PreparedTile(
        val trackId: Int,
        val screenX: Int,
        val screenY: Int,
        val screenW: Int,
        val screenH: Int,
        val conf: Float,
        val blurBitmap: Bitmap?,
    )

    fun updateFrame(
        boxes: List<TrackedMaskBox>,
        roiRgba: ByteArray?,
        roiW: Int,
        roiH: Int,
        rowStride: Int,
        roiOffsetYScreenPx: Float,
        scaleX: Float,
        scaleY: Float,
        settings: AppSettings,
        peeking: Boolean,
        paused: Boolean,
    ) {
        isPeeking = peeking
        isPaused = paused

        val prepared = if (!peeking && !paused && boxes.isNotEmpty()) {
            val list = ArrayList<PreparedTile>(min(boxes.size, MAX_TILES))
            for (i in 0 until min(boxes.size, MAX_TILES)) {
                val b = boxes[i]
                val sx = (b.x1 * scaleX).roundToInt().coerceAtLeast(0)
                val sy = (roiOffsetYScreenPx + b.y1 * scaleY).roundToInt().coerceAtLeast(0)
                val sw = ((b.x2 - b.x1) * scaleX).roundToInt().coerceAtLeast(8)
                val sh = ((b.y2 - b.y1) * scaleY).roundToInt().coerceAtLeast(8)
                val blurBmp = if (settings.maskStyle == MaskStyle.LIVE_BLUR && roiRgba != null && roiW > 0 && roiH > 0) {
                    buildFrostedBitmap(b, roiRgba, roiW, roiH, rowStride, settings.blurRadius)
                } else {
                    null
                }
                list.add(PreparedTile(b.trackId, sx, sy, sw, sh, b.conf, blurBmp))
            }
            list
        } else {
            emptyList()
        }

        mainHandler.post {
            applyPreparedTilesOnMain(prepared, settings)
        }
    }

    private fun applyPreparedTilesOnMain(prepared: List<PreparedTile>, settings: AppSettings) {
        if (tiles.isEmpty()) return

        if (isHiddenForCapture || isPeeking || isPaused || prepared.isEmpty()) {
            for (slot in tiles) {
                hideSlot(slot)
            }
            return
        }

        // Sticky trackId -> TileSlot assignment to avoid window churn
        val usedSlots = BooleanArray(tiles.size)
        val assignedSlot = IntArray(prepared.size) { -1 }

        for (bi in prepared.indices) {
            val tid = prepared[bi].trackId
            for (si in tiles.indices) {
                if (!usedSlots[si] && tiles[si].boundTrackId == tid) {
                    usedSlots[si] = true
                    assignedSlot[bi] = si
                    break
                }
            }
        }
        for (bi in prepared.indices) {
            if (assignedSlot[bi] >= 0) continue
            for (si in tiles.indices) {
                if (!usedSlots[si]) {
                    usedSlots[si] = true
                    assignedSlot[bi] = si
                    break
                }
            }
        }

        // Hide unassigned slots first
        for (si in tiles.indices) {
            if (!usedSlots[si]) {
                hideSlot(tiles[si])
            }
        }

        // Use hardware PixelFormat.OPAQUE when 100% opaque + square corners (or solid opaque) to bypass
        // ALL SurfaceFlinger alpha blending on strict OEM ROMs; use TRANSLUCENT when rounded/semi-transparent.
        val wantOpaqueFormat = settings.maskStyle != MaskStyle.DEBUG_BOX &&
            settings.maskOpacity >= 0.99f &&
            settings.cornerRadiusDp == 0
        val desiredFormat = if (wantOpaqueFormat) PixelFormat.OPAQUE else PixelFormat.TRANSLUCENT

        for (bi in prepared.indices) {
            val si = assignedSlot[bi]
            if (si < 0) continue
            val slot = tiles[si]
            if (!slot.attached) continue

            val p = prepared[bi]
            slot.boundTrackId = p.trackId
            slot.view.updateContent(
                style = settings.maskStyle,
                opacity = settings.maskOpacity,
                cornerRadiusDp = settings.cornerRadiusDp,
                colorHex = settings.maskColorHex,
                conf = p.conf,
                blurBitmap = p.blurBitmap,
            )

            val geomChanged = slot.lastX != p.screenX ||
                slot.lastY != p.screenY ||
                slot.lastW != p.screenW ||
                slot.lastH != p.screenH ||
                slot.lastFormat != desiredFormat ||
                slot.view.visibility != View.VISIBLE

            if (geomChanged) {
                slot.lp.x = p.screenX
                slot.lp.y = p.screenY
                slot.lp.width = p.screenW
                slot.lp.height = p.screenH
                slot.lp.format = desiredFormat
                slot.lp.alpha = 1.0f
                slot.lastX = p.screenX
                slot.lastY = p.screenY
                slot.lastW = p.screenW
                slot.lastH = p.screenH
                slot.lastFormat = desiredFormat
                slot.view.visibility = View.VISIBLE
                try {
                    windowManager.updateViewLayout(slot.view, slot.lp)
                } catch (_: Throwable) {
                }
            }
            slot.view.invalidate()
        }
    }

    private fun hideSlot(slot: TileSlot) {
        if (!slot.attached) return
        slot.boundTrackId = -1
        if (slot.view.visibility != View.GONE) {
            slot.view.visibility = View.GONE
            slot.lp.x = -2000
            slot.lp.y = -2000
            slot.lp.width = 1
            slot.lp.height = 1
            slot.lastX = -2000
            slot.lastY = -2000
            slot.lastW = 1
            slot.lastH = 1
            try {
                windowManager.updateViewLayout(slot.view, slot.lp)
            } catch (_: Throwable) {
            }
        }
    }

    fun setPeekingOrPaused(peeking: Boolean, paused: Boolean) {
        isPeeking = peeking
        isPaused = paused
        if (peeking || paused) {
            mainHandler.post {
                for (slot in tiles) {
                    if (slot.attached && slot.view.visibility == View.VISIBLE) {
                        slot.view.visibility = View.INVISIBLE
                    }
                }
            }
        } else {
            mainHandler.post {
                for (slot in tiles) {
                    if (slot.attached && slot.boundTrackId >= 0) {
                        slot.view.visibility = View.VISIBLE
                    }
                }
            }
        }
    }

    fun setCaptureHidden(hidden: Boolean) {
        isHiddenForCapture = hidden
        mainHandler.post {
            for (slot in tiles) {
                if (!slot.attached) continue
                if (hidden) {
                    if (slot.view.visibility == View.VISIBLE) {
                        slot.view.visibility = View.INVISIBLE
                    }
                } else if (!isPeeking && !isPaused && slot.boundTrackId >= 0) {
                    slot.view.visibility = View.VISIBLE
                }
            }
        }
    }

    fun clearAll() {
        mainHandler.post {
            removeProbeInternal()
            for (slot in tiles) {
                hideSlot(slot)
            }
        }
    }

    fun destroyAll() {
        mainHandler.post {
            removeProbeInternal()
            for (slot in tiles) {
                if (slot.attached) {
                    try {
                        windowManager.removeView(slot.view)
                    } catch (_: Throwable) {
                    }
                    slot.attached = false
                }
            }
            tiles.clear()
        }
    }

    /**
     * Heavy multi-scale 4-pass separable frosted blur so zero character strokes survive,
     * while preserving ambient video color smoothly.
     */
    private fun buildFrostedBitmap(
        box: TrackedMaskBox,
        rgba: ByteArray,
        roiW: Int,
        roiH: Int,
        rowStride: Int,
        blurRadius: Int,
    ): Bitmap? {
        val ix1 = box.x1.roundToInt().coerceIn(0, roiW - 1)
        val iy1 = box.y1.roundToInt().coerceIn(0, roiH - 1)
        val ix2 = box.x2.roundToInt().coerceIn(ix1 + 1, roiW)
        val iy2 = box.y2.roundToInt().coerceIn(iy1 + 1, roiH)
        val bw = ix2 - ix1
        val bh = iy2 - iy1
        if (bw < 4 || bh < 4) return null

        val downsampleX = when {
            blurRadius >= 26 -> 16
            blurRadius >= 18 -> 12
            else -> 8
        }
        val downsampleY = when {
            blurRadius >= 26 -> 14
            blurRadius >= 18 -> 10
            else -> 7
        }
        val sw = max(4, bw / downsampleX)
        val sh = max(2, bh / downsampleY)

        val rBuf = IntArray(sw * sh)
        val gBuf = IntArray(sw * sh)
        val bBuf = IntArray(sw * sh)

        for (sy in 0 until sh) {
            val srcY = iy1 + (sy * bh) / sh
            val rowOff = srcY * rowStride
            val dstRow = sy * sw
            for (sx in 0 until sw) {
                val srcX = ix1 + (sx * bw) / sw
                val off = rowOff + (srcX shl 2)
                if (off + 2 < rgba.size) {
                    rBuf[dstRow + sx] = rgba[off].toInt() and 0xFF
                    gBuf[dstRow + sx] = rgba[off + 1].toInt() and 0xFF
                    bBuf[dstRow + sx] = rgba[off + 2].toInt() and 0xFF
                }
            }
        }

        val tmpR = IntArray(sw * sh)
        val tmpG = IntArray(sw * sh)
        val tmpB = IntArray(sw * sh)
        val kernelR = max(2, blurRadius / 6)

        repeat(4) {
            for (y in 0 until sh) {
                val row = y * sw
                for (x in 0 until sw) {
                    val x0 = max(0, x - kernelR)
                    val x1 = min(sw - 1, x + kernelR)
                    val cnt = x1 - x0 + 1
                    var sr = 0
                    var sg = 0
                    var sb = 0
                    for (k in x0..x1) {
                        sr += rBuf[row + k]
                        sg += gBuf[row + k]
                        sb += bBuf[row + k]
                    }
                    tmpR[row + x] = sr / cnt
                    tmpG[row + x] = sg / cnt
                    tmpB[row + x] = sb / cnt
                }
            }
            for (x in 0 until sw) {
                for (y in 0 until sh) {
                    val y0 = max(0, y - kernelR)
                    val y1 = min(sh - 1, y + kernelR)
                    val cnt = y1 - y0 + 1
                    var sr = 0
                    var sg = 0
                    var sb = 0
                    for (k in y0..y1) {
                        val idx = k * sw + x
                        sr += tmpR[idx]
                        sg += tmpG[idx]
                        sb += tmpB[idx]
                    }
                    val dst = y * sw + x
                    rBuf[dst] = sr / cnt
                    gBuf[dst] = sg / cnt
                    bBuf[dst] = sb / cnt
                }
            }
        }

        val pixels = IntArray(sw * sh)
        val tintWeight = if (blurRadius >= 22) 0.54f else 0.44f
        val sceneWeight = 1f - tintWeight
        for (i in pixels.indices) {
            val r = (rBuf[i] * sceneWeight + 20f * tintWeight).roundToInt().coerceIn(0, 255)
            val g = (gBuf[i] * sceneWeight + 23f * tintWeight).roundToInt().coerceIn(0, 255)
            val b = (bBuf[i] * sceneWeight + 29f * tintWeight).roundToInt().coerceIn(0, 255)
            pixels[i] = Color.argb(255, r, g, b)
        }
        return Bitmap.createBitmap(pixels, sw, sh, Bitmap.Config.ARGB_8888)
    }

    private class MaskTileView(
        context: Context,
        private val density: Float,
        private val onHoldPeekChanged: (Boolean) -> Unit,
    ) : View(context) {

        private var style: MaskStyle = MaskStyle.LIVE_BLUR
        private var opacity: Float = 0.96f
        private var cornerRadiusDp: Int = 8
        private var colorHex: String = "#14161D"
        private var conf: Float = 0f
        private var blurBitmap: Bitmap? = null

        private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
        private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE }
        private val bitmapPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
        private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.rgb(120, 245, 225)
            textSize = 10.5f * density
            isFakeBoldText = true
        }
        private val clipPath = Path()
        private val dstRect = RectF()
        private val srcRect = Rect()
        private var holdingPeek = false

        fun updateContent(
            style: MaskStyle,
            opacity: Float,
            cornerRadiusDp: Int,
            colorHex: String,
            conf: Float,
            blurBitmap: Bitmap?,
        ) {
            this.style = style
            this.opacity = opacity
            this.cornerRadiusDp = cornerRadiusDp
            this.colorHex = colorHex
            this.conf = conf
            this.blurBitmap = blurBitmap
        }

        @SuppressLint("ClickableViewAccessibility")
        override fun onTouchEvent(event: MotionEvent): Boolean {
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    holdingPeek = true
                    onHoldPeekChanged(true)
                    return true
                }

                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    if (holdingPeek) {
                        holdingPeek = false
                        onHoldPeekChanged(false)
                    }
                    return true
                }
            }
            return super.onTouchEvent(event)
        }

        override fun onDraw(canvas: Canvas) {
            super.onDraw(canvas)
            val w = width.toFloat()
            val h = height.toFloat()
            if (w <= 1f || h <= 1f) return

            dstRect.set(0f, 0f, w, h)
            val r = min(cornerRadiusDp * density, min(w, h) * 0.5f)
            val opacityAlpha = (opacity.coerceIn(0.45f, 1.0f) * 255f).roundToInt()

            when (style) {
                MaskStyle.LIVE_BLUR -> {
                    val bmp = blurBitmap
                    if (bmp != null && !bmp.isRecycled) {
                        bitmapPaint.alpha = opacityAlpha
                        clipPath.reset()
                        clipPath.addRoundRect(dstRect, r, r, Path.Direction.CW)
                        canvas.save()
                        canvas.clipPath(clipPath)
                        srcRect.set(0, 0, bmp.width, bmp.height)
                        canvas.drawBitmap(bmp, srcRect, dstRect, bitmapPaint)
                        canvas.restore()
                    } else {
                        fillPaint.color = Color.argb(opacityAlpha, 22, 25, 32)
                        canvas.drawRoundRect(dstRect, r, r, fillPaint)
                    }
                    strokePaint.color = Color.argb(56, 255, 255, 255)
                    strokePaint.strokeWidth = 1f * density
                    canvas.drawRoundRect(dstRect, r, r, strokePaint)
                }

                MaskStyle.SOLID_DARK -> {
                    val base = parseColorSafe(colorHex)
                    fillPaint.color = Color.argb(
                        opacityAlpha,
                        Color.red(base),
                        Color.green(base),
                        Color.blue(base),
                    )
                    canvas.drawRoundRect(dstRect, r, r, fillPaint)
                    strokePaint.color = Color.argb(45, 255, 255, 255)
                    strokePaint.strokeWidth = 1f * density
                    canvas.drawRoundRect(dstRect, r, r, strokePaint)
                }

                MaskStyle.DEBUG_BOX -> {
                    fillPaint.color = Color.argb(62, 45, 184, 166)
                    strokePaint.color = Color.argb(235, 58, 224, 200)
                    strokePaint.strokeWidth = 2f * density
                    canvas.drawRoundRect(dstRect, r, r, fillPaint)
                    canvas.drawRoundRect(dstRect, r, r, strokePaint)
                    canvas.drawText("ZH %.2f".format(conf), 4f * density, min(h - 3f * density, textPaint.textSize + 2f * density), textPaint)
                }
            }
        }

        private fun parseColorSafe(hex: String): Int = try {
            Color.parseColor(hex)
        } catch (_: Throwable) {
            Color.rgb(20, 22, 29)
        }
    }

    companion object {
        private const val MAX_TILES = 4
    }
}
