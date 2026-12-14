package com.nexalink.mobile.media

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.util.Log
import com.nexalink.mobile.network.HotspotDiagnostics
import com.nexalink.mobile.protocol.ControlMessageFactory
import com.nexalink.mobile.protocol.PerformanceStats
import com.nexalink.mobile.protocol.ProtocolConstants
import org.json.JSONObject
import org.webrtc.DataChannel
import org.webrtc.DefaultVideoDecoderFactory
import org.webrtc.DefaultVideoEncoderFactory
import org.webrtc.EglBase
import org.webrtc.IceCandidate
import org.webrtc.MediaConstraints
import org.webrtc.MediaStream
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory
import org.webrtc.RtpReceiver
import org.webrtc.SdpObserver
import org.webrtc.SessionDescription
import org.webrtc.VideoTrack
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicLong

/**
 * Native WebRTC client using stream-webrtc-android (MediaCodec hardware H.264 decoding,
 * Opus low-latency audio, host-only ICE, and encrypted DataChannels).
 */
class WebRtcRemoteClient(private val context: Context) {
    val eglBase: EglBase = EglBase.create()
    private val factory: PeerConnectionFactory
    private var peerConnection: PeerConnection? = null
    private var controlChannel: DataChannel? = null
    private var mouseChannel: DataChannel? = null
    private var activeVideoTrack: VideoTrack? = null
    private var activeRenderer: TextureVideoRenderer? = null
    private var onIceGatheringComplete: (() -> Unit)? = null
    private val mainHandler = Handler(Looper.getMainLooper())
    private val sequence = AtomicLong(1)

    var onLocalIceCandidate: ((IceCandidate) -> Unit)? = null
    var onStatsReceived: ((PerformanceStats) -> Unit)? = null
    var onRemoteVideoReady: ((VideoTrack) -> Unit)? = null
    var onVideoSizeChanged: ((width: Int, height: Int) -> Unit)? = null
    var onConnectionClosed: (() -> Unit)? = null

    init {
        PeerConnectionFactory.initialize(
            PeerConnectionFactory.InitializationOptions.builder(context.applicationContext)
                .createInitializationOptions()
        )
        val factoryOptions = PeerConnectionFactory.Options().apply {
            networkIgnoreMask = 0
            disableNetworkMonitor = true // Bypass ConnectivityManager so Android hotspot interface (wlan2/ap0) is used
        }
        factory = PeerConnectionFactory.builder()
            .setOptions(factoryOptions)
            .setVideoDecoderFactory(DefaultVideoDecoderFactory(eglBase.eglBaseContext))
            .setVideoEncoderFactory(DefaultVideoEncoderFactory(eglBase.eglBaseContext, true, true))
            .createPeerConnectionFactory()
    }

    fun startPeer(
        onAnswerCreated: (sdp: String, dtlsFingerprint: String) -> Unit
    ) {
        val rtcConfig = PeerConnection.RTCConfiguration(emptyList()).apply {
            iceTransportsType = PeerConnection.IceTransportsType.ALL
            sdpSemantics = PeerConnection.SdpSemantics.UNIFIED_PLAN
            tcpCandidatePolicy = PeerConnection.TcpCandidatePolicy.DISABLED
            bundlePolicy = PeerConnection.BundlePolicy.MAXBUNDLE
            candidateNetworkPolicy = PeerConnection.CandidateNetworkPolicy.ALL
        }

        peerConnection = factory.createPeerConnection(rtcConfig, object : PeerConnection.Observer {
            override fun onIceCandidate(candidate: IceCandidate) {
                // Host-only ICE: reject srflx/relay candidates
                if (candidate.sdp.contains("typ host", ignoreCase = true)) {
                    onLocalIceCandidate?.invoke(candidate)
                }
            }

            override fun onDataChannel(dc: DataChannel) {
                Log.e("NexaLink", "DataChannel received: ${dc.label()} state=${dc.state()}")
                when (dc.label()) {
                    ProtocolConstants.CONTROL_RELIABLE_CHANNEL -> controlChannel = dc
                    ProtocolConstants.MOUSE_UNRELIABLE_CHANNEL -> mouseChannel = dc
                    ProtocolConstants.STATS_CHANNEL -> wireStatsChannel(dc)
                }
            }

            override fun onAddTrack(receiver: RtpReceiver?, mediaStreams: Array<out MediaStream>?) {
                val track = receiver?.track() as? VideoTrack ?: return
                Log.e("NexaLink", "Remote VideoTrack added: ${track.id()} enabled=${track.enabled()}")
                activeVideoTrack = track
                mainHandler.post {
                    activeRenderer?.let {
                        track.addSink(it)
                        Log.e("NexaLink", "VideoTrack attached to TextureVideoRenderer")
                    }
                }
                onRemoteVideoReady?.invoke(track)
            }

            override fun onIceConnectionChange(state: PeerConnection.IceConnectionState?) {
                Log.e("NexaLink", "Android ICE state: $state")
                if (state == PeerConnection.IceConnectionState.DISCONNECTED ||
                    state == PeerConnection.IceConnectionState.FAILED ||
                    state == PeerConnection.IceConnectionState.CLOSED
                ) {
                    onConnectionClosed?.invoke()
                }
            }

            override fun onConnectionChange(newState: PeerConnection.PeerConnectionState?) {
                Log.e("NexaLink", "Android PeerConnection state: $newState")
            }

            override fun onSignalingChange(p0: PeerConnection.SignalingState?) {}
            override fun onIceConnectionReceivingChange(p0: Boolean) {}
            override fun onIceGatheringChange(state: PeerConnection.IceGatheringState?) {
                if (state == PeerConnection.IceGatheringState.COMPLETE) {
                    onIceGatheringComplete?.invoke()
                }
            }
            override fun onIceCandidatesRemoved(p0: Array<out IceCandidate>?) {}
            override fun onAddStream(p0: MediaStream?) {}
            override fun onRemoveStream(p0: MediaStream?) {}
            override fun onRenegotiationNeeded() {}
        })
    }

    fun handleOfferAndCreateAnswer(
        offerSdp: String,
        expectedHostDtlsFingerprint: String,
        onAnswer: (answerSdp: String, clientDtlsFp: String) -> Unit
    ) {
        val pc = peerConnection ?: return
        val actualFp = extractDtlsFingerprint(offerSdp)
        if (expectedHostDtlsFingerprint.isNotEmpty() &&
            !actualFp.equals(expectedHostDtlsFingerprint, ignoreCase = true)
        ) {
            onConnectionClosed?.invoke()
            return
        }

        val remoteDesc = SessionDescription(SessionDescription.Type.OFFER, offerSdp)
        pc.setRemoteDescription(SimpleSdpObserver {
            pc.createAnswer(object : SdpObserver by SimpleSdpObserver({}) {
                override fun onCreateSuccess(answer: SessionDescription) {
                    val lock = Any()
                    var sent = false
                    val sendOnce = {
                        synchronized(lock) {
                            if (!sent) {
                                sent = true
                                val rawSdp = pc.localDescription?.description ?: answer.description
                                // Strictly keep ONLY the verified hotspot IPv4 candidate (drop cellular & loopback)
                                val hotspotIp = HotspotDiagnostics.inspectLocalHotspot(context).localHotspotIp
                                val filteredSdp = filterToHotspotCandidates(rawSdp, hotspotIp)
                                onAnswer(filteredSdp, extractDtlsFingerprint(filteredSdp))
                            }
                        }
                    }
                    onIceGatheringComplete = { sendOnce() }
                    pc.setLocalDescription(SimpleSdpObserver {
                        mainHandler.postDelayed({ sendOnce() }, 1200)
                    }, answer)
                }
                override fun onCreateFailure(p0: String?) {
                    Log.e("NexaLink", "createAnswer FAILED: $p0")
                }
            }, MediaConstraints())
        }, remoteDesc)
    }

    fun addRemoteIceCandidate(candidate: String, sdpMid: String, sdpMLineIndex: Int) {
        if (!candidate.contains("typ host", ignoreCase = true)) return
        peerConnection?.addIceCandidate(IceCandidate(sdpMid, sdpMLineIndex, candidate))
    }

    fun attachRenderer(renderer: TextureVideoRenderer) {
        activeRenderer = renderer
        renderer.onFrameResolutionChanged = { w, h ->
            onVideoSizeChanged?.invoke(w, h)
        }
        renderer.init(eglBase.eglBaseContext)
        activeVideoTrack?.let {
            it.addSink(renderer)
            Log.e("NexaLink", "attachRenderer wired existing VideoTrack to TextureVideoRenderer")
        }
    }

    fun detachRenderer(renderer: TextureVideoRenderer) {
        try {
            activeVideoTrack?.removeSink(renderer)
        } catch (_: Exception) {}
        if (activeRenderer === renderer) {
            activeRenderer = null
        }
    }

    private fun filterToHotspotCandidates(sdp: String, hotspotIp: String?): String {
        if (hotspotIp.isNullOrBlank()) return sdp
        val hasHotspotCand = sdp.lines().any { it.trimStart().startsWith("a=candidate:") && it.contains(" $hotspotIp ") }
        if (!hasHotspotCand) return sdp
        val crlf = if (sdp.contains("\r\n")) "\r\n" else "\n"
        return sdp.lines()
            .filter { line ->
                val trimmed = line.trimStart()
                !trimmed.startsWith("a=candidate:") || trimmed.contains(" $hotspotIp ")
            }
            .joinToString(crlf)
    }

    fun sendMouseMove(x: Double, y: Double, dx: Double, dy: Double, isRelative: Boolean) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "mouse_move",
            x = x,
            y = y,
            dx = dx,
            dy = dy,
            isRelative = isRelative
        )
        sendOnChannel(mouseChannel ?: controlChannel, json)
    }

    fun sendMouseButton(button: Int, pressed: Boolean) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "mouse_btn",
            btn = button,
            pressed = pressed
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendScroll(dx: Double, dy: Double) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "mouse_scroll",
            dx = dx,
            dy = dy
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendKeyEvent(vk: Int, pressed: Boolean) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "key_event",
            vk = vk,
            pressed = pressed
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendUnicodeText(text: String) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "text_input",
            text = text
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendMediaCommand(action: String) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "media_cmd",
            action = action
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendQualityChange(profileCode: Int) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "quality_change",
            intVal = profileCode
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendMusicMode(enabled: Boolean) {
        val json = ControlMessageFactory.buildJson(
            seq = sequence.getAndIncrement(),
            type = "music_mode",
            boolVal = enabled
        )
        sendOnChannel(controlChannel, json)
    }

    fun sendDisconnect() {
        val json = ControlMessageFactory.buildJson(seq = sequence.getAndIncrement(), type = "disconnect")
        sendOnChannel(controlChannel, json)
    }

    private fun sendOnChannel(channel: DataChannel?, json: String) {
        val dc = channel ?: return
        if (dc.state() != DataChannel.State.OPEN) return
        val bytes = json.toByteArray(Charsets.UTF_8)
        if (bytes.size > ProtocolConstants.MAX_CONTROL_BYTES) return
        dc.send(DataChannel.Buffer(ByteBuffer.wrap(bytes), false))
    }

    private fun wireStatsChannel(dc: DataChannel) {
        dc.registerObserver(object : DataChannel.Observer {
            override fun onBufferedAmountChange(p0: Long) {}
            override fun onStateChange() {}
            override fun onMessage(buffer: DataChannel.Buffer) {
                val bytes = ByteArray(buffer.data.remaining())
                buffer.data.get(bytes)
                try {
                    val obj = JSONObject(String(bytes, Charsets.UTF_8))
                    onStatsReceived?.invoke(
                        PerformanceStats(
                            fps = obj.optDouble("fps", 0.0),
                            videoBitrateKbps = obj.optDouble("videoBitrateKbps", 0.0),
                            audioBitrateKbps = obj.optDouble("audioBitrateKbps", 0.0),
                            width = obj.optInt("width", 0),
                            height = obj.optInt("height", 0),
                            measuredEncodeMs = obj.optDouble("encodeMs", 0.0),
                            measuredRttMs = obj.optDouble("rttMs", 0.0),
                            packetLossPct = obj.optDouble("packetLossPct", 0.0),
                            bleLeaseHealthy = obj.optBoolean("bleLeaseHealthy", false),
                            bleLeaseRemainingMs = obj.optLong("bleLeaseRemainingMs", 0L)
                        )
                    )
                } catch (_: Exception) {}
            }
        })
    }

    private fun extractDtlsFingerprint(sdp: String): String {
        return sdp.lines()
            .firstOrNull { it.trim().startsWith("a=fingerprint:", ignoreCase = true) }
            ?.substringAfter("a=fingerprint:")
            ?.trim()
            ?: ""
    }

    fun close() {
        activeRenderer?.let { detachRenderer(it) }
        activeVideoTrack = null
        controlChannel?.close()
        mouseChannel?.close()
        peerConnection?.close()
        peerConnection = null
    }

    private open class SimpleSdpObserver(private val onSetSuccessCb: () -> Unit) : SdpObserver {
        override fun onCreateSuccess(p0: SessionDescription) {}
        override fun onSetSuccess() = onSetSuccessCb()
        override fun onCreateFailure(p0: String?) { Log.e("NexaLink", "SDP onCreateFailure: $p0") }
        override fun onSetFailure(p0: String?) { Log.e("NexaLink", "SDP onSetFailure: $p0") }
    }
}
