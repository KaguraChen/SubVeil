package io.github.kagurachen.subveil.service

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.RectF
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Unobtrusive draggable translucent edge pill for one-hand mobile control:
 *  - Hold (>180ms without dragging): Temporary peek under subtitle masks (like holding Alt on desktop)
 *  - Short tap: Toggle pause / resume masking
 *  - Double tap: Re-open SubVeil control panel
 *  - Drag: Reposition vertically/horizontally; auto-snaps cleanly to nearest screen edge
 */
class FloatingControlPill(
    private val context: Context,
    private val windowManager: WindowManager,
    private val onPeekChanged: (Boolean) -> Unit,
    private val onTogglePause: () -> Unit,
    private val onOpenApp: () -> Unit,
) {
    private val mainHandler = Handler(Looper.getMainLooper())
    private val density = context.resources.displayMetrics.density
    private val pillW = (40 * density).roundToInt()
    private val pillH = (40 * density).roundToInt()

    private var pillView: PillView? = null
    private var params: WindowManager.LayoutParams? = null
    private var attached = false

    private var isPaused = false
    private var isPeeking = false

    fun show() {
        if (attached) return
        val dm = context.resources.displayMetrics
        val lp = WindowManager.LayoutParams(
            pillW,
            pillH,
            WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
            PixelFormat.TRANSLUCENT,
        ).apply {
            gravity = Gravity.TOP or Gravity.START
            x = dm.widthPixels - pillW - (8 * density).roundToInt()
            y = (dm.heightPixels * 0.42f).roundToInt()
        }

        val view = PillView(context)
        attachTouchLogic(view, lp)
        try {
            windowManager.addView(view, lp)
            pillView = view
            params = lp
            attached = true
        } catch (_: Throwable) {
            // Permission revoked mid-session
        }
    }

    fun hide() {
        if (!attached) return
        val v = pillView
        pillView = null
        params = null
        attached = false
        if (v != null) {
            try {
                windowManager.removeView(v)
            } catch (_: Throwable) {
            }
        }
    }

    fun updateState(paused: Boolean, peeking: Boolean) {
        isPaused = paused
        isPeeking = peeking
        pillView?.postInvalidate()
    }

    fun clampToScreen() {
        val lp = params ?: return
        val view = pillView ?: return
        val dm = context.resources.displayMetrics
        val margin = (8 * density).roundToInt()
        lp.x = if (lp.x + pillW / 2 < dm.widthPixels / 2) margin else dm.widthPixels - pillW - margin
        lp.y = lp.y.coerceIn((36 * density).roundToInt(), (dm.heightPixels - pillH - 36 * density).roundToInt())
        if (attached) {
            try {
                windowManager.updateViewLayout(view, lp)
            } catch (_: Throwable) {
            }
        }
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun attachTouchLogic(view: PillView, lp: WindowManager.LayoutParams) {
        val touchSlop = 10f * density
        var downRawX = 0f
        var downRawY = 0f
        var startX = 0
        var startY = 0
        var dragging = false
        var peekTriggered = false
        var lastTapTs = 0L

        val peekRunnable = Runnable {
            if (!dragging) {
                peekTriggered = true
                isPeeking = true
                view.invalidate()
                onPeekChanged(true)
            }
        }

        val singleTapRunnable = Runnable {
            onTogglePause()
        }

        view.setOnTouchListener { _, ev ->
            when (ev.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downRawX = ev.rawX
                    downRawY = ev.rawY
                    startX = lp.x
                    startY = lp.y
                    dragging = false
                    peekTriggered = false
                    mainHandler.postDelayed(peekRunnable, 180L)
                    true
                }

                MotionEvent.ACTION_MOVE -> {
                    val dx = ev.rawX - downRawX
                    val dy = ev.rawY - downRawY
                    if (!dragging && !peekTriggered && (abs(dx) > touchSlop || abs(dy) > touchSlop)) {
                        dragging = true
                        mainHandler.removeCallbacks(peekRunnable)
                    }
                    if (dragging) {
                        val dm = context.resources.displayMetrics
                        lp.x = (startX + dx).roundToInt().coerceIn(0, dm.widthPixels - pillW)
                        lp.y = (startY + dy).roundToInt().coerceIn(0, dm.heightPixels - pillH)
                        if (attached) {
                            try {
                                windowManager.updateViewLayout(view, lp)
                            } catch (_: Throwable) {
                            }
                        }
                    }
                    true
                }

                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    mainHandler.removeCallbacks(peekRunnable)
                    if (peekTriggered) {
                        isPeeking = false
                        view.invalidate()
                        onPeekChanged(false)
                    } else if (dragging) {
                        clampToScreen()
                    } else if (ev.actionMasked == MotionEvent.ACTION_UP) {
                        val now = System.currentTimeMillis()
                        if (now - lastTapTs < 280L) {
                            mainHandler.removeCallbacks(singleTapRunnable)
                            lastTapTs = 0L
                            onOpenApp()
                        } else {
                            lastTapTs = now
                            mainHandler.postDelayed(singleTapRunnable, 280L)
                        }
                    }
                    true
                }

                else -> false
            }
        }
    }

    private inner class PillView(context: Context) : View(context) {
        private val bgPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
        private val ringPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.STROKE
            strokeWidth = 1.2f * density
        }
        private val barPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
        private val subBarPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
        private val rect = RectF()

        override fun onDraw(canvas: Canvas) {
            super.onDraw(canvas)
            val cx = width * 0.5f
            val cy = height * 0.5f
            val r = minOf(cx, cy) - 2f * density

            // Subtle translucent dark circular badge
            bgPaint.color = when {
                isPeeking -> Color.argb(210, 44, 36, 20)
                isPaused -> Color.argb(150, 26, 29, 36)
                else -> Color.argb(175, 22, 26, 33)
            }
            ringPaint.color = when {
                isPeeking -> Color.argb(230, 235, 180, 72)
                isPaused -> Color.argb(140, 120, 128, 142)
                else -> Color.argb(190, 45, 184, 166)
            }

            canvas.drawCircle(cx, cy, r, bgPaint)
            canvas.drawCircle(cx, cy, r, ringPaint)

            // Geometric SubVeil bar mark inside pill
            barPaint.color = when {
                isPeeking -> Color.rgb(235, 180, 72)
                isPaused -> Color.rgb(122, 129, 144)
                else -> Color.rgb(45, 184, 166)
            }
            val bw = 16f * density
            val bh = 4.2f * density
            rect.set(cx - bw / 2f, cy - 3.5f * density, cx + bw / 2f, cy - 3.5f * density + bh)
            canvas.drawRoundRect(rect, 2f * density, 2f * density, barPaint)

            subBarPaint.color = Color.argb(180, 148, 156, 170)
            val sw = 11f * density
            val sh = 2.4f * density
            rect.set(cx - sw / 2f, cy + 3.2f * density, cx + sw / 2f, cy + 3.2f * density + sh)
            canvas.drawRoundRect(rect, 1.2f * density, 1.2f * density, subBarPaint)
        }
    }
}
