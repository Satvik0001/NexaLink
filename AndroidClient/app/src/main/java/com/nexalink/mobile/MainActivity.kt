package com.nexalink.mobile

import android.Manifest
import android.bluetooth.BluetoothManager
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.util.Base64
import android.util.Log
import android.view.WindowManager
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.*
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.fragment.app.FragmentActivity
import androidx.lifecycle.lifecycleScope
import com.nexalink.mobile.media.WebRtcRemoteClient
import com.nexalink.mobile.network.HotspotDiagnostics
import com.nexalink.mobile.network.MtlsSignalingClient
import com.nexalink.mobile.protocol.PairingQrPayload
import com.nexalink.mobile.protocol.PerformanceStats
import com.nexalink.mobile.security.AndroidIdentityManager
import com.nexalink.mobile.security.BleAuthGattServer
import com.nexalink.mobile.security.PairedHostRecord
import com.nexalink.mobile.ui.screens.HomeScreen
import com.nexalink.mobile.ui.screens.QrScannerScreen
import com.nexalink.mobile.ui.screens.RemoteDesktopScreen
import com.nexalink.mobile.ui.theme.NexaLinkTheme
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.security.SecureRandom

class MainActivity : FragmentActivity() {
    private lateinit var identity: AndroidIdentityManager
    private lateinit var bleServer: BleAuthGattServer
    private lateinit var webRtcClient: WebRtcRemoteClient
    private val signalingClient by lazy { MtlsSignalingClient(identity) }

    private var screenState by mutableStateOf("home") // home | qr | remote
    private var statusMessage by mutableStateOf("Ready")
    private var pendingSasCode by mutableStateOf<String?>(null)
    private var pairingStatus by mutableStateOf("Point camera at NexaLink Host QR code")
    private var currentStats by mutableStateOf(PerformanceStats())

    private val cameraPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            pendingSasCode = null
            pairingStatus = "Point camera at NexaLink Host QR code"
            screenState = "qr"
        } else {
            statusMessage = "Camera permission is required only to scan the pairing QR code."
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()

        identity = AndroidIdentityManager(this)
        bleServer = BleAuthGattServer(this, identity)
        webRtcClient = WebRtcRemoteClient(this)
        webRtcClient.onStatsReceived = { currentStats = it }
        webRtcClient.onConnectionClosed = {
            runOnUiThread {
                bleServer.stop()
                signalingClient.close()
                screenState = "home"
                statusMessage = "Session terminated."
            }
        }

        requestBluetoothPermissionsIfNeeded()

        setContent {
            NexaLinkTheme {
                var pairedHost by remember { mutableStateOf(identity.getPairedHost()) }
                var hotspotReport by remember { mutableStateOf(HotspotDiagnostics.inspectLocalHotspot(this)) }
                val btReady = isBluetoothEnabled()

                LaunchedEffect(screenState) {
                    val controller = WindowCompat.getInsetsController(window, window.decorView)
                    if (screenState == "remote") {
                        requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                        controller.systemBarsBehavior =
                            WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                        controller.hide(WindowInsetsCompat.Type.systemBars())
                    } else {
                        requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                        window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                        controller.show(WindowInsetsCompat.Type.systemBars())
                    }
                }

                when (screenState) {
                    "home" -> HomeScreen(
                        pairedHost = pairedHost,
                        hotspotReport = hotspotReport,
                        isBluetoothReady = btReady,
                        statusMessage = statusMessage,
                        onScanQrClick = { launchQrScanner() },
                        onConnectClick = {
                            val host = pairedHost ?: return@HomeScreen
                            identity.authenticateBiometric(
                                activity = this,
                                onSuccess = { startRemoteSession(host) },
                                onFailure = { err -> statusMessage = err }
                            )
                        },
                        onRunDiagnosticsClick = {
                            hotspotReport = HotspotDiagnostics.inspectLocalHotspot(this)
                            val host = pairedHost
                            if (host != null) {
                                lifecycleScope.launch {
                                    val res = HotspotDiagnostics.probeHostConnectivity(host.hostIp, host.port)
                                    statusMessage = res.fold(
                                        onSuccess = { rtt -> "Hotspot TCP reachable (${rtt}ms)." },
                                        onFailure = { it.message ?: "Hotspot probe failed." }
                                    )
                                }
                            }
                        },
                        onForgetHostClick = {
                            identity.clearPairedHost()
                            pairedHost = null
                            statusMessage = "Trusted laptop removed."
                        }
                    )

                    "qr" -> QrScannerScreen(
                        sasCode = pendingSasCode,
                        pairingStatus = pairingStatus,
                        onQrScanned = { qr -> performQrPairing(qr) { pairedHost = identity.getPairedHost() } },
                        onCancel = { screenState = "home" }
                    )

                    "remote" -> RemoteDesktopScreen(
                        webRtcClient = webRtcClient,
                        stats = currentStats,
                        onDisconnect = {
                            webRtcClient.sendDisconnect()
                            bleServer.stop()
                            signalingClient.close()
                            webRtcClient.close()
                            screenState = "home"
                        }
                    )
                }
            }
        }
    }

    private fun launchQrScanner() {
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            pendingSasCode = null
            pairingStatus = "Point camera at NexaLink Host QR code"
            screenState = "qr"
        } else {
            cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
        }
    }

    private fun performQrPairing(qr: PairingQrPayload, onPaired: () -> Unit) {
        lifecycleScope.launch {
            pairingStatus = "Connecting over local mTLS 1.3..."
            val conn = signalingClient.connect(qr.hostIp, qr.port, qr.hostPubKeySpkiBase64)
            if (conn.isFailure) {
                pairingStatus = "Connection failed: ${conn.exceptionOrNull()?.message}"
                return@launch
            }

            val clientNonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
            val sas = identity.computeSasCode(qr.hostPubKeySpkiBase64, clientNonce, qr.oneTimeTokenBase64)
            pendingSasCode = sas
            pairingStatus = "Confirm code $sas on your Windows laptop..."

            val req = JSONObject().apply {
                put("deviceId", identity.deviceId)
                put("deviceName", Build.MODEL)
                put("clientPubKey", identity.getPublicKeySpkiBase64())
                put("token", qr.oneTimeTokenBase64)
                put("clientNonce", Base64.encodeToString(clientNonce, Base64.NO_WRAP))
            }
            signalingClient.sendEnvelope("pair_request", "", req)

            val resp = signalingClient.readEnvelope()
            signalingClient.close()
            if (resp != null) {
                val payload = JSONObject(resp.getString("payload"))
                if (payload.optBoolean("accepted", false)) {
                    identity.savePairedHost(
                        PairedHostRecord(
                            hostName = qr.hostName,
                            hostIp = qr.hostIp,
                            port = qr.port,
                            hostFingerprint = qr.hostFingerprint,
                            hostPubKeySpkiBase64 = qr.hostPubKeySpkiBase64,
                            lastConnectedUtcMs = System.currentTimeMillis()
                        )
                    )
                    onPaired()
                    statusMessage = "Paired with ${qr.hostName}"
                    screenState = "home"
                    return@launch
                }
                pairingStatus = payload.optString("reason", "Pairing rejected.")
            } else {
                pairingStatus = "No response from Windows host."
            }
        }
    }

    private fun startRemoteSession(host: PairedHostRecord) {
        lifecycleScope.launch {
            try {
                statusMessage = "Starting BLE authorization & mTLS 1.3..."
                if (!bleServer.start()) {
                    statusMessage = "Failed to start Bluetooth LE GATT server."
                    return@launch
                }

                val conn = signalingClient.connect(host.hostIp, host.port, host.hostPubKeySpkiBase64)
                if (conn.isFailure) {
                    bleServer.stop()
                    statusMessage = "Host unreachable: ${conn.exceptionOrNull()?.message}"
                    return@launch
                }

                val localDtlsFp = ""
                webRtcClient.startPeer { _, _ -> }

                val hello = JSONObject().apply {
                    put("deviceId", identity.deviceId)
                    put("dtlsFingerprint", localDtlsFp)
                    put("biometricVerified", true)
                }
                signalingClient.sendEnvelope("session_hello", "", hello)

                val authChallengeEnv = signalingClient.readEnvelope()
                if (authChallengeEnv == null) {
                    bleServer.stop()
                    signalingClient.close()
                    statusMessage = "Host closed connection during session hello."
                    return@launch
                }
                val challengeJson = JSONObject(authChallengeEnv.getString("payload"))
                val sessionId = challengeJson.getString("sessionId")
                val challengeBytes = Base64.decode(challengeJson.getString("challenge"), Base64.DEFAULT)
                val hostDtlsFp = challengeJson.getString("hostDtlsFingerprint")

                bleServer.bindToSession(sessionId)
                val sig = identity.signData(challengeBytes)
                signalingClient.sendEnvelope(
                    "session_auth_response",
                    sessionId,
                    JSONObject().apply {
                        put("sessionId", sessionId)
                        put("signature", Base64.encodeToString(sig, Base64.NO_WRAP))
                    }
                )

                statusMessage = "Verifying BLE & waiting for Windows approval..."
                val nextEnv = signalingClient.readEnvelope()
                if (nextEnv == null) {
                    bleServer.stop()
                    signalingClient.close()
                    statusMessage = "Host closed connection (check Windows BLE/approval log)."
                    return@launch
                }
                if (nextEnv.getString("type") == "webrtc_offer") {
                    val offerObj = JSONObject(nextEnv.getString("payload"))
                    val offerSdp = offerObj.getString("sdp")
                    webRtcClient.handleOfferAndCreateAnswer(offerSdp, hostDtlsFp) { answerSdp, clientDtlsFp ->
                        lifecycleScope.launch {
                            try {
                                signalingClient.sendEnvelope(
                                    "webrtc_answer",
                                    sessionId,
                                    JSONObject().apply {
                                        put("sdp", answerSdp)
                                        put("sdpType", "answer")
                                        put("dtlsFingerprint", clientDtlsFp)
                                    }
                                )
                                Log.e("NexaLink", "webrtc_answer flushed to signaling socket")
                            } catch (e: Exception) {
                                Log.e("NexaLink", "Failed to send webrtc_answer: ${e.javaClass.simpleName}: ${e.message}")
                            }
                        }
                    }
                    // All Android host ICE candidates are bundled directly inside answerSdp
                    webRtcClient.onLocalIceCandidate = null
                    screenState = "remote"

                    // Continue reading remote ICE candidates or termination messages from Windows
                    while (screenState == "remote") {
                        val env = signalingClient.readEnvelope() ?: break
                        when (env.getString("type")) {
                            "webrtc_ice" -> {
                                val ice = JSONObject(env.getString("payload"))
                                webRtcClient.addRemoteIceCandidate(
                                    ice.getString("candidate"),
                                    ice.optString("sdpMid", "0"),
                                    ice.optInt("sdpMLineIndex", 0)
                                )
                            }
                            "session_terminate" -> {
                                break
                            }
                        }
                    }
                    if (screenState == "remote") {
                        bleServer.stop()
                        signalingClient.close()
                        webRtcClient.close()
                        screenState = "home"
                        statusMessage = "Session ended by Windows host."
                    }
                } else {
                    bleServer.stop()
                    signalingClient.close()
                    statusMessage = "Session rejected by Windows host."
                }
            } catch (e: Exception) {
                bleServer.stop()
                signalingClient.close()
                statusMessage = "Session error: ${e.message}"
            }
        }
    }

    private fun isBluetoothEnabled(): Boolean {
        val bt = getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
        return bt?.adapter?.isEnabled == true
    }

    private fun requestBluetoothPermissionsIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val needed = arrayOf(
                Manifest.permission.BLUETOOTH_CONNECT,
                Manifest.permission.BLUETOOTH_ADVERTISE,
                Manifest.permission.BLUETOOTH_SCAN
            ).filter { ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED }
            if (needed.isNotEmpty()) {
                requestPermissions(needed.toTypedArray(), 1001)
            }
        }
    }

    override fun onPause() {
        super.onPause()
        // Respect Android battery/backgrounding: release held inputs if backgrounded during remote session
        if (screenState == "remote") {
            webRtcClient.sendDisconnect()
            bleServer.stop()
            signalingClient.close()
            webRtcClient.close()
            screenState = "home"
            statusMessage = "Session paused/closed when app left foreground."
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        bleServer.stop()
        signalingClient.close()
        webRtcClient.close()
    }
}
