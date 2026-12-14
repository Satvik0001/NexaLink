package com.nexalink.mobile.protocol

import org.json.JSONObject
import java.util.UUID

object ProtocolConstants {
    const val PROTOCOL_VERSION = 1
    const val DEFAULT_SIGNALING_PORT = 47890
    const val CONNECTIVITY_POC_PORT = 47891
    const val MAX_SIGNALING_BYTES = 64 * 1024
    const val MAX_CONTROL_BYTES = 4 * 1024
    const val MAX_CLIPBOARD_BYTES = 16 * 1024

    val BLE_SERVICE_UUID: UUID = UUID.fromString("7E3B1000-4A9D-4F1E-9C82-1A2B3C4D5E00")
    val BLE_CHALLENGE_CHAR_UUID: UUID = UUID.fromString("7E3B1001-4A9D-4F1E-9C82-1A2B3C4D5E01")
    val BLE_RESPONSE_CHAR_UUID: UUID = UUID.fromString("7E3B1002-4A9D-4F1E-9C82-1A2B3C4D5E02")
    val BLE_LEASE_STATUS_CHAR_UUID: UUID = UUID.fromString("7E3B1003-4A9D-4F1E-9C82-1A2B3C4D5E03")

    const val CONTROL_RELIABLE_CHANNEL = "nexalink-ctrl-reliable"
    const val MOUSE_UNRELIABLE_CHANNEL = "nexalink-mouse-unreliable"
    const val STATS_CHANNEL = "nexalink-stats"
}

enum class ConnectionState {
    Disconnected,
    CheckingHotspot,
    CheckingBluetooth,
    DiscoveringAuthorizedDevice,
    AuthenticatingDevice,
    AwaitingAuthorization,
    NegotiatingSecureMedia,
    Connected,
    Paused,
    Reconnecting,
    SessionTerminated,
    SecurityError
}

enum class MouseMode { DirectTouch, VirtualTrackpad }

enum class QualityProfile(val code: Int, val label: String) {
    Auto(0, "Auto"),
    BatterySaver(1, "Battery Saver (480p15)"),
    Balanced(2, "Balanced (720p30)"),
    HighQuality(3, "High Quality (1080p30)"),
    Performance(4, "Performance (1080p60)")
}

data class PairingQrPayload(
    val version: Int,
    val hostName: String,
    val hostIp: String,
    val port: Int,
    val hostFingerprint: String,
    val hostPubKeySpkiBase64: String,
    val oneTimeTokenBase64: String,
    val expiresAtUnixSeconds: Long,
    val bleServiceUuid: String
) {
    companion object {
        fun tryParse(rawJson: String): PairingQrPayload? {
            if (rawJson.length > 8192) return null
            return try {
                val obj = JSONObject(rawJson)
                val v = obj.optInt("v", -1)
                if (v != ProtocolConstants.PROTOCOL_VERSION) return null
                val hostIp = obj.getString("hostIp")
                if (!isPrivateIpv4(hostIp)) return null
                PairingQrPayload(
                    version = v,
                    hostName = obj.getString("hostName"),
                    hostIp = hostIp,
                    port = obj.getInt("port"),
                    hostFingerprint = obj.getString("hostFp"),
                    hostPubKeySpkiBase64 = obj.getString("hostPubKey"),
                    oneTimeTokenBase64 = obj.getString("token"),
                    expiresAtUnixSeconds = obj.getLong("expUtc"),
                    bleServiceUuid = obj.getString("bleSvc")
                )
            } catch (_: Exception) {
                null
            }
        }

        fun isPrivateIpv4(ip: String): Boolean {
            val parts = ip.split(".")
            if (parts.size != 4) return false
            val nums = parts.mapNotNull { it.toIntOrNull() }
            if (nums.size != 4 || nums.any { it !in 0..255 }) return false
            return nums[0] == 10 ||
                (nums[0] == 172 && nums[1] in 16..31) ||
                (nums[0] == 192 && nums[1] == 168)
        }
    }
}

data class PerformanceStats(
    val fps: Double = 0.0,
    val videoBitrateKbps: Double = 0.0,
    val audioBitrateKbps: Double = 0.0,
    val width: Int = 0,
    val height: Int = 0,
    val measuredEncodeMs: Double = 0.0,
    val measuredRttMs: Double = 0.0,
    val packetLossPct: Double = 0.0,
    val bleLeaseHealthy: Boolean = false,
    val bleLeaseRemainingMs: Long = 0L
)

object ControlMessageFactory {
    fun buildJson(
        seq: Long,
        type: String,
        x: Double = 0.0,
        y: Double = 0.0,
        dx: Double = 0.0,
        dy: Double = 0.0,
        btn: Int = 0,
        pressed: Boolean = false,
        isRelative: Boolean = false,
        vk: Int = 0,
        text: String? = null,
        action: String? = null,
        intVal: Int = 0,
        boolVal: Boolean = false
    ): String {
        val obj = JSONObject()
        obj.put("v", ProtocolConstants.PROTOCOL_VERSION)
        obj.put("seq", seq)
        obj.put("type", type)
        obj.put("x", x)
        obj.put("y", y)
        obj.put("dx", dx)
        obj.put("dy", dy)
        obj.put("btn", btn)
        obj.put("pressed", pressed)
        obj.put("isRelative", isRelative)
        obj.put("vk", vk)
        if (text != null) obj.put("text", text)
        if (action != null) obj.put("action", action)
        obj.put("intVal", intVal)
        obj.put("boolVal", boolVal)
        return obj.toString()
    }
}
