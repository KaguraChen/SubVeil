package io.github.kagurachen.subveil.ui

import android.os.Build
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.kagurachen.subveil.core.AppSettings
import io.github.kagurachen.subveil.core.MaskStyle
import io.github.kagurachen.subveil.core.RuntimeState
import io.github.kagurachen.subveil.ui.theme.AccentTeal
import io.github.kagurachen.subveil.ui.theme.AmberPeek
import io.github.kagurachen.subveil.ui.theme.BgCanvas
import io.github.kagurachen.subveil.ui.theme.BgCard
import io.github.kagurachen.subveil.ui.theme.BgControl
import io.github.kagurachen.subveil.ui.theme.BgSegmentTrack
import io.github.kagurachen.subveil.ui.theme.BorderHairline
import io.github.kagurachen.subveil.ui.theme.DangerCrimson
import io.github.kagurachen.subveil.ui.theme.DotIdle
import io.github.kagurachen.subveil.ui.theme.TextMuted
import io.github.kagurachen.subveil.ui.theme.TextPrimary
import io.github.kagurachen.subveil.ui.theme.TextSecondary
import java.io.File
import kotlin.math.roundToInt

private val SolidColorSwatches = listOf(
    "#111216" to "墨黑",
    "#23262E" to "深灰",
    "#292522" to "暖炭",
    "#1A2230" to "夜靛",
)

@Composable
fun MainScreen(
    settings: AppSettings,
    runtime: RuntimeState,
    hasOverlayPermission: Boolean,
    hasNotificationPermission: Boolean,
    onRequestOverlayPermission: () -> Unit,
    onRequestNotificationPermission: () -> Unit,
    onStartClicked: () -> Unit,
    onStopClicked: () -> Unit,
    onTogglePauseClicked: () -> Unit,
    onUpdateSettings: ((AppSettings) -> AppSettings) -> Unit,
    onPickCustomModel: () -> Unit,
    onResetDefaultModel: () -> Unit,
) {
    val scrollState = rememberScrollState()

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(BgCanvas)
            .safeDrawingPadding()
            .verticalScroll(scrollState)
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        // 1. Minimal Header
        HeaderBar(runtime = runtime)

        // 2. Primary Start / Stop Action (+ quick Pause when active)
        ActionRow(
            runtime = runtime,
            onStartClicked = onStartClicked,
            onStopClicked = onStopClicked,
            onTogglePauseClicked = onTogglePauseClicked,
        )

        // 3. Error feedback if any
        if (runtime.lastError.isNotBlank()) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(10.dp))
                    .background(Color(0xFF2B1A1D))
                    .border(1.dp, Color(0xFF5A2B30), RoundedCornerShape(10.dp))
                    .padding(horizontal = 12.dp, vertical = 9.dp),
            ) {
                Text(
                    text = runtime.lastError,
                    color = Color(0xFFF09A9A),
                    fontSize = 12.sp,
                    lineHeight = 17.sp,
                )
            }
        }

        // 4. Compact Permission Checklist (only shown when something is missing)
        if (!hasOverlayPermission || !hasNotificationPermission) {
            SectionCard(title = "运行前权限准备") {
                if (!hasOverlayPermission) {
                    PermissionRow(
                        title = "悬浮窗权限",
                        subtitle = "用于在播放器或游戏画面上方绘制实时遮挡条",
                        onGrant = onRequestOverlayPermission,
                    )
                }
                if (!hasOverlayPermission && !hasNotificationPermission) {
                    Spacer(Modifier.height(8.dp))
                }
                if (!hasNotificationPermission) {
                    PermissionRow(
                        title = "通知权限",
                        subtitle = "用于前台保活与通知栏一键暂停/停止遮挡",
                        onGrant = onRequestNotificationPermission,
                    )
                }
            }
        }

        // 5. Capture Region Card
        SectionCard(title = "捕获与检测区域") {
            val hint = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                "Android 14+ 推荐在系统录屏弹窗选择「单个应用」，可天然过滤遮罩实现零闪烁"
            } else {
                "已启用通用全屏兼容捕获，支持横屏看番 / 竖屏播放自动适配"
            }
            Text(
                text = hint,
                fontSize = 11.5.sp,
                color = TextMuted,
                lineHeight = 16.sp,
            )
            Spacer(Modifier.height(8.dp))
            LabeledSliderRow(
                label = "底部区域",
                value = settings.roiBottomPercent.toFloat(),
                valueRange = 20f..45f,
                valueText = "${settings.roiBottomPercent}%",
                onValueChange = { v ->
                    onUpdateSettings { it.copy(roiBottomPercent = v.roundToInt().coerceIn(20, 45)) }
                },
            )
        }

        // 6. Mask Appearance Card
        SectionCard(title = "遮罩样式") {
            SegmentedMaskStyle(
                selected = settings.maskStyle,
                onSelected = { style -> onUpdateSettings { it.copy(maskStyle = style) } },
            )
            Spacer(Modifier.height(10.dp))

            LabeledSliderRow(
                label = "不透明度",
                value = (settings.maskOpacity * 100f).roundToInt().toFloat(),
                valueRange = 45f..100f,
                valueText = "${(settings.maskOpacity * 100f).roundToInt()}%",
                onValueChange = { v ->
                    onUpdateSettings { it.copy(maskOpacity = (v.roundToInt().coerceIn(45, 100)) / 100f) }
                },
            )

            if (settings.maskStyle == MaskStyle.LIVE_BLUR) {
                LabeledSliderRow(
                    label = "模糊强度",
                    value = settings.blurRadius.toFloat(),
                    valueRange = 8f..36f,
                    valueText = "${settings.blurRadius}",
                    onValueChange = { v ->
                        onUpdateSettings { it.copy(blurRadius = v.roundToInt().coerceIn(8, 36)) }
                    },
                )
            } else if (settings.maskStyle == MaskStyle.SOLID_DARK) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(vertical = 6.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        text = "遮罩色板",
                        fontSize = 12.5.sp,
                        color = TextSecondary,
                        modifier = Modifier.width(68.dp),
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                        for ((hex, _) in SolidColorSwatches) {
                            val selected = settings.maskColorHex.equals(hex, ignoreCase = true)
                            val swatchColor = remember(hex) {
                                Color(android.graphics.Color.parseColor(hex))
                            }
                            Box(
                                modifier = Modifier
                                    .size(26.dp)
                                    .clip(CircleShape)
                                    .background(swatchColor)
                                    .border(
                                        width = if (selected) 2.dp else 1.dp,
                                        color = if (selected) AccentTeal else Color(0xFF484D5B),
                                        shape = CircleShape,
                                    )
                                    .clickable { onUpdateSettings { it.copy(maskColorHex = hex) } },
                            )
                        }
                    }
                }
            }

            LabeledSliderRow(
                label = "圆角半径",
                value = settings.cornerRadiusDp.toFloat(),
                valueRange = 0f..16f,
                valueText = "${settings.cornerRadiusDp}dp",
                onValueChange = { v ->
                    onUpdateSettings { it.copy(cornerRadiusDp = v.roundToInt().coerceIn(0, 16)) }
                },
            )
        }

        // 7. Streaming Tracker & Interaction Card
        SectionCard(title = "流式追踪与交互") {
            FpsSelectorRow(
                fps = settings.detectFps,
                onFpsChanged = { next ->
                    onUpdateSettings { it.copy(detectFps = next.coerceIn(1, 60)) }
                },
            )

            Spacer(Modifier.height(10.dp))

            OptionToggleRow(
                title = "硬件加速推理",
                subtitle = "优先启用 XNNPACK (ARM NEON) 加速（不兼容自动回退 CPU）",
                checked = settings.useHardwareAccel,
                onCheckedChange = { c -> onUpdateSettings { it.copy(useHardwareAccel = c) } },
            )
            Spacer(Modifier.height(8.dp))

            OptionToggleRow(
                title = "保护外文字幕",
                subtitle = "自动避让日/英文字幕，避免双语压行",
                checked = settings.protectForeignSubtitles,
                onCheckedChange = { c -> onUpdateSettings { it.copy(protectForeignSubtitles = c) } },
            )
            Spacer(Modifier.height(8.dp))

            OptionToggleRow(
                title = "逐字渐出前瞻",
                subtitle = "检测字幕向右生长时提前预留遮挡余量",
                checked = settings.progressiveLookahead,
                onCheckedChange = { c -> onUpdateSettings { it.copy(progressiveLookahead = c) } },
            )
            Spacer(Modifier.height(8.dp))

            OptionToggleRow(
                title = "边缘悬浮控制球",
                subtitle = "按住临时透视偷看字幕 · 单击暂停/恢复 · 双击返回面板",
                checked = settings.showFloatingPill,
                onCheckedChange = { c -> onUpdateSettings { it.copy(showFloatingPill = c) } },
            )
        }

        // 8. Discreet Model & Telemetry Footer
        ModelFooterCard(
            settings = settings,
            runtime = runtime,
            onPickCustomModel = onPickCustomModel,
            onResetDefaultModel = onResetDefaultModel,
        )

        Spacer(Modifier.height(6.dp))
    }
}

@Composable
private fun HeaderBar(runtime: RuntimeState) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 2.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            // Geometric SubVeil brand mark matching Windows client
            Box(
                modifier = Modifier
                    .size(28.dp)
                    .clip(RoundedCornerShape(7.dp))
                    .background(Color(0xFF242730))
                    .border(1.dp, Color(0xFF323642), RoundedCornerShape(7.dp)),
                contentAlignment = Alignment.Center,
            ) {
                Canvas(modifier = Modifier.size(20.dp)) {
                    val w = size.width
                    val h = size.height
                    drawRoundRect(
                        color = AccentTeal,
                        topLeft = Offset(w * 0.12f, h * 0.42f),
                        size = Size(w * 0.76f, h * 0.22f),
                        cornerRadius = CornerRadius(3f, 3f),
                    )
                    drawRoundRect(
                        color = Color(0xFF7A8190),
                        topLeft = Offset(w * 0.24f, h * 0.72f),
                        size = Size(w * 0.52f, h * 0.12f),
                        cornerRadius = CornerRadius(2f, 2f),
                    )
                }
            }
            Spacer(Modifier.width(10.dp))
            Text(
                text = "SubVeil",
                fontSize = 18.sp,
                fontWeight = FontWeight.SemiBold,
                color = TextPrimary,
            )
        }

        val dotColor = when {
            runtime.isPeeking -> AmberPeek
            runtime.isRunning && !runtime.isPaused -> AccentTeal
            else -> DotIdle
        }
        val statusLabel = when {
            runtime.isLoadingModel -> "加载模型..."
            runtime.isPeeking -> "临时透视中"
            runtime.isRunning && runtime.isPaused -> "已暂停"
            runtime.isRunning && runtime.avgDetectMs > 0 -> "运行中 · ${runtime.avgDetectMs.roundToInt()}ms"
            runtime.isRunning -> "运行中"
            else -> "待机中"
        }

        Row(
            modifier = Modifier
                .clip(RoundedCornerShape(14.dp))
                .background(BgCard)
                .border(1.dp, BorderHairline, RoundedCornerShape(14.dp))
                .padding(horizontal = 11.dp, vertical = 5.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box(
                modifier = Modifier
                    .size(7.dp)
                    .clip(CircleShape)
                    .background(dotColor),
            )
            Spacer(Modifier.width(7.dp))
            Text(
                text = statusLabel,
                fontSize = 12.sp,
                color = if (runtime.isRunning) TextPrimary else TextSecondary,
            )
        }
    }
}

@Composable
private fun ActionRow(
    runtime: RuntimeState,
    onStartClicked: () -> Unit,
    onStopClicked: () -> Unit,
    onTogglePauseClicked: () -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Button(
            onClick = { if (runtime.isRunning) onStopClicked() else onStartClicked() },
            enabled = !runtime.isLoadingModel,
            shape = RoundedCornerShape(10.dp),
            colors = ButtonDefaults.buttonColors(
                containerColor = if (runtime.isRunning) DangerCrimson else AccentTeal,
                contentColor = Color.White,
            ),
            modifier = Modifier
                .weight(1f)
                .height(46.dp),
        ) {
            Text(
                text = when {
                    runtime.isLoadingModel -> "正在初始化..."
                    runtime.isRunning -> "停止实时遮挡"
                    else -> "开始实时遮挡"
                },
                fontSize = 14.5.sp,
                fontWeight = FontWeight.SemiBold,
            )
        }

        if (runtime.isRunning) {
            Button(
                onClick = onTogglePauseClicked,
                shape = RoundedCornerShape(10.dp),
                colors = ButtonDefaults.buttonColors(
                    containerColor = BgControl,
                    contentColor = TextPrimary,
                ),
                modifier = Modifier.height(46.dp),
            ) {
                Text(
                    text = if (runtime.isPaused) "恢复" else "暂停",
                    fontSize = 13.5.sp,
                    fontWeight = FontWeight.Medium,
                )
            }
        }
    }
}

@Composable
private fun SectionCard(
    title: String,
    content: @Composable ColumnScope.() -> Unit,
) {
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(BgCard)
            .border(1.dp, BorderHairline, RoundedCornerShape(12.dp))
            .padding(horizontal = 14.dp, vertical = 12.dp),
    ) {
        Text(
            text = title,
            fontSize = 12.5.sp,
            fontWeight = FontWeight.SemiBold,
            color = TextSecondary,
        )
        Spacer(Modifier.height(10.dp))
        content()
    }
}

@Composable
private fun PermissionRow(
    title: String,
    subtitle: String,
    onGrant: () -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(text = title, fontSize = 13.sp, color = TextPrimary, fontWeight = FontWeight.Medium)
            Text(text = subtitle, fontSize = 11.sp, color = TextMuted)
        }
        Spacer(Modifier.width(8.dp))
        Box(
            modifier = Modifier
                .clip(RoundedCornerShape(8.dp))
                .background(BgControl)
                .border(1.dp, BorderHairline, RoundedCornerShape(8.dp))
                .clickable(onClick = onGrant)
                .padding(horizontal = 12.dp, vertical = 7.dp),
        ) {
            Text(text = "去授权", fontSize = 12.sp, color = AccentTeal, fontWeight = FontWeight.Medium)
        }
    }
}

@Composable
private fun SegmentedMaskStyle(
    selected: MaskStyle,
    onSelected: (MaskStyle) -> Unit,
) {
    val options = listOf(
        MaskStyle.LIVE_BLUR to "毛玻璃模糊",
        MaskStyle.SOLID_DARK to "纯色遮罩",
        MaskStyle.DEBUG_BOX to "绿框调试",
    )
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(8.dp))
            .background(BgSegmentTrack)
            .padding(3.dp),
    ) {
        for ((style, label) in options) {
            val active = style == selected
            Box(
                modifier = Modifier
                    .weight(1f)
                    .clip(RoundedCornerShape(6.dp))
                    .background(if (active) BgControl else Color.Transparent)
                    .clickable { onSelected(style) }
                    .padding(vertical = 7.dp),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    text = label,
                    fontSize = 12.5.sp,
                    fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal,
                    color = if (active) TextPrimary else TextSecondary,
                )
            }
        }
    }
}

@Composable
private fun LabeledSliderRow(
    label: String,
    value: Float,
    valueRange: ClosedFloatingPointRange<Float>,
    valueText: String,
    onValueChange: (Float) -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = label,
            fontSize = 12.5.sp,
            color = TextSecondary,
            modifier = Modifier.width(64.dp),
        )
        Slider(
            value = value,
            onValueChange = onValueChange,
            valueRange = valueRange,
            modifier = Modifier.weight(1f),
            colors = SliderDefaults.colors(
                thumbColor = TextPrimary,
                activeTrackColor = AccentTeal,
                inactiveTrackColor = Color(0xFF2B303B),
            ),
        )
        Text(
            text = valueText,
            fontSize = 12.5.sp,
            color = TextSecondary,
            textAlign = TextAlign.End,
            modifier = Modifier.width(42.dp),
        )
    }
}

@Composable
private fun FpsSelectorRow(
    fps: Int,
    onFpsChanged: (Int) -> Unit,
) {
    val focusManager = LocalFocusManager.current
    var textValue by remember { mutableStateOf(fps.toString()) }

    LaunchedEffect(fps) {
        if (textValue.toIntOrNull() != fps) {
            textValue = fps.toString()
        }
    }

    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Text(text = "检测帧率", fontSize = 13.sp, color = TextPrimary)

        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(5.dp),
        ) {
            for (preset in listOf(5, 10, 15, 30)) {
                val selected = fps == preset
                Box(
                    modifier = Modifier
                        .clip(RoundedCornerShape(6.dp))
                        .background(if (selected) Color(0xFF243938) else BgControl)
                        .border(
                            width = 1.dp,
                            color = if (selected) AccentTeal else BorderHairline,
                            shape = RoundedCornerShape(6.dp),
                        )
                        .clickable {
                            textValue = preset.toString()
                            onFpsChanged(preset)
                        }
                        .padding(horizontal = 8.dp, vertical = 5.dp),
                ) {
                    Text(
                        text = preset.toString(),
                        fontSize = 12.sp,
                        color = if (selected) AccentTeal else TextSecondary,
                        fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                    )
                }
            }

            Box(
                modifier = Modifier
                    .width(46.dp)
                    .height(30.dp)
                    .clip(RoundedCornerShape(6.dp))
                    .background(BgSegmentTrack)
                    .border(1.dp, BorderHairline, RoundedCornerShape(6.dp)),
                contentAlignment = Alignment.Center,
            ) {
                BasicTextField(
                    value = textValue,
                    onValueChange = { raw ->
                        val digits = raw.filter { it.isDigit() }.take(2)
                        textValue = digits
                        val parsed = digits.toIntOrNull()
                        if (parsed != null && parsed in 1..60) {
                            onFpsChanged(parsed)
                        }
                    },
                    singleLine = true,
                    textStyle = TextStyle(
                        color = TextPrimary,
                        fontSize = 12.5.sp,
                        textAlign = TextAlign.Center,
                        fontWeight = FontWeight.Medium,
                    ),
                    cursorBrush = SolidColor(AccentTeal),
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Number,
                        imeAction = ImeAction.Done,
                    ),
                    keyboardActions = KeyboardActions(
                        onDone = {
                            val clamped = (textValue.toIntOrNull() ?: fps).coerceIn(1, 60)
                            textValue = clamped.toString()
                            onFpsChanged(clamped)
                            focusManager.clearFocus()
                        },
                    ),
                    modifier = Modifier.fillMaxWidth(),
                )
            }
            Text(text = "FPS", fontSize = 11.5.sp, color = TextSecondary)
        }
    }
}

@Composable
private fun OptionToggleRow(
    title: String,
    subtitle: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(text = title, fontSize = 13.sp, color = TextPrimary)
            Spacer(Modifier.height(1.dp))
            Text(text = subtitle, fontSize = 11.sp, color = TextMuted, lineHeight = 15.sp)
        }
        Spacer(Modifier.width(10.dp))
        Switch(
            checked = checked,
            onCheckedChange = onCheckedChange,
            colors = SwitchDefaults.colors(
                checkedThumbColor = Color.White,
                checkedTrackColor = AccentTeal,
                uncheckedThumbColor = TextSecondary,
                uncheckedTrackColor = BgControl,
                uncheckedBorderColor = BorderHairline,
            ),
        )
    }
}

@Composable
private fun ModelFooterCard(
    settings: AppSettings,
    runtime: RuntimeState,
    onPickCustomModel: () -> Unit,
    onResetDefaultModel: () -> Unit,
) {
    val isCustom = settings.customModelPath.isNotBlank() && File(settings.customModelPath).exists()
    val modelTitle = if (isCustom) {
        "自定义模型 · ${File(settings.customModelPath).name}"
    } else {
        "内置模型 · best.onnx (YOLO11n)"
    }

    val telemetry = if (runtime.isRunning) {
        val dev = runtime.providerLabel.ifBlank { "初始化中" }
        val mode = runtime.captureModeLabel.ifBlank { "准备中" }
        "$dev · $mode · 检出 ${runtime.rawZhCount} / 遮挡 ${runtime.activeMaskCount} 行 · ${settings.detectFps} FPS"
    } else {
        "已内置模型权重 · 下拉通知栏磁贴或点击上方按钮即可启动"
    }

    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(BgCard)
            .border(1.dp, BorderHairline, RoundedCornerShape(12.dp))
            .padding(horizontal = 14.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = modelTitle,
                fontSize = 12.5.sp,
                color = TextPrimary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Spacer(Modifier.height(2.dp))
            Text(
                text = telemetry,
                fontSize = 11.sp,
                color = TextMuted,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis,
            )
        }
        Spacer(Modifier.width(8.dp))
        Box(
            modifier = Modifier
                .clip(RoundedCornerShape(8.dp))
                .background(BgControl)
                .border(1.dp, BorderHairline, RoundedCornerShape(8.dp))
                .clickable(onClick = if (isCustom) onResetDefaultModel else onPickCustomModel)
                .padding(horizontal = 10.dp, vertical = 7.dp),
        ) {
            Text(
                text = if (isCustom) "恢复内置" else "导入模型",
                fontSize = 12.sp,
                color = TextSecondary,
            )
        }
    }
}
