package io.github.kagurachen.subveil.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.content.res.Configuration
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.util.DisplayMetrics
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import androidx.core.app.NotificationCompat
import io.github.kagurachen.subveil.MainActivity
import io.github.kagurachen.subveil.R
import io.github.kagurachen.subveil.core.AppSettings
import io.github.kagurachen.subveil.core.Detection
import io.github.kagurachen.subveil.core.StreamTracker
import io.github.kagurachen.subveil.core.SubVeilStore
import io.github.kagurachen.subveil.core.SubtitleDetector
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Core foreground service driving:
 *  1. MediaProjection + VirtualDisplay + ImageReader screen capture (scaled <= 1280px for high speed).
 *  2. Automatic orientation/resolution tracking (portrait <-> fullscreen landscape seamless rebuild).
 *  3. Automatic dual-mode anti-self-occlusion:
 *     - Android 14+ Single-App capture: SurfaceFlinger excludes TYPE_APPLICATION_OVERLAY automatically -> zero flicker.
 *     - Android 8-13 / Entire-Screen capture: Smart brief clean-frame probe paced smoothly with scene-change trigger.
 *  4. ONNX Runtime YOLO11n detection + StreamTracker + Hardware-accelerated MaskOverlayView + FloatingControlPill.
 */
class MaskingForegroundService : Service() {

    private val crashHandler = CoroutineExceptionHandler { _, t ->
        SubVeilStore.updateRuntime {
            it.copy(lastError = "运行异常：${t.javaClass.simpleName}: ${t.message}")
        }
        mainHandler.post { stopMaskingAndSelf() }
    }
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Default + crashHandler)
    private val mainHandler = Handler(Looper.getMainLooper())

    private lateinit var windowManager: WindowManager
    private lateinit var displayManager: DisplayManager
    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private var captureThread: HandlerThread? = null
    private var captureHandler: Handler? = null

    private var overlayController: MaskOverlayController? = null
    private var floatingPill: FloatingControlPill? = null

    private val detectorLock = Any()
    private val surfaceLock = Any()
    private var detector: SubtitleDetector? = null
    private var loadedModelPath: String = ""
    private var loadedHwAccel: Boolean = true

    private val tracker = StreamTracker()
    private var workerJob: Job? = null
    private var settingsJob: Job? = null

    @Volatile private var isRunning = false
    @Volatile private var isPaused = false
    @Volatile private var isPeeking = false

    // Physical screen metrics & scaled virtual display metrics
    @Volatile private var screenW = 1080
    @Volatile private var screenH = 2400
    @Volatile private var screenDensity = 420
    @Volatile private var capW = 720
    @Volatile private var capH = 1600
    @Volatile private var surfaceW = 0
    @Volatile private var surfaceH = 0
    @Volatile private var needSurfaceRebuild = false

    // Auto-detected overlay exclusion state: null = not yet probed, true = OS excludes overlay (zero flicker)
    @Volatile private var overlayExcludedFromCapture: Boolean? = null

    private val projectionCallback = object : MediaProjection.Callback() {
        override fun onStop() {
            mainHandler.post { stopMaskingAndSelf() }
        }

        override fun onCapturedContentResize(width: Int, height: Int) {
            // Triggered on Android 14+ single-app capture when app starts or rotates
            if (width > 0 && height > 0) {
                val prevW = screenW
                val prevH = screenH
                updateScreenMetrics()
                if (screenW != prevW || screenH != prevH || surfaceW != capW || surfaceH != capH) {
                    needSurfaceRebuild = true
                }
            }
        }
    }

    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) {}
        override fun onDisplayRemoved(displayId: Int) {}
        override fun onDisplayChanged(displayId: Int) {
            checkDisplayMetricsChanged()
        }
    }

    override fun onCreate() {
        super.onCreate()
        SubVeilStore.init(this)
        windowManager = getSystemService(Context.WINDOW_SERVICE) as WindowManager
        displayManager = getSystemService(Context.DISPLAY_SERVICE) as DisplayManager
        createNotificationChannel()
        displayManager.registerDisplayListener(displayListener, mainHandler)
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        checkDisplayMetricsChanged()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_START -> {
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val resultData: Intent? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }
                if (resultData == null) {
                    stopMaskingAndSelf()
                    return START_NOT_STICKY
                }
                startMasking(resultCode, resultData)
            }

            ACTION_TOGGLE_PAUSE -> {
                if (isRunning) setPaused(!isPaused)
            }

            ACTION_STOP -> {
                stopMaskingAndSelf()
            }
        }
        return START_NOT_STICKY
    }

    private fun startMasking(resultCode: Int, resultData: Intent) {
        if (isRunning) stopPipelineOnly()

        if (!Settings.canDrawOverlays(this)) {
            SubVeilStore.updateRuntime { it.copy(lastError = "缺少悬浮窗权限，请先在设置中授权") }
            stopSelf()
            return
        }

        // Must enter foreground with FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION before getMediaProjection()
        val notif = buildNotification(paused = false, statusLine = "正在加载字幕检测模型...")
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
            } else {
                startForeground(NOTIF_ID, notif)
            }
        } catch (t: Throwable) {
            SubVeilStore.updateRuntime { it.copy(lastError = "前台服务启动受限：${t.javaClass.simpleName}: ${t.message}") }
            stopSelf()
            return
        }

        val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val mp = try {
            mpm.getMediaProjection(resultCode, resultData)
        } catch (t: Throwable) {
            SubVeilStore.updateRuntime { it.copy(lastError = "无法启动屏幕捕获：${t.message}") }
            stopMaskingAndSelf()
            return
        }
        if (mp == null) {
            SubVeilStore.updateRuntime { it.copy(lastError = "屏幕捕获授权已失效，请重新启动") }
            stopMaskingAndSelf()
            return
        }

        mediaProjection = mp
        mp.registerCallback(projectionCallback, mainHandler)

        isRunning = true
        isPaused = false
        isPeeking = false
        overlayExcludedFromCapture = if (Build.VERSION.SDK_INT < Build.VERSION_CODES.UPSIDE_DOWN_CAKE) false else null

        updateScreenMetrics()

        // Create the single VirtualDisplay IMMEDIATELY while the MediaProjection token is fresh
        // (before ONNX model loading), since Android 14+ forbids calling createVirtualDisplay() twice
        // or after a token timeout.
        val thread = HandlerThread("SubVeilCapture").apply { start() }
        captureThread = thread
        captureHandler = Handler(thread.looper)
        if (!ensureOrResizeCaptureSurface()) {
            stopMaskingAndSelf()
            return
        }

        setupOverlayWindow()
        setupFloatingPillIfNeeded(SubVeilStore.settings.value)

        SubVeilStore.updateRuntime {
            it.copy(
                isRunning = true,
                isPaused = false,
                isPeeking = false,
                isLoadingModel = true,
                lastError = "",
                captureModeLabel = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) "自动检测模式" else "全屏兼容",
            )
        }
        SubVeilTileService.requestTileSync(this)

        // Observe live setting changes (floating pill visibility, hw accel, model change, tracker options)
        settingsJob?.cancel()
        settingsJob = serviceScope.launch {
            SubVeilStore.settings.collectLatest { s ->
                syncTrackerOptions(s)
                mainHandler.post { setupFloatingPillIfNeeded(s) }
                if (isRunning && (s.useHardwareAccel != loadedHwAccel || s.customModelPath != loadedModelPath)) {
                    reloadDetector(s)
                }
            }
        }

        workerJob = serviceScope.launch {
            try {
                runCaptureAndDetectLoop()
            } catch (t: Throwable) {
                SubVeilStore.updateRuntime {
                    it.copy(lastError = "捕获循环异常：${t.javaClass.simpleName}: ${t.message}")
                }
                mainHandler.post { stopMaskingAndSelf() }
            }
        }
    }

    private fun setupOverlayWindow() {
        removeOverlayWindow()
        val ctrl = MaskOverlayController(
            context = this,
            windowManager = windowManager,
            onDirectPeekChanged = { peeking ->
                isPeeking = peeking
                overlayController?.setPeekingOrPaused(peeking, isPaused)
                floatingPill?.updateState(isPaused, peeking)
                SubVeilStore.updateRuntime { it.copy(isPeeking = peeking) }
            },
        )
        ctrl.initialize()
        overlayController = ctrl
    }

    private fun removeOverlayWindow() {
        val c = overlayController
        overlayController = null
        c?.destroyAll()
    }

    private fun setupFloatingPillIfNeeded(settings: AppSettings) {
        if (!isRunning) {
            floatingPill?.hide()
            return
        }
        if (settings.showFloatingPill) {
            if (floatingPill == null) {
                floatingPill = FloatingControlPill(
                    context = this,
                    windowManager = windowManager,
                    onPeekChanged = { peeking ->
                        isPeeking = peeking
                        overlayController?.setPeekingOrPaused(peeking, isPaused)
                        SubVeilStore.updateRuntime { it.copy(isPeeking = peeking) }
                    },
                    onTogglePause = { setPaused(!isPaused) },
                    onOpenApp = {
                        val openIntent = Intent(this, MainActivity::class.java).apply {
                            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                        }
                        startActivity(openIntent)
                    },
                )
            }
            floatingPill?.show()
            floatingPill?.updateState(isPaused, isPeeking)
        } else {
            floatingPill?.hide()
        }
    }

    private fun setPaused(paused: Boolean) {
        isPaused = paused
        overlayController?.setPeekingOrPaused(isPeeking, paused)
        floatingPill?.updateState(paused, isPeeking)
        SubVeilStore.updateRuntime { it.copy(isPaused = paused) }
        updateNotification()
        SubVeilTileService.requestTileSync(this)
    }

    private fun syncTrackerOptions(s: AppSettings) {
        tracker.options.confMin = s.confidenceThreshold
        tracker.options.protectForeignSubtitles = s.protectForeignSubtitles
        tracker.options.progressiveLookahead = s.progressiveLookahead
    }

    private fun reloadDetector(settings: AppSettings) {
        SubVeilStore.updateRuntime { it.copy(isLoadingModel = true) }
        synchronized(detectorLock) {
            detector?.close()
            detector = null
            try {
                val det = SubtitleDetector(
                    context = this,
                    customModelPath = settings.customModelPath,
                    useHardwareAccel = settings.useHardwareAccel,
                )
                detector = det
                loadedModelPath = settings.customModelPath
                loadedHwAccel = settings.useHardwareAccel
                SubVeilStore.updateRuntime {
                    it.copy(
                        isLoadingModel = false,
                        providerLabel = det.providerLabel,
                        lastError = "",
                    )
                }
            } catch (t: Throwable) {
                SubVeilStore.updateRuntime {
                    it.copy(
                        isLoadingModel = false,
                        lastError = "模型加载失败：${t.message}",
                    )
                }
            }
        }
        updateNotification()
    }

    private fun runCaptureAndDetectLoop() {
        val initSettings = SubVeilStore.settings.value
        syncTrackerOptions(initSettings)
        reloadDetector(initSettings)
        if (detector == null) {
            mainHandler.post { stopMaskingAndSelf() }
            return
        }

        var roiBuf = ByteArray(0)
        var lastRowStride = 0
        var lastBoxes: List<io.github.kagurachen.subveil.core.TrackedMaskBox> = emptyList()
        var lastRenderSettings: AppSettings = initSettings
        var prevOutsideLuma: ByteArray? = null
        var avgMs = 0.0
        var lastLegacyProbeMs = 0L
        var hadActiveMasks = false
        val startNano = SystemClock.elapsedRealtimeNanos()

        // Deterministic 1-frame Magenta Corner Probe on Android 14+ BEFORE masking starts:
        // Immune to video motion and independent of LiveBlur / SolidDark / DebugBox!
        if (overlayExcludedFromCapture == null) {
            sleepQuietly(300)
            probeOverlayExclusionWithMagentaDot()
        }

        while (isRunning) {
            val loopStartMs = SystemClock.elapsedRealtime()
            val s = SubVeilStore.settings.value
            val targetFps = s.detectFps.coerceIn(1, 60)
            val frameBudgetMs = (1000.0 / targetFps).roundToInt().toLong()

            if (needSurfaceRebuild) {
                needSurfaceRebuild = false
                updateScreenMetrics()
                if (ensureOrResizeCaptureSurface()) {
                    tracker.reset(1, 1)
                    prevOutsideLuma = null
                    hadActiveMasks = false
                    lastBoxes = emptyList()
                    overlayController?.clearAll()
                    mainHandler.post { floatingPill?.clampToScreen() }
                }
                sleepQuietly(100)
                continue
            }

            if (isPaused || isPeeking) {
                sleepQuietly(80)
                continue
            }

            val bottomRatio = (s.roiBottomPercent / 100.0).coerceIn(0.20, 0.45)
            val curCapW = capW
            val curCapH = capH
            val roiH = max(64, (curCapH * bottomRatio).roundToInt())
            val roiY = max(0, curCapH - roiH)
            val scaleX = screenW.toFloat() / curCapW.toFloat()
            val scaleY = screenH.toFloat() / curCapH.toFloat()
            val roiOffsetYScreen = roiY * scaleY

            // Re-run probe if still unknown (e.g. screen was completely static during initial 300ms)
            if (overlayExcludedFromCapture == null) {
                probeOverlayExclusionWithMagentaDot()
            }

            // If user tweaked mask appearance (style/opacity/blur/radius/color) while video is paused,
            // refresh the overlay immediately using the last clean frame & boxes.
            if (s != lastRenderSettings && lastBoxes.isNotEmpty() && roiBuf.isNotEmpty() && lastRowStride > 0) {
                lastRenderSettings = s
                overlayController?.updateFrame(
                    boxes = lastBoxes,
                    roiRgba = roiBuf,
                    roiW = curCapW,
                    roiH = roiH,
                    rowStride = lastRowStride,
                    roiOffsetYScreenPx = roiOffsetYScreen,
                    scaleX = scaleX,
                    scaleY = scaleY,
                    settings = s,
                    peeking = isPeeking,
                    paused = isPaused,
                )
            }

            // Determine whether we need a clean-frame brief hide in legacy (entire-screen) capture mode.
            // Works identically for ALL 3 mask styles (LiveBlur / SolidDark / DebugBox).
            val excluded = overlayExcludedFromCapture
            var needBriefHide = false
            if (excluded == false && hadActiveMasks) {
                val sinceLastProbe = loopStartMs - lastLegacyProbeMs
                // Strict cooldown (700ms steady / 420ms on hard scene cut) keeps mask 97%+ solid opaque
                if (sinceLastProbe < 420L) {
                    sleepQuietly(max(24L, frameBudgetMs))
                    continue
                }
                val rawPeek = grabBottomRoiRgba(roiY, roiH, curCapW, ByteArray(0))
                var hardSceneCut = false
                if (rawPeek != null) {
                    val curOutside = sampleTopStripLuma(rawPeek.buffer, curCapW, roiH, rawPeek.rowStride)
                    hardSceneCut = prevOutsideLuma != null && computeByteMae(prevOutsideLuma!!, curOutside) > 30f
                    prevOutsideLuma = curOutside
                }
                if (!hardSceneCut && sinceLastProbe < 720L) {
                    sleepQuietly(max(24L, frameBudgetMs))
                    continue
                }
                needBriefHide = true
                lastLegacyProbeMs = loopStartMs
            }

            // Capture ROI frame (briefly hiding overlay ONLY if legacy entire-screen mode requires it)
            val grabbed = if (needBriefHide) {
                grabCleanFrameWithBriefHide(roiY, roiH, curCapW, roiBuf)
            } else {
                grabBottomRoiRgba(roiY, roiH, curCapW, roiBuf)
            }

            if (grabbed == null) {
                sleepQuietly(max(16L, frameBudgetMs))
                continue
            }

            roiBuf = grabbed.buffer
            val rowStride = grabbed.rowStride
            lastRowStride = rowStride

            val detStartNs = SystemClock.elapsedRealtimeNanos()
            val dets: List<Detection> = synchronized(detectorLock) {
                detector?.detectRgba(roiBuf, curCapW, roiH, rowStride, confThresh = 0.25f, iouThresh = 0.45f)
                    ?: emptyList()
            }
            val detMs = (SystemClock.elapsedRealtimeNanos() - detStartNs) / 1_000_000.0
            avgMs = if (avgMs <= 0.0) detMs else (0.85 * avgMs + 0.15 * detMs)

            val nowSec = (SystemClock.elapsedRealtimeNanos() - startNano) / 1_000_000_000.0
            val boxes = tracker.update(dets, roiBuf, curCapW, roiH, rowStride, nowSec)
            val rawZhCount = dets.count { it.classId == Detection.CLS_ZH_SUB }
            lastBoxes = boxes
            lastRenderSettings = s

            overlayController?.updateFrame(
                boxes = boxes,
                roiRgba = roiBuf,
                roiW = curCapW,
                roiH = roiH,
                rowStride = rowStride,
                roiOffsetYScreenPx = roiOffsetYScreen,
                scaleX = scaleX,
                scaleY = scaleY,
                settings = s,
                peeking = isPeeking,
                paused = isPaused,
            )

            hadActiveMasks = boxes.isNotEmpty()
            val modeLabel = when (overlayExcludedFromCapture) {
                true -> "单应用 · 零闪烁"
                false -> if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) "全屏兼容（建议选单应用）" else "全屏兼容"
                null -> "自动检测中"
            }

            SubVeilStore.updateRuntime {
                it.copy(
                    avgDetectMs = avgMs,
                    rawZhCount = rawZhCount,
                    activeMaskCount = boxes.size,
                    captureModeLabel = modeLabel,
                )
            }

            val elapsed = SystemClock.elapsedRealtime() - loopStartMs
            val sleepMs = max(4L, frameBudgetMs - elapsed)
            sleepQuietly(sleepMs)
        }
    }

    /**
     * Deterministic 1-frame Magenta Probe (#FF00FF) placed near bottom-center (away from rounded corners).
     * Drains stale ImageReader frames first so we only test a fresh post-probe frame.
     */
    private fun probeOverlayExclusionWithMagentaDot() {
        val ctrl = overlayController ?: return
        val curCapW = capW
        val curCapH = capH
        val curScreenW = screenW
        val curScreenH = screenH
        val roiH = max(64, (curCapH * 0.35).roundToInt())
        val roiY = max(0, curCapH - roiH)

        // Drain any stale frame already buffered before enabling the probe
        grabBottomRoiRgba(roiY, roiH, curCapW, ByteArray(0))

        ctrl.setMagentaProbe(true, curScreenW, curScreenH)
        var captured: RoiFrame? = null
        try {
            sleepQuietly(85)
            captured = grabBottomRoiRgba(roiY, roiH, curCapW, ByteArray(0))
        } finally {
            ctrl.setMagentaProbe(false, curScreenW, curScreenH)
        }

        if (captured == null) return

        // Scan bottom-center strip where the 24dp probe square was drawn
        val scaleY = curCapH.toFloat() / max(1, curScreenH).toFloat()
        val density = resources.displayMetrics.density
        val probeTopCapY = max(0, curCapH - ((56f + 24f) * density * scaleY).roundToInt()) - roiY
        val probeBotCapY = min(roiH - 1, curCapH - (56f * density * scaleY).roundToInt() - roiY)
        val cx = curCapW / 2
        val halfSpan = max(8, (16f * density * scaleY).roundToInt())

        var magentaHits = 0
        for (y in max(0, probeTopCapY - 4)..min(roiH - 1, probeBotCapY + 4)) {
            val rowOff = y * captured.rowStride
            for (x in max(0, cx - halfSpan)..min(curCapW - 1, cx + halfSpan)) {
                val o = rowOff + (x shl 2)
                if (o + 2 < captured.buffer.size) {
                    val r = captured.buffer[o].toInt() and 0xFF
                    val g = captured.buffer[o + 1].toInt() and 0xFF
                    val b = captured.buffer[o + 2].toInt() and 0xFF
                    if (r > 215 && g < 45 && b > 215) magentaHits++
                }
            }
        }

        overlayExcludedFromCapture = (magentaHits < 4)
    }

    private fun grabCleanFrameWithBriefHide(
        roiY: Int,
        roiH: Int,
        curCapW: Int,
        reuseBuf: ByteArray,
    ): RoiFrame? {
        val ctrl = overlayController
        if (ctrl != null) {
            ctrl.setCaptureHidden(true)
            sleepQuietly(22)
        }
        val frame = grabBottomRoiRgba(roiY, roiH, curCapW, reuseBuf)
        if (ctrl != null) {
            ctrl.setCaptureHidden(false)
        }
        return frame
    }

    private data class RoiFrame(val buffer: ByteArray, val rowStride: Int)

    private fun grabBottomRoiRgba(
        roiY: Int,
        roiH: Int,
        expectedW: Int,
        reuseBuf: ByteArray,
    ): RoiFrame? {
        synchronized(surfaceLock) {
            val reader = imageReader ?: return null
            val image = try {
                reader.acquireLatestImage()
            } catch (_: Throwable) {
                null
            } ?: return null

            try {
                if (image.width != expectedW || image.height < roiY + roiH) return null
                val plane = image.planes[0]
                val srcBuf = plane.buffer
                val rowStride = plane.rowStride
                val pixelStride = plane.pixelStride
                // Last row of Android ImageReader buffer only spans width * pixelStride (not full padded rowStride)
                val bytesToCopy = (roiH - 1) * rowStride + expectedW * pixelStride
                val allocNeeded = rowStride * roiH
                val outBuf = if (reuseBuf.size >= allocNeeded) reuseBuf else ByteArray(allocNeeded)

                val startPos = roiY * rowStride
                val available = srcBuf.capacity() - startPos
                if (available < bytesToCopy || bytesToCopy <= 0) return null

                srcBuf.position(startPos)
                srcBuf.get(outBuf, 0, bytesToCopy)
                return RoiFrame(outBuf, rowStride)
            } catch (_: Throwable) {
                return null
            } finally {
                try {
                    image.close()
                } catch (_: Throwable) {
                }
            }
        }
    }

    /**
     * Creates the VirtualDisplay ONCE per MediaProjection session, and resizes it in-place
     * via VirtualDisplay.resize() + setSurface() on subsequent rotations/resizes (Android 14+ compliant).
     */
    private fun ensureOrResizeCaptureSurface(): Boolean {
        synchronized(surfaceLock) {
            val mp = mediaProjection ?: return false
            val handler = captureHandler ?: return false
            val targetW = capW
            val targetH = capH

            return try {
                val existingVd = virtualDisplay
                if (existingVd == null) {
                    val reader = ImageReader.newInstance(targetW, targetH, PixelFormat.RGBA_8888, 2)
                    imageReader = reader
                    virtualDisplay = mp.createVirtualDisplay(
                        "SubVeilCapture",
                        targetW,
                        targetH,
                        screenDensity,
                        DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                        reader.surface,
                        null,
                        handler,
                    )
                    surfaceW = targetW
                    surfaceH = targetH
                    true
                } else if (surfaceW != targetW || surfaceH != targetH) {
                    val oldReader = imageReader
                    val newReader = ImageReader.newInstance(targetW, targetH, PixelFormat.RGBA_8888, 2)
                    existingVd.resize(targetW, targetH, screenDensity)
                    existingVd.surface = newReader.surface
                    imageReader = newReader
                    surfaceW = targetW
                    surfaceH = targetH
                    try {
                        oldReader?.close()
                    } catch (_: Throwable) {
                    }
                    true
                } else {
                    false
                }
            } catch (t: Throwable) {
                SubVeilStore.updateRuntime {
                    it.copy(lastError = "创建/调整虚拟显示失败：${t.javaClass.simpleName}: ${t.message}")
                }
                mainHandler.post { stopMaskingAndSelf() }
                false
            }
        }
    }

    private fun releaseCaptureSurfaceOnly() {
        synchronized(surfaceLock) {
            try {
                virtualDisplay?.release()
            } catch (_: Throwable) {
            }
            virtualDisplay = null
            try {
                imageReader?.close()
            } catch (_: Throwable) {
            }
            imageReader = null
            surfaceW = 0
            surfaceH = 0
        }
    }

    private fun updateScreenMetrics() {
        val w: Int
        val h: Int
        val dpi: Int
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val bounds = windowManager.maximumWindowMetrics.bounds
            w = bounds.width()
            h = bounds.height()
            dpi = resources.configuration.densityDpi
        } else {
            val dm = DisplayMetrics()
            @Suppress("DEPRECATION")
            windowManager.defaultDisplay.getRealMetrics(dm)
            w = dm.widthPixels
            h = dm.heightPixels
            dpi = dm.densityDpi
        }
        screenW = max(1, w)
        screenH = max(1, h)
        screenDensity = max(120, dpi)

        // Scale virtual display so longest edge <= 1280px (4x faster memory copy, matches YOLO11n 960px input)
        val maxEdge = max(screenW, screenH)
        val scale = if (maxEdge > 1280) 1280f / maxEdge else 1f
        capW = max(256, ((screenW * scale).roundToInt() and 0xFFFE))
        capH = max(256, ((screenH * scale).roundToInt() and 0xFFFE))
    }

    private fun checkDisplayMetricsChanged() {
        if (!isRunning) return
        val prevW = screenW
        val prevH = screenH
        updateScreenMetrics()
        if (screenW != prevW || screenH != prevH) {
            needSurfaceRebuild = true
        }
    }

    private fun sampleTopStripLuma(rgba: ByteArray, w: Int, h: Int, rowStride: Int): ByteArray {
        val out = ByteArray(64)
        val y = (h * 0.12f).roundToInt().coerceIn(0, h - 1)
        val rowOff = y * rowStride
        for (i in 0 until 64) {
            val x = (i * w) / 64
            val o = rowOff + (x shl 2)
            if (o + 2 < rgba.size) {
                val r = rgba[o].toInt() and 0xFF
                val g = rgba[o + 1].toInt() and 0xFF
                val b = rgba[o + 2].toInt() and 0xFF
                out[i] = ((77 * r + 150 * g + 29 * b) shr 8).toByte()
            }
        }
        return out
    }

    private fun sampleBoxLuma(
        rgba: ByteArray,
        w: Int,
        h: Int,
        rowStride: Int,
        box: io.github.kagurachen.subveil.core.TrackedMaskBox,
    ): ByteArray {
        val out = ByteArray(128)
        val x1 = box.x1.roundToInt().coerceIn(0, w - 1)
        val y1 = box.y1.roundToInt().coerceIn(0, h - 1)
        val x2 = box.x2.roundToInt().coerceIn(x1 + 1, w)
        val y2 = box.y2.roundToInt().coerceIn(y1 + 1, h)
        val bw = x2 - x1
        val bh = y2 - y1
        var idx = 0
        for (py in 0 until 8) {
            val sy = y1 + (py * bh) / 8
            val rowOff = sy * rowStride
            for (px in 0 until 16) {
                val sx = x1 + (px * bw) / 16
                val o = rowOff + (sx shl 2)
                if (o + 2 < rgba.size) {
                    val r = rgba[o].toInt() and 0xFF
                    val g = rgba[o + 1].toInt() and 0xFF
                    val b = rgba[o + 2].toInt() and 0xFF
                    out[idx] = ((77 * r + 150 * g + 29 * b) shr 8).toByte()
                }
                idx++
            }
        }
        return out
    }

    private fun computeByteMae(a: ByteArray, b: ByteArray): Float {
        val n = min(a.size, b.size)
        if (n == 0) return 0f
        var sum = 0L
        for (i in 0 until n) {
            sum += abs((a[i].toInt() and 0xFF) - (b[i].toInt() and 0xFF))
        }
        return sum.toFloat() / n
    }

    private fun sleepQuietly(ms: Long) {
        try {
            Thread.sleep(ms)
        } catch (_: InterruptedException) {
        }
    }

    private fun createNotificationChannel() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        val ch = NotificationChannel(
            CHANNEL_ID,
            "SubVeil 实时字幕遮挡",
            NotificationManager.IMPORTANCE_LOW,
        ).apply {
            description = "显示 SubVeil 实时字幕遮挡运行状态与快捷控制"
            setShowBadge(false)
        }
        nm.createNotificationChannel(ch)
    }

    private fun updateNotification() {
        if (!isRunning) return
        val rt = SubVeilStore.runtime.value
        val status = when {
            isPaused -> "遮挡已暂停 · 点击下方恢复"
            rt.providerLabel.isNotBlank() -> "运行中 (${rt.providerLabel}) · 按住悬浮球临时偷看"
            else -> "实时字幕遮挡运行中"
        }
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.notify(NOTIF_ID, buildNotification(isPaused, status))
    }

    private fun buildNotification(paused: Boolean, statusLine: String): Notification {
        val openPending = PendingIntent.getActivity(
            this,
            100,
            Intent(this, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val pausePending = PendingIntent.getService(
            this,
            101,
            Intent(this, MaskingForegroundService::class.java).setAction(ACTION_TOGGLE_PAUSE),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val stopPending = PendingIntent.getService(
            this,
            102,
            Intent(this, MaskingForegroundService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_subveil_tile)
            .setContentTitle("SubVeil")
            .setContentText(statusLine)
            .setOngoing(true)
            .setSilent(true)
            .setContentIntent(openPending)
            .addAction(0, if (paused) "恢复遮挡" else "暂停遮挡", pausePending)
            .addAction(0, "停止", stopPending)
            .build()
    }

    private fun stopPipelineOnly() {
        isRunning = false
        workerJob?.cancel()
        workerJob = null
        settingsJob?.cancel()
        settingsJob = null

        releaseCaptureSurfaceOnly()
        captureThread?.quitSafely()
        captureThread = null
        captureHandler = null

        try {
            mediaProjection?.unregisterCallback(projectionCallback)
            mediaProjection?.stop()
        } catch (_: Throwable) {
        }
        mediaProjection = null

        mainHandler.post {
            removeOverlayWindow()
            floatingPill?.hide()
        }
    }

    private fun stopMaskingAndSelf() {
        stopPipelineOnly()
        synchronized(detectorLock) {
            detector?.close()
            detector = null
        }
        SubVeilStore.updateRuntime {
            it.copy(
                isRunning = false,
                isPaused = false,
                isPeeking = false,
                isLoadingModel = false,
                avgDetectMs = 0.0,
                rawZhCount = 0,
                activeMaskCount = 0,
            )
        }
        SubVeilTileService.requestTileSync(this)
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    override fun onDestroy() {
        displayManager.unregisterDisplayListener(displayListener)
        stopPipelineOnly()
        synchronized(detectorLock) {
            detector?.close()
            detector = null
        }
        serviceScope.cancel()
        super.onDestroy()
    }

    companion object {
        const val ACTION_START = "io.github.kagurachen.subveil.action.START"
        const val ACTION_STOP = "io.github.kagurachen.subveil.action.STOP"
        const val ACTION_TOGGLE_PAUSE = "io.github.kagurachen.subveil.action.TOGGLE_PAUSE"
        const val EXTRA_RESULT_CODE = "extra_result_code"
        const val EXTRA_RESULT_DATA = "extra_result_data"

        private const val CHANNEL_ID = "subveil_masking_channel"
        private const val NOTIF_ID = 4101

        fun start(context: Context, resultCode: Int, data: Intent) {
            val intent = Intent(context, MaskingForegroundService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_RESULT_CODE, resultCode)
                putExtra(EXTRA_RESULT_DATA, data)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stop(context: Context) {
            val intent = Intent(context, MaskingForegroundService::class.java).setAction(ACTION_STOP)
            context.startService(intent)
        }

        fun togglePause(context: Context) {
            val intent = Intent(context, MaskingForegroundService::class.java).setAction(ACTION_TOGGLE_PAUSE)
            context.startService(intent)
        }
    }
}
