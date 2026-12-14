package com.nexalink.mobile.ui.theme

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

val NexaDarkBg = Color(0xFF0D1017)
val NexaDarkSurface = Color(0xFF161B26)
val NexaDarkCard = Color(0xCC1E2534)
val NexaBlue = Color(0xFF3B82F6)
val NexaPurple = Color(0xFF8B5CF6)
val NexaCyan = Color(0xFF06B6D4)
val NexaGreen = Color(0xFF34D399)
val NexaRed = Color(0xFFEF4444)

private val DarkColors = darkColorScheme(
    primary = NexaBlue,
    secondary = NexaPurple,
    tertiary = NexaCyan,
    background = NexaDarkBg,
    surface = NexaDarkSurface,
    onBackground = Color(0xFFF3F4F6),
    onSurface = Color(0xFFF3F4F6)
)

private val LightColors = lightColorScheme(
    primary = NexaBlue,
    secondary = NexaPurple,
    tertiary = NexaCyan
)

@Composable
fun NexaLinkTheme(
    darkTheme: Boolean = isSystemInDarkTheme(),
    content: @Composable () -> Unit
) {
    MaterialTheme(
        colorScheme = if (darkTheme) DarkColors else LightColors,
        content = content
    )
}
