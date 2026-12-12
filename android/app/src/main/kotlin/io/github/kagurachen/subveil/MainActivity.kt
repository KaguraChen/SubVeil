package io.github.kagurachen.subveil

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.OpenableColumns
import android.provider.Settings
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.ContextCompat
import io.github.kagurachen.subveil.core.SubVeilStore
import io.github.kagurachen.subveil.service.MaskingForegroundService
import io.github.kagurachen.subveil.ui.MainScreen
import io.github.kagurachen.subveil.ui.theme.SubVeilTheme
import java.io.File

class MainActivity : ComponentActivity() {

    private var hasOverlayPerm by mutableStateOf(false)
    private var hasNotifPerm by mutableStateOf(true)

    private val overlayPermLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        refreshPermissions()
    }

    private val notifPermLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) {
        refreshPermissions()
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            try {
                MaskingForegroundService.start(this, result.resultCode, result.data!!)
            } catch (t: Throwable) {
                SubVeilStore.updateRuntime {
                    it.copy(lastError = "启动前台服务失败：${t.javaClass.simpleName}: ${t.message}")
                }
            }
        } else {
            SubVeilStore.updateRuntime { it.copy(lastError = "已取消屏幕捕获授权") }
        }
    }

    private val pickModelLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri != null) importCustomModel(uri)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        SubVeilStore.init(this)

        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
        )

        refreshPermissions()

        val prevCrash = SubVeilApp.readAndClearCrashLog(this)
        if (prevCrash.isNotBlank()) {
            val summary = prevCrash.lines().take(6).joinToString("\n")
            SubVeilStore.updateRuntime { it.copy(lastError = "上次运行捕获到异常：\n$summary") }
        }

        setContent {
            SubVeilTheme {
                val settings by SubVeilStore.settings.collectAsState()
                val runtime by SubVeilStore.runtime.collectAsState()

                MainScreen(
                    settings = settings,
                    runtime = runtime,
                    hasOverlayPermission = hasOverlayPerm,
                    hasNotificationPermission = hasNotifPerm,
                    onRequestOverlayPermission = ::requestOverlayPermission,
                    onRequestNotificationPermission = ::requestNotificationPermission,
                    onStartClicked = ::requestStartMasking,
                    onStopClicked = { MaskingForegroundService.stop(this) },
                    onTogglePauseClicked = { MaskingForegroundService.togglePause(this) },
                    onUpdateSettings = { transform -> SubVeilStore.updateSettings(transform) },
                    onPickCustomModel = { pickModelLauncher.launch(arrayOf("*/*")) },
                    onResetDefaultModel = {
                        SubVeilStore.updateSettings { it.copy(customModelPath = "") }
                        Toast.makeText(this, "已恢复内置 best.onnx 模型", Toast.LENGTH_SHORT).show()
                    },
                )
            }
        }
    }

    override fun onResume() {
        super.onResume()
        refreshPermissions()
    }

    private fun refreshPermissions() {
        hasOverlayPerm = Settings.canDrawOverlays(this)
        hasNotifPerm = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) ==
                PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun requestOverlayPermission() {
        val intent = Intent(
            Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
            Uri.parse("package:$packageName"),
        )
        overlayPermLauncher.launch(intent)
    }

    private fun requestNotificationPermission() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            notifPermLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    private fun requestStartMasking() {
        refreshPermissions()
        if (!hasOverlayPerm) {
            Toast.makeText(this, "请先授予「悬浮窗权限」以显示遮罩条", Toast.LENGTH_SHORT).show()
            requestOverlayPermission()
            return
        }
        if (!hasNotifPerm && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            requestNotificationPermission()
        }

        val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val captureIntent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            mpm.createScreenCaptureIntent(MediaProjectionConfig.createConfigForUserChoice())
        } else {
            mpm.createScreenCaptureIntent()
        }
        projectionLauncher.launch(captureIntent)
    }

    private fun importCustomModel(uri: Uri) {
        try {
            val fileName = queryDisplayName(uri) ?: "custom.onnx"
            if (!fileName.endsWith(".onnx", ignoreCase = true)) {
                Toast.makeText(this, "请选择 .onnx 格式的模型文件", Toast.LENGTH_SHORT).show()
                return
            }
            val modelsDir = File(filesDir, "models").apply { mkdirs() }
            val dst = File(modelsDir, fileName)
            contentResolver.openInputStream(uri)?.use { input ->
                dst.outputStream().use { output -> input.copyTo(output) }
            } ?: throw IllegalStateException("无法读取所选文件")

            SubVeilStore.updateSettings { it.copy(customModelPath = dst.absolutePath) }
            Toast.makeText(this, "已导入模型：$fileName", Toast.LENGTH_SHORT).show()
        } catch (t: Throwable) {
            Toast.makeText(this, "导入失败：${t.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun queryDisplayName(uri: Uri): String? {
        contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
            if (c.moveToFirst()) {
                val idx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                if (idx >= 0) return c.getString(idx)
            }
        }
        return null
    }
}
