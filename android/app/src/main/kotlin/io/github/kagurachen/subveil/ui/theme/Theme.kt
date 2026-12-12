package io.github.kagurachen.subveil.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable

private val SubVeilDarkColors = darkColorScheme(
    primary = AccentTeal,
    onPrimary = BgCanvas,
    background = BgCanvas,
    onBackground = TextPrimary,
    surface = BgCard,
    onSurface = TextPrimary,
    surfaceVariant = BgControl,
    onSurfaceVariant = TextSecondary,
    outline = BorderHairline,
    error = DangerCrimson,
)

@Composable
fun SubVeilTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = SubVeilDarkColors,
        typography = SubVeilTypography,
        content = content,
    )
}
