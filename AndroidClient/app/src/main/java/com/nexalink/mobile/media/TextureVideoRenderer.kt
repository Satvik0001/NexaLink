package com.nexalink.mobile.media

import android.content.Context
import android.graphics.SurfaceTexture
import android.util.Log
import android.view.TextureView
import org.webrtc.EglBase
import org.webrtc.EglRenderer
import org.webrtc.GlRectDrawer
import org.webrtc.VideoFrame
import org.webrtc.VideoSink
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Crop-free TextureView-based WebRTC VideoSink.
 * Unlike SurfaceViewRenderer (whose SurfaceFlinger overlay can side-crop on some OEMs),
 * TextureView renders inside Compose's compositor and respects exact aspect-ratio bounds and zoom/pan.
 */
class TextureVideoRenderer(context: Context) : TextureView(context), TextureView.SurfaceTextureListener, VideoSink {
    private val eglRenderer = EglRenderer("NexaLinkTexture")
    private var lastW = 0
    private var lastH = 0
    @Volatile
    private var initialized = false
    @Volatile
    private var loggedFirstFrame = false

    var onFrameResolutionChanged: ((Int, Int) -> Unit)? = null

    init {
        surfaceTextureListener = this
        isOpaque = true
    }

    fun init(sharedContext: EglBase.Context) {
        if (initialized) return
        initialized = true
        eglRenderer.init(sharedContext, EglBase.CONFIG_PLAIN, GlRectDrawer())
        Log.e("NexaLink", "TextureVideoRenderer initialized (isAvailable=$isAvailable, ${width}x${height})")
        if (isAvailable && surfaceTexture != null) {
            eglRenderer.createEglSurface(surfaceTexture!!)
            updateLayoutAspect(width, height)
        }
    }

    fun release() {
        if (!initialized) return
        initialized = false
        eglRenderer.release()
    }

    override fun onFrame(frame: VideoFrame) {
        val w = frame.rotatedWidth
        val h = frame.rotatedHeight
        if (!loggedFirstFrame) {
            loggedFirstFrame = true
            Log.e("NexaLink", "TextureVideoRenderer received FIRST video frame: ${w}x${h}")
        }
        if (w > 0 && h > 0 && (w != lastW || h != lastH)) {
            lastW = w
            lastH = h
            eglRenderer.setLayoutAspectRatio(w.toFloat() / h.toFloat())
            post { onFrameResolutionChanged?.invoke(w, h) }
        }
        eglRenderer.onFrame(frame)
    }

    override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) {
        Log.e("NexaLink", "TextureVideoRenderer surface available: ${width}x${height}, initialized=$initialized")
        if (initialized) {
            eglRenderer.createEglSurface(surface)
        }
        updateLayoutAspect(width, height)
    }

    override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) {
        Log.e("NexaLink", "TextureVideoRenderer size changed: ${width}x${height}")
        updateLayoutAspect(width, height)
    }

    override fun onSurfaceTextureDestroyed(surface: SurfaceTexture): Boolean {
        if (initialized) {
            val latch = CountDownLatch(1)
            eglRenderer.releaseEglSurface { latch.countDown() }
            try {
                latch.await(500, TimeUnit.MILLISECONDS)
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
            }
        }
        return true
    }

    override fun onSurfaceTextureUpdated(surface: SurfaceTexture) {}

    private fun updateLayoutAspect(width: Int, height: Int) {
        if (lastW > 0 && lastH > 0) {
            eglRenderer.setLayoutAspectRatio(lastW.toFloat() / lastH.toFloat())
        } else if (width > 0 && height > 0) {
            eglRenderer.setLayoutAspectRatio(width.toFloat() / height.toFloat())
        }
    }
}
