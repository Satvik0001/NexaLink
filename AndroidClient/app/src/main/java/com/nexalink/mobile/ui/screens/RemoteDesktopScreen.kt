package com.nexalink.mobile.ui.screens

import android.app.Activity
import android.content.pm.ActivityInfo
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculatePan
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.VolumeDown
import androidx.compose.material.icons.automirrored.filled.VolumeOff
import androidx.compose.material.icons.automirrored.filled.VolumeUp
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import com.nexalink.mobile.media.TextureVideoRenderer
import com.nexalink.mobile.media.WebRtcRemoteClient
import com.nexalink.mobile.protocol.MouseMode
import com.nexalink.mobile.protocol.PerformanceStats
import com.nexalink.mobile.protocol.QualityProfile
import com.nexalink.mobile.ui.theme.*
import kotlin.math.hypot
import kotlin.math.roundToInt

@Composable
fun RemoteDesktopScreen(
    webRtcClient: WebRtcRemoteClient,
    stats: PerformanceStats,
    onDisconnect: () -> Unit
) {
    val context = LocalContext.current
    val activity = context as? Activity
    val haptics = LocalHapticFeedback.current

    // Default to Laptop-Style Trackpad, 60fps Performance & Widescreen ("more width, comfortable height")
    var mouseMode by remember { mutableStateOf(MouseMode.VirtualTrackpad) }
    var dragLocked by remember { mutableStateOf(false) }
    var isLandscape by remember { mutableStateOf(true) }
    var viewportMode by remember { mutableIntStateOf(0) } // 0 = Wide (more width, lower height), 1 = Exact 16:9 Fit, 2 = Full Screen
    var showToolbar by remember { mutableStateOf(false) }
    var showStatsOverlay by remember { mutableStateOf(false) }
    var showKeyboardBar by remember { mutableStateOf(false) }
    var showUnityBar by remember { mutableStateOf(false) }
    var showMediaSheet by remember { mutableStateOf(false) }
    var musicMode by remember { mutableStateOf(false) }
    var quality by remember { mutableStateOf(QualityProfile.Performance) }
    var modeHintText by remember { mutableStateOf<String?>(null) }

    LaunchedEffect(modeHintText) {
        if (modeHintText != null) {
            kotlinx.coroutines.delay(1800)
            modeHintText = null
        }
    }

    var zoomScale by remember { mutableFloatStateOf(1f) }
    var panX by remember { mutableFloatStateOf(0f) }
    var panY by remember { mutableFloatStateOf(0f) }
    var viewportSize by remember { mutableStateOf(IntSize(1, 1)) }
    var toolbarOffsetX by remember { mutableFloatStateOf(20f) }
    var toolbarOffsetY by remember { mutableFloatStateOf(28f) }

    var imeText by remember { mutableStateOf("") }
    var ctrlHeld by remember { mutableStateOf(false) }
    var altHeld by remember { mutableStateOf(false) }
    var shiftHeld by remember { mutableStateOf(false) }

    var lastTapTimeMs by remember { mutableLongStateOf(0L) }
    var videoWidth by remember { mutableIntStateOf(if (stats.width > 0) stats.width else 16) }
    var videoHeight by remember { mutableIntStateOf(if (stats.height > 0) stats.height else 9) }

    LaunchedEffect(stats.width, stats.height) {
        if (stats.width > 0 && stats.height > 0) {
            videoWidth = stats.width
            videoHeight = stats.height
        }
    }

    LaunchedEffect(webRtcClient) {
        webRtcClient.onVideoSizeChanged = { w, h ->
            videoWidth = w
            videoHeight = h
        }
    }

    val videoAspect = (videoWidth.toFloat() / videoHeight.coerceAtLeast(1).toFloat()).coerceIn(0.5f, 3.5f)

    LaunchedEffect(isLandscape) {
        activity?.requestedOrientation = if (isLandscape) {
            ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        } else {
            ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
        }
    }

    DisposableEffect(Unit) {
        onDispose {
            activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
        }
    }

    BoxWithConstraints(
        modifier = Modifier
            .fillMaxSize()
            .background(Color(0xFF07090E))
            .onSizeChanged { viewportSize = it }
            .pointerInput(mouseMode, dragLocked, zoomScale) {
                awaitEachGesture {
                    val firstDown = awaitFirstDown(requireUnconsumed = false)
                    val downTimeMs = System.currentTimeMillis()
                    var totalMove = 0f
                    var maxPointers = 1
                    var moved = false
                    var longPressTriggered = false
                    var accumDx = 0f
                    var accumDy = 0f

                    while (true) {
                        val event = awaitPointerEvent()
                        val pressedCount = event.changes.count { it.pressed }
                        if (pressedCount > maxPointers) maxPointers = pressedCount

                        if (pressedCount == 0) {
                            val elapsed = System.currentTimeMillis() - downTimeMs
                            if (!moved && !longPressTriggered && elapsed < 260) {
                                if (maxPointers >= 2) {
                                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    webRtcClient.sendMouseButton(1, true)
                                    webRtcClient.sendMouseButton(1, false)
                                } else {
                                    if (mouseMode == MouseMode.DirectTouch) {
                                        val nx = (firstDown.position.x / viewportSize.width.coerceAtLeast(1)).toDouble()
                                        val ny = (firstDown.position.y / viewportSize.height.coerceAtLeast(1)).toDouble()
                                        webRtcClient.sendMouseMove(nx, ny, 0.0, 0.0, isRelative = false)
                                    }
                                    val now = System.currentTimeMillis()
                                    if (now - lastTapTimeMs < 300) {
                                        webRtcClient.sendMouseButton(0, true)
                                        webRtcClient.sendMouseButton(0, false)
                                        lastTapTimeMs = 0L
                                    } else {
                                        webRtcClient.sendMouseButton(0, true)
                                        webRtcClient.sendMouseButton(0, false)
                                        lastTapTimeMs = now
                                    }
                                }
                            }
                            break
                        }

                        if (pressedCount == 1 && maxPointers == 1) {
                            val change = event.changes.first()
                            val delta = change.position - change.previousPosition
                            val dist = hypot(delta.x, delta.y)
                            totalMove += dist
                            if (totalMove > 4f) moved = true

                            if (!moved && !longPressTriggered &&
                                System.currentTimeMillis() - downTimeMs > 460
                            ) {
                                longPressTriggered = true
                                haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                                if (mouseMode == MouseMode.DirectTouch) {
                                    val nx = (firstDown.position.x / viewportSize.width.coerceAtLeast(1)).toDouble()
                                    val ny = (firstDown.position.y / viewportSize.height.coerceAtLeast(1)).toDouble()
                                    webRtcClient.sendMouseMove(nx, ny, 0.0, 0.0, isRelative = false)
                                }
                                webRtcClient.sendMouseButton(1, true)
                                webRtcClient.sendMouseButton(1, false)
                            }

                            if (moved && dist > 0.2f) {
                                change.consume()
                                if (mouseMode == MouseMode.VirtualTrackpad) {
                                    val speedBoost = (1.35f + (dist / 18f).coerceAtMost(2.2f))
                                    accumDx += delta.x * speedBoost
                                    accumDy += delta.y * speedBoost
                                    val sendDx = accumDx.toInt()
                                    val sendDy = accumDy.toInt()
                                    if (sendDx != 0 || sendDy != 0) {
                                        accumDx -= sendDx
                                        accumDy -= sendDy
                                        webRtcClient.sendMouseMove(0.0, 0.0, sendDx.toDouble(), sendDy.toDouble(), isRelative = true)
                                    }
                                } else {
                                    val nx = (change.position.x / viewportSize.width.coerceAtLeast(1)).toDouble()
                                    val ny = (change.position.y / viewportSize.height.coerceAtLeast(1)).toDouble()
                                    webRtcClient.sendMouseMove(nx, ny, 0.0, 0.0, isRelative = false)
                                }
                            }
                        } else if (pressedCount >= 2) {
                            val zoom = event.calculateZoom()
                            val pan = event.calculatePan()
                            if (zoom !in 0.985f..1.015f) {
                                zoomScale = (zoomScale * zoom).coerceIn(1f, 4f)
                                if (zoomScale <= 1.02f) {
                                    panX = 0f
                                    panY = 0f
                                }
                                moved = true
                            } else if (hypot(pan.x, pan.y) > 2f) {
                                moved = true
                                if (zoomScale > 1.05f) {
                                    panX += pan.x
                                    panY += pan.y
                                } else {
                                    webRtcClient.sendScroll(
                                        dx = (-pan.x * 2.5f).toDouble(),
                                        dy = (pan.y * 3.0f).toDouble()
                                    )
                                }
                            }
                            event.changes.forEach { it.consume() }
                        }
                    }
                }
            }
    ) {
        val containerAspect = (maxWidth.value / maxHeight.value.coerceAtLeast(1f))
        val isolationBoxModifier = if (!isLandscape || containerAspect <= videoAspect) {
            Modifier.fillMaxWidth(0.98f).aspectRatio(videoAspect)
        } else {
            when (viewportMode) {
                0 -> Modifier.fillMaxWidth(0.96f).fillMaxHeight(0.84f) // Wider horizontal span, reduced vertical height
                1 -> Modifier.fillMaxHeight(0.92f).aspectRatio(videoAspect) // Strict 16:9 Fit with comfortable margin
                else -> Modifier.fillMaxWidth(0.99f).fillMaxHeight(0.96f) // Edge-to-edge full screen
            }
        }

        // Dedicated Isolated Windows Desktop Viewport (exact aspect ratio, zero side/top/bottom cropping)
        if (!musicMode) {
            Box(
                modifier = Modifier
                    .align(Alignment.Center)
                    .then(isolationBoxModifier)
                    .clipToBounds()
                    .background(Color.Black)
                    .border(1.dp, NexaCyan.copy(alpha = 0.28f), RoundedCornerShape(2.dp))
                    .graphicsLayer(
                        scaleX = zoomScale,
                        scaleY = zoomScale,
                        translationX = panX,
                        translationY = panY
                    )
            ) {
                AndroidView(
                    factory = { ctx ->
                        TextureVideoRenderer(ctx).also { renderer ->
                            webRtcClient.attachRenderer(renderer)
                        }
                    },
                    onRelease = { renderer ->
                        webRtcClient.detachRenderer(renderer)
                        renderer.release()
                    },
                    modifier = Modifier.fillMaxSize()
                )
            }
        } else {
            Column(
                modifier = Modifier.align(Alignment.Center),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Icon(Icons.Default.MusicNote, contentDescription = null, tint = NexaCyan, modifier = Modifier.size(64.dp))
                Text("Music Mode Active (Video Paused)", color = Color.White, fontWeight = FontWeight.Bold)
                Text("Audio & Media Controls Active", color = Color.White.copy(alpha = 0.7f))
            }
        }

        // Subtle Drag-Lock indicator pill when dragging
        if (dragLocked) {
            Surface(
                color = NexaBlue.copy(alpha = 0.9f),
                shape = RoundedCornerShape(16.dp),
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(14.dp)
            ) {
                Text(
                    "Dragging (tap Drag to release)",
                    color = Color.White,
                    style = MaterialTheme.typography.labelSmall,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                )
            }
        }

        modeHintText?.let { hint ->
            Surface(
                color = NexaDarkCard.copy(alpha = 0.92f),
                shape = RoundedCornerShape(18.dp),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .padding(bottom = 18.dp)
                    .border(1.dp, NexaCyan.copy(alpha = 0.45f), RoundedCornerShape(18.dp))
            ) {
                Text(
                    hint,
                    color = Color.White,
                    style = MaterialTheme.typography.labelMedium,
                    modifier = Modifier.padding(horizontal = 14.dp, vertical = 8.dp)
                )
            }
        }

        // Optional Compact Measured Stats Overlay
        if (showStatsOverlay) {
            Surface(
                color = Color.Black.copy(alpha = 0.72f),
                shape = RoundedCornerShape(10.dp),
                modifier = Modifier
                    .align(Alignment.TopStart)
                    .padding(14.dp)
            ) {
                Column(modifier = Modifier.padding(10.dp)) {
                    Text("Live Telemetry", color = NexaCyan, fontWeight = FontWeight.Bold, style = MaterialTheme.typography.labelMedium)
                    Text("${stats.width}x${stats.height} @ ${"%.1f".format(stats.fps)} FPS", color = Color.White, style = MaterialTheme.typography.bodySmall)
                    Text("Enc: ${stats.measuredEncodeMs} ms | BLE: ${if (stats.bleLeaseHealthy) "OK" else "WAIT"}", color = if (stats.bleLeaseHealthy) NexaGreen else NexaCyan, style = MaterialTheme.typography.bodySmall)
                }
            }
        }

        // Sleek Repositionable Glass Floating Pill Toolbar
        Surface(
            color = NexaDarkSurface.copy(alpha = 0.86f),
            shape = RoundedCornerShape(28.dp),
            modifier = Modifier
                .offset { IntOffset(toolbarOffsetX.roundToInt(), toolbarOffsetY.roundToInt()) }
                .border(1.dp, NexaCyan.copy(alpha = 0.35f), RoundedCornerShape(28.dp))
                .pointerInput(Unit) {
                    detectDragGestures { change, dragAmount ->
                        change.consume()
                        toolbarOffsetX += dragAmount.x
                        toolbarOffsetY += dragAmount.y
                    }
                }
        ) {
            Row(
                modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                IconButton(onClick = { showToolbar = !showToolbar }, modifier = Modifier.size(38.dp)) {
                    Icon(if (showToolbar) Icons.Default.ChevronLeft else Icons.Default.Tune, contentDescription = "Menu", tint = NexaCyan, modifier = Modifier.size(20.dp))
                }
                if (showToolbar) {
                    IconButton(onClick = {
                        mouseMode = if (mouseMode == MouseMode.VirtualTrackpad) MouseMode.DirectTouch else MouseMode.VirtualTrackpad
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(
                            if (mouseMode == MouseMode.VirtualTrackpad) Icons.Default.Mouse else Icons.Default.TouchApp,
                            contentDescription = "Trackpad/Touch",
                            tint = if (mouseMode == MouseMode.VirtualTrackpad) NexaCyan else Color.White,
                            modifier = Modifier.size(20.dp)
                        )
                    }
                    IconButton(onClick = {
                        dragLocked = !dragLocked
                        webRtcClient.sendMouseButton(0, dragLocked)
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.PanTool, contentDescription = "Drag Lock", tint = if (dragLocked) NexaBlue else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = { showKeyboardBar = !showKeyboardBar }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.Keyboard, contentDescription = "Keyboard", tint = if (showKeyboardBar) NexaCyan else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = {
                        isLandscape = !isLandscape
                        activity?.requestedOrientation = if (isLandscape) {
                            ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                        } else {
                            ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                        }
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.ScreenRotation, contentDescription = "Rotate Screen", tint = if (isLandscape) NexaCyan else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = {
                        musicMode = !musicMode
                        webRtcClient.sendMusicMode(musicMode)
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.MusicNote, contentDescription = "Music Mode", tint = if (musicMode) NexaCyan else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = { showUnityBar = !showUnityBar }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.ViewInAr, contentDescription = "Unity Mode", tint = if (showUnityBar) NexaPurple else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = { showMediaSheet = !showMediaSheet }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.PlayCircle, contentDescription = "Media Remote", tint = Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = { showStatsOverlay = !showStatsOverlay }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.Speed, contentDescription = "Stats", tint = if (showStatsOverlay) NexaGreen else Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = {
                        viewportMode = (viewportMode + 1) % 3
                        modeHintText = when (viewportMode) {
                            0 -> "Viewport: Wide (Full Width)"
                            1 -> "Viewport: Exact 16:9"
                            else -> "Viewport: Full Screen"
                        }
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.AspectRatio, contentDescription = "Viewport Size", tint = NexaCyan, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = {
                        val next = QualityProfile.entries[(quality.ordinal + 1) % QualityProfile.entries.size]
                        quality = next
                        webRtcClient.sendQualityChange(next.code)
                        modeHintText = "Quality: ${next.label}"
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.Hd, contentDescription = "Quality", tint = Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(onClick = {
                        if (dragLocked) {
                            dragLocked = false
                            webRtcClient.sendMouseButton(0, false)
                        }
                        webRtcClient.sendDisconnect()
                        onDisconnect()
                    }, modifier = Modifier.size(38.dp)) {
                        Icon(Icons.Default.PowerSettingsNew, contentDescription = "Disconnect", tint = NexaRed, modifier = Modifier.size(20.dp))
                    }
                }
            }
        }

        // Expandable Special-Key & IME Keyboard Toolbar
        if (showKeyboardBar) {
            Surface(
                color = NexaDarkSurface.copy(alpha = 0.94f),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .fillMaxWidth()
            ) {
                Column(modifier = Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        FilterChip(selected = ctrlHeld, onClick = {
                            ctrlHeld = !ctrlHeld
                            webRtcClient.sendKeyEvent(0x11, ctrlHeld)
                        }, label = { Text("Ctrl") })
                        FilterChip(selected = altHeld, onClick = {
                            altHeld = !altHeld
                            webRtcClient.sendKeyEvent(0x12, altHeld)
                        }, label = { Text("Alt") })
                        FilterChip(selected = shiftHeld, onClick = {
                            shiftHeld = !shiftHeld
                            webRtcClient.sendKeyEvent(0x10, shiftHeld)
                        }, label = { Text("Shift") })
                        AssistChip(onClick = { tapKey(webRtcClient, 0x1B) }, label = { Text("Esc") })
                        AssistChip(onClick = { tapKey(webRtcClient, 0x09) }, label = { Text("Tab") })
                        AssistChip(onClick = { tapKey(webRtcClient, 0x0D) }, label = { Text("Enter") })
                    }
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = imeText,
                            onValueChange = { imeText = it },
                            placeholder = { Text("Type text to send...") },
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        Button(onClick = {
                            if (imeText.isNotEmpty()) {
                                webRtcClient.sendUnicodeText(imeText)
                                imeText = ""
                            }
                        }) { Text("Send") }
                    }
                }
            }
        }

        // Unity Editor Control Mode Overlay
        if (showUnityBar) {
            Surface(
                color = NexaDarkCard,
                shape = RoundedCornerShape(14.dp),
                modifier = Modifier
                    .align(Alignment.CenterEnd)
                    .padding(12.dp)
            ) {
                Column(modifier = Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text("Unity Editor", color = NexaPurple, fontWeight = FontWeight.Bold, style = MaterialTheme.typography.labelMedium)
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        SmallBtn("Q") { tapKey(webRtcClient, 0x51) }
                        SmallBtn("W") { tapKey(webRtcClient, 0x57) }
                        SmallBtn("E") { tapKey(webRtcClient, 0x45) }
                        SmallBtn("R") { tapKey(webRtcClient, 0x52) }
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        SmallBtn("A") { tapKey(webRtcClient, 0x41) }
                        SmallBtn("S") { tapKey(webRtcClient, 0x53) }
                        SmallBtn("D") { tapKey(webRtcClient, 0x44) }
                        SmallBtn("F") { tapKey(webRtcClient, 0x46) }
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        SmallBtn("Play") {
                            webRtcClient.sendKeyEvent(0x11, true)
                            tapKey(webRtcClient, 0x50)
                            webRtcClient.sendKeyEvent(0x11, false)
                        }
                        SmallBtn("Save") {
                            webRtcClient.sendKeyEvent(0x11, true)
                            tapKey(webRtcClient, 0x53)
                            webRtcClient.sendKeyEvent(0x11, false)
                        }
                    }
                }
            }
        }

        // Media Remote Controls Sheet
        if (showMediaSheet) {
            Surface(
                color = NexaDarkCard,
                shape = RoundedCornerShape(16.dp),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .padding(16.dp)
            ) {
                Row(modifier = Modifier.padding(12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    IconButton(onClick = { webRtcClient.sendMediaCommand("prev") }) { Icon(Icons.Default.SkipPrevious, null, tint = Color.White) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("play_pause") }) { Icon(Icons.Default.PlayArrow, null, tint = NexaCyan) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("next") }) { Icon(Icons.Default.SkipNext, null, tint = Color.White) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("vol_down") }) { Icon(Icons.AutoMirrored.Filled.VolumeDown, null, tint = Color.White) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("vol_up") }) { Icon(Icons.AutoMirrored.Filled.VolumeUp, null, tint = Color.White) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("mute") }) { Icon(Icons.AutoMirrored.Filled.VolumeOff, null, tint = Color.White) }
                    IconButton(onClick = { webRtcClient.sendMediaCommand("fullscreen") }) { Icon(Icons.Default.Fullscreen, null, tint = Color.White) }
                }
            }
        }
    }
}

private fun tapKey(client: WebRtcRemoteClient, vk: Int) {
    client.sendKeyEvent(vk, true)
    client.sendKeyEvent(vk, false)
}

@Composable
private fun SmallBtn(label: String, onClick: () -> Unit) {
    OutlinedButton(onClick = onClick, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 4.dp)) {
        Text(label, style = MaterialTheme.typography.labelSmall, color = Color.White)
    }
}
