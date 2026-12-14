package com.nexalink.mobile.security

import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.BluetoothLeAdvertiser
import android.content.Context
import android.os.ParcelUuid
import android.util.Base64
import android.util.Log
import com.nexalink.mobile.protocol.ProtocolConstants
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Hosts the NexaLink BLE GATT service on Android.
 * Receives rotating challenges from Windows Host, signs (sessionId || seq || challenge || sessionHash)
 * using Android Keystore ECDSA P-256, and returns the signed response.
 */
class BleAuthGattServer(
    private val context: Context,
    private val identity: AndroidIdentityManager
) {
    private var gattServer: BluetoothGattServer? = null
    private var advertiser: BluetoothLeAdvertiser? = null
    private var activeSessionId: String? = null
    private var latestResponseBytes: ByteArray = ByteArray(0)
    private val preparedWriteBuffer = ByteArrayOutputStream()

    var isAdvertising: Boolean = false
        private set

    fun bindToSession(sessionId: String) {
        activeSessionId = sessionId
    }

    @SuppressLint("MissingPermission")
    fun start(): Boolean {
        val btManager = context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager ?: return false
        val adapter = btManager.adapter ?: return false
        if (!adapter.isEnabled) return false

        stop()

        gattServer = btManager.openGattServer(context, object : BluetoothGattServerCallback() {
            override fun onCharacteristicWriteRequest(
                device: BluetoothDevice,
                requestId: Int,
                characteristic: BluetoothGattCharacteristic,
                preparedWrite: Boolean,
                responseNeeded: Boolean,
                offset: Int,
                value: ByteArray
            ) {
                if (characteristic.uuid == ProtocolConstants.BLE_CHALLENGE_CHAR_UUID) {
                    if (preparedWrite) {
                        if (offset == 0) preparedWriteBuffer.reset()
                        preparedWriteBuffer.write(value)
                    } else {
                        handleChallenge(value)
                    }
                }
                if (responseNeeded) {
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, value)
                }
            }

            override fun onExecuteWrite(device: BluetoothDevice, requestId: Int, execute: Boolean) {
                if (execute && preparedWriteBuffer.size() > 0) {
                    val fullPayload = preparedWriteBuffer.toByteArray()
                    preparedWriteBuffer.reset()
                    Log.e("NexaLink", "BLE onExecuteWrite assembled ${fullPayload.size}B")
                    handleChallenge(fullPayload)
                } else {
                    preparedWriteBuffer.reset()
                }
                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
            }

            override fun onCharacteristicReadRequest(
                device: BluetoothDevice,
                requestId: Int,
                offset: Int,
                characteristic: BluetoothGattCharacteristic
            ) {
                if (characteristic.uuid == ProtocolConstants.BLE_RESPONSE_CHAR_UUID) {
                    val slice = if (offset >= latestResponseBytes.size) {
                        ByteArray(0)
                    } else {
                        latestResponseBytes.copyOfRange(offset, latestResponseBytes.size)
                    }
                    gattServer?.sendResponse(
                        device,
                        requestId,
                        BluetoothGatt.GATT_SUCCESS,
                        offset,
                        slice
                    )
                } else {
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_FAILURE, 0, null)
                }
            }
        })

        val service = BluetoothGattService(
            ProtocolConstants.BLE_SERVICE_UUID,
            BluetoothGattService.SERVICE_TYPE_PRIMARY
        )
        val challengeChar = BluetoothGattCharacteristic(
            ProtocolConstants.BLE_CHALLENGE_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_WRITE,
            BluetoothGattCharacteristic.PERMISSION_WRITE
        )
        val responseChar = BluetoothGattCharacteristic(
            ProtocolConstants.BLE_RESPONSE_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_READ,
            BluetoothGattCharacteristic.PERMISSION_READ
        )
        service.addCharacteristic(challengeChar)
        service.addCharacteristic(responseChar)
        gattServer?.addService(service)

        advertiser = adapter.bluetoothLeAdvertiser
        val settings = AdvertiseSettings.Builder()
            .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_BALANCED)
            .setConnectable(true)
            .setTimeout(0)
            .build()
        val data = AdvertiseData.Builder()
            .addServiceUuid(ParcelUuid(ProtocolConstants.BLE_SERVICE_UUID))
            .setIncludeDeviceName(false)
            .build()

        advertiser?.startAdvertising(settings, data, object : AdvertiseCallback() {
            override fun onStartSuccess(settingsInEffect: AdvertiseSettings?) {
                isAdvertising = true
            }

            override fun onStartFailure(errorCode: Int) {
                isAdvertising = false
            }
        })
        return true
    }

    private fun handleChallenge(rawBytes: ByteArray) {
        try {
            val json = JSONObject(String(rawBytes, Charsets.UTF_8))
            val sessionId = json.getString("sessionId")
            val expectedSession = activeSessionId
            if (expectedSession != null && sessionId != expectedSession) {
                // Reject cross-session BLE challenge
                return
            }

            val seq = json.getLong("seq")
            val challengeBytes = Base64.decode(json.getString("challenge"), Base64.DEFAULT)
            val sessionHashBytes = Base64.decode(json.getString("sessionHash"), Base64.DEFAULT)

            val sidBytes = sessionId.toByteArray(Charsets.UTF_8)
            val signedBuf = ByteBuffer.allocate(sidBytes.size + 8 + challengeBytes.size + sessionHashBytes.size)
                .order(ByteOrder.LITTLE_ENDIAN)
                .put(sidBytes)
                .putLong(seq)
                .put(challengeBytes)
                .put(sessionHashBytes)
                .array()

            val signature = identity.signData(signedBuf)
            val resp = JSONObject().apply {
                put("v", ProtocolConstants.PROTOCOL_VERSION)
                put("sessionId", sessionId)
                put("seq", seq)
                put("deviceId", identity.deviceId)
                put("signature", Base64.encodeToString(signature, Base64.NO_WRAP))
            }
            latestResponseBytes = resp.toString().toByteArray(Charsets.UTF_8)
            Log.e("NexaLink", "BLE challenge seq=$seq signed (${latestResponseBytes.size}B)")
        } catch (e: Exception) {
            Log.e("NexaLink", "BLE handleChallenge error: ${e.message}")
            latestResponseBytes = ByteArray(0)
        }
    }

    @SuppressLint("MissingPermission")
    fun stop() {
        isAdvertising = false
        try {
            advertiser?.stopAdvertising(object : AdvertiseCallback() {})
        } catch (_: Exception) { }
        gattServer?.close()
        gattServer = null
        activeSessionId = null
        latestResponseBytes = ByteArray(0)
    }
}
