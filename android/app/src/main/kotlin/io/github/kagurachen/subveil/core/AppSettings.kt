package io.github.kagurachen.subveil.core

import android.content.Context
import android.content.SharedPreferences
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

enum class MaskStyle(val id: Int) {
    LIVE_BLUR(0),
    SOLID_DARK(1),
    DEBUG_BOX(2);

    companion object {
        fun fromId(id: Int): MaskStyle = entries.firstOrNull { it.id == id } ?: LIVE_BLUR
    }
}

data class AppSettings(
    val detectFps: Int = 10,
    val useHardwareAccel: Boolean = true,
    val roiBottomPercent: Int = 35,
    val confidenceThreshold: Float = 0.35f,
    val maskStyle: MaskStyle = MaskStyle.LIVE_BLUR,
    val maskOpacity: Float = 0.96f,
    val blurRadius: Int = 24,
    val cornerRadiusDp: Int = 8,
    val maskColorHex: String = "#14161D",
    val protectForeignSubtitles: Boolean = true,
    val progressiveLookahead: Boolean = true,
    val showFloatingPill: Boolean = true,
    val customModelPath: String = "",
)

data class RuntimeState(
    val isRunning: Boolean = false,
    val isPaused: Boolean = false,
    val isPeeking: Boolean = false,
    val isLoadingModel: Boolean = false,
    val providerLabel: String = "",
    val captureModeLabel: String = "",
    val avgDetectMs: Double = 0.0,
    val rawZhCount: Int = 0,
    val activeMaskCount: Int = 0,
    val lastError: String = "",
)

object SubVeilStore {
    private const val PREFS_NAME = "subveil_settings"

    private val _settings = MutableStateFlow(AppSettings())
    val settings: StateFlow<AppSettings> = _settings.asStateFlow()

    private val _runtime = MutableStateFlow(RuntimeState())
    val runtime: StateFlow<RuntimeState> = _runtime.asStateFlow()

    @Volatile
    private var initialized = false
    private lateinit var prefs: SharedPreferences

    fun init(context: Context) {
        if (initialized) return
        synchronized(this) {
            if (initialized) return
            prefs = context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            _settings.value = loadFromPrefs(prefs)
            initialized = true
        }
    }

    fun updateSettings(transform: (AppSettings) -> AppSettings) {
        val next = transform(_settings.value)
        _settings.value = next
        if (initialized) saveToPrefs(prefs, next)
    }

    fun updateRuntime(transform: (RuntimeState) -> RuntimeState) {
        _runtime.value = transform(_runtime.value)
    }

    private fun loadFromPrefs(p: SharedPreferences): AppSettings = AppSettings(
        detectFps = p.getInt("detect_fps", 10).coerceIn(1, 60),
        useHardwareAccel = p.getBoolean("use_hw_accel", true),
        roiBottomPercent = p.getInt("roi_bottom_percent", 35).coerceIn(20, 45),
        confidenceThreshold = p.getFloat("conf_thresh", 0.35f).coerceIn(0.15f, 0.85f),
        maskStyle = MaskStyle.fromId(p.getInt("mask_style", MaskStyle.LIVE_BLUR.id)),
        maskOpacity = p.getFloat("mask_opacity", 0.96f).coerceIn(0.45f, 1.0f),
        blurRadius = p.getInt("blur_radius", 24).coerceIn(8, 36),
        cornerRadiusDp = p.getInt("corner_radius_dp", 8).coerceIn(0, 16),
        maskColorHex = p.getString("mask_color_hex", "#14161D") ?: "#14161D",
        protectForeignSubtitles = p.getBoolean("protect_foreign", true),
        progressiveLookahead = p.getBoolean("progressive_lookahead", true),
        showFloatingPill = p.getBoolean("show_floating_pill", true),
        customModelPath = p.getString("custom_model_path", "") ?: "",
    )

    private fun saveToPrefs(p: SharedPreferences, s: AppSettings) {
        p.edit()
            .putInt("detect_fps", s.detectFps)
            .putBoolean("use_hw_accel", s.useHardwareAccel)
            .putInt("roi_bottom_percent", s.roiBottomPercent)
            .putFloat("conf_thresh", s.confidenceThreshold)
            .putInt("mask_style", s.maskStyle.id)
            .putFloat("mask_opacity", s.maskOpacity)
            .putInt("blur_radius", s.blurRadius)
            .putInt("corner_radius_dp", s.cornerRadiusDp)
            .putString("mask_color_hex", s.maskColorHex)
            .putBoolean("protect_foreign", s.protectForeignSubtitles)
            .putBoolean("progressive_lookahead", s.progressiveLookahead)
            .putBoolean("show_floating_pill", s.showFloatingPill)
            .putString("custom_model_path", s.customModelPath)
            .apply()
    }
}
