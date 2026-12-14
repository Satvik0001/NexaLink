package com.nexalink.mobile.ui.screens

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Bluetooth
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.WifiTethering
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.nexalink.mobile.network.HotspotStatusReport
import com.nexalink.mobile.security.PairedHostRecord
import com.nexalink.mobile.ui.theme.*

@Composable
fun HomeScreen(
    pairedHost: PairedHostRecord?,
    hotspotReport: HotspotStatusReport,
    isBluetoothReady: Boolean,
    statusMessage: String,
    onScanQrClick: () -> Unit,
    onConnectClick: () -> Unit,
    onRunDiagnosticsClick: () -> Unit,
    onForgetHostClick: () -> Unit
) {
    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(MaterialTheme.colorScheme.background)
            .statusBarsPadding()
            .navigationBarsPadding()
            .verticalScroll(rememberScrollState())
            .padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp)
    ) {
        Text(
            text = "NexaLink",
            style = MaterialTheme.typography.headlineLarge,
            fontWeight = FontWeight.Bold,
            color = NexaBlue
        )
        Text(
            text = "Zero-Trust Local Remote Desktop • No Cloud • No Internet",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurface.copy(alpha = 0.7f)
        )

        // Paired Laptop Card
        Surface(
            shape = RoundedCornerShape(18.dp),
            color = NexaDarkCard,
            modifier = Modifier
                .fillMaxWidth()
                .border(1.dp, Color.White.copy(alpha = 0.12f), RoundedCornerShape(18.dp))
        ) {
            Column(modifier = Modifier.padding(18.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    Icon(Icons.Default.Computer, contentDescription = null, tint = NexaCyan)
                    Text(
                        text = pairedHost?.hostName ?: "No Laptop Paired",
                        style = MaterialTheme.typography.titleLarge,
                        fontWeight = FontWeight.SemiBold,
                        color = Color.White
                    )
                }

                if (pairedHost != null) {
                    Text(
                        text = "Endpoint: ${pairedHost.hostIp}:${pairedHost.port} • FP: ${pairedHost.hostFingerprint.take(12)}...",
                        style = MaterialTheme.typography.bodySmall,
                        color = Color.White.copy(alpha = 0.7f)
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Button(
                            onClick = onConnectClick,
                            enabled = hotspotReport.isHotspotLikelyActive && isBluetoothReady,
                            modifier = Modifier.weight(1f)
                        ) {
                            Text("Connect")
                        }
                        OutlinedButton(onClick = onForgetHostClick) {
                            Text("Forget")
                        }
                    }
                } else {
                    Text(
                        text = "Scan the temporary QR code on NexaLink Host (Windows) to establish cryptographic trust.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = Color.White.copy(alpha = 0.75f)
                    )
                    Button(onClick = onScanQrClick, modifier = Modifier.fillMaxWidth()) {
                        Icon(Icons.Default.QrCodeScanner, contentDescription = null)
                        Spacer(Modifier.width(8.dp))
                        Text("Pair Laptop via QR")
                    }
                }
            }
        }

        // Guided 5-Step Checklist with Live Diagnostics
        Surface(
            shape = RoundedCornerShape(18.dp),
            color = NexaDarkCard,
            modifier = Modifier
                .fillMaxWidth()
                .border(1.dp, Color.White.copy(alpha = 0.12f), RoundedCornerShape(18.dp))
        ) {
            Column(modifier = Modifier.padding(18.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("Connection Checklist", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold, color = Color.White)

                ChecklistItem(1, "Enable Phone Personal Hotspot", hotspotReport.isHotspotLikelyActive, hotspotReport.diagnosticMessage)
                ChecklistItem(2, "Connect Windows Laptop to Hotspot", pairedHost != null, "Verified via local mTLS 1.3 subnet probe.")
                ChecklistItem(3, "Enable Bluetooth LE", isBluetoothReady, if (isBluetoothReady) "Bluetooth radio active." else "Enable Bluetooth for continuous session binding.")
                ChecklistItem(4, "Authenticate Trusted Laptop", pairedHost != null, "Biometric + ECDSA P-256 + BLE challenge-response.")
                ChecklistItem(5, "Start Remote Control", false, statusMessage)

                OutlinedButton(onClick = onRunDiagnosticsClick, modifier = Modifier.fillMaxWidth()) {
                    Icon(Icons.Default.WifiTethering, contentDescription = null)
                    Spacer(Modifier.width(8.dp))
                    Text("Run Hotspot & BLE Diagnostics")
                }
            }
        }

        if (pairedHost != null) {
            OutlinedButton(onClick = onScanQrClick, modifier = Modifier.fillMaxWidth()) {
                Icon(Icons.Default.QrCodeScanner, contentDescription = null)
                Spacer(Modifier.width(8.dp))
                Text("Re-Pair / Pair Another Laptop")
            }
        }
    }
}

@Composable
private fun ChecklistItem(step: Int, title: String, ok: Boolean, detail: String) {
    Row(verticalAlignment = Alignment.Top, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        Icon(
            imageVector = if (ok) Icons.Default.CheckCircle else Icons.Default.ErrorOutline,
            contentDescription = null,
            tint = if (ok) NexaGreen else NexaCyan,
            modifier = Modifier.size(20.dp)
        )
        Column {
            Text("$step. $title", color = Color.White, fontWeight = FontWeight.Medium)
            Text(detail, style = MaterialTheme.typography.bodySmall, color = Color.White.copy(alpha = 0.65f))
        }
    }
}
