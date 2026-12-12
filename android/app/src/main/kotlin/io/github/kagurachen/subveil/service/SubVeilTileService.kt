package io.github.kagurachen.subveil.service

import android.app.PendingIntent
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import io.github.kagurachen.subveil.MainActivity
import io.github.kagurachen.subveil.core.SubVeilStore

/**
 * Quick Settings Tile:
 *  - While SubVeil is running: tap to pause/resume masking immediately from notification shade.
 *  - While SubVeil is idle: tap to open SubVeil to start capture.
 */
class SubVeilTileService : TileService() {

    override fun onStartListening() {
        super.onStartListening()
        syncTileVisual()
    }

    override fun onClick() {
        super.onClick()
        val rt = SubVeilStore.runtime.value
        if (rt.isRunning) {
            MaskingForegroundService.togglePause(this)
            syncTileVisual()
        } else {
            val intent = Intent(this, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                val pi = PendingIntent.getActivity(
                    this,
                    201,
                    intent,
                    PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
                )
                startActivityAndCollapse(pi)
            } else {
                @Suppress("DEPRECATION")
                startActivityAndCollapse(intent)
            }
        }
    }

    private fun syncTileVisual() {
        val tile = qsTile ?: return
        val rt = SubVeilStore.runtime.value
        tile.state = when {
            rt.isRunning && !rt.isPaused -> Tile.STATE_ACTIVE
            else -> Tile.STATE_INACTIVE
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            tile.subtitle = when {
                rt.isRunning && rt.isPaused -> "已暂停"
                rt.isRunning -> "运行中"
                else -> "未启动"
            }
        }
        tile.updateTile()
    }

    companion object {
        fun requestTileSync(context: Context) {
            try {
                requestListeningState(context, ComponentName(context, SubVeilTileService::class.java))
            } catch (_: Throwable) {
            }
        }
    }
}
