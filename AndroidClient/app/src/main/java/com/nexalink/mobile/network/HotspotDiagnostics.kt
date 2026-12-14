package com.nexalink.mobile.network

import android.content.Context
import android.net.wifi.WifiManager
import com.nexalink.mobile.protocol.ProtocolConstants
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket

data class HotspotStatusReport(
    val isHotspotLikelyActive: Boolean,
    val localHotspotIp: String?,
    val diagnosticMessage: String
)

object HotspotDiagnostics {
    fun inspectLocalHotspot(context: Context): HotspotStatusReport {
        val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val isApEnabled = try {
            val method = wifiManager?.javaClass?.getDeclaredMethod("isWifiApEnabled")
            method?.isAccessible = true
            (method?.invoke(wifiManager) as? Boolean) == true
        } catch (_: Exception) {
            false
        }

        val candidateIp = findHotspotInterfaceIp()
        return when {
            isApEnabled && candidateIp != null -> HotspotStatusReport(
                isHotspotLikelyActive = true,
                localHotspotIp = candidateIp,
                diagnosticMessage = "Personal Hotspot active ($candidateIp)."
            )
            candidateIp != null -> HotspotStatusReport(
                isHotspotLikelyActive = true,
                localHotspotIp = candidateIp,
                diagnosticMessage = "Local wireless interface ready ($candidateIp)."
            )
            else -> HotspotStatusReport(
                isHotspotLikelyActive = false,
                localHotspotIp = null,
                diagnosticMessage = "Hotspot not detected. Enable Android Personal Hotspot and connect your laptop."
            )
        }
    }

    private fun findHotspotInterfaceIp(): String? {
        return try {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return null
            for (ni in interfaces) {
                if (!ni.isUp || ni.isLoopback) continue
                val name = ni.name.lowercase()
                if (name.contains("ap") || name.contains("wlan") || name.contains("swlan")) {
                    for (addr in ni.inetAddresses) {
                        if (addr is Inet4Address && addr.isSiteLocalAddress) {
                            return addr.hostAddress
                        }
                    }
                }
            }
            null
        } catch (_: Exception) {
            null
        }
    }

    suspend fun probeHostConnectivity(hostIp: String, port: Int = ProtocolConstants.DEFAULT_SIGNALING_PORT): Result<Long> =
        withContext(Dispatchers.IO) {
            try {
                val start = System.currentTimeMillis()
                Socket().use { socket ->
                    socket.connect(InetSocketAddress(hostIp, port), 2500)
                }
                Result.success(System.currentTimeMillis() - start)
            } catch (e: Exception) {
                Result.failure(
                    IllegalStateException(
                        "Cannot reach Windows host at $hostIp:$port. Check if Windows is connected to your hotspot, " +
                            "NexaLink Host is running, or if your phone's hotspot enforces AP Isolation."
                    )
                )
            }
        }
}
