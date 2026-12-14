package com.nexalink.mobile.security

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import androidx.biometric.BiometricManager
import androidx.biometric.BiometricPrompt
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec

data class PairedHostRecord(
    val hostName: String,
    val hostIp: String,
    val port: Int,
    val hostFingerprint: String,
    val hostPubKeySpkiBase64: String,
    val lastConnectedUtcMs: Long
)

/**
 * Manages the Android device's ECDSA P-256 identity inside Android Keystore (hardware-backed when available).
 * Never exports private keys and requires BiometricPrompt / device credential before starting a session.
 */
class AndroidIdentityManager(private val context: Context) {
    companion object {
        private const val KEYSTORE_PROVIDER = "AndroidKeyStore"
        const val KEY_ALIAS = "NexaLink_Mobile_Identity_P256_v2"
        private const val PREFS_NAME = "nexalink_trusted_hosts"
    }

    private val keyStore: KeyStore = KeyStore.getInstance(KEYSTORE_PROVIDER).apply { load(null) }

    val deviceId: String by lazy {
        val spki = getPublicKeySpki()
        val digest = MessageDigest.getInstance("SHA-256").digest(spki)
        digest.joinToString("") { "%02X".format(it) }.take(24)
    }

    init {
        ensureKeyExists()
    }

    private fun ensureKeyExists() {
        if (keyStore.containsAlias(KEY_ALIAS)) return
        val kpg = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, KEYSTORE_PROVIDER)
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY
        )
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(
                KeyProperties.DIGEST_NONE,
                KeyProperties.DIGEST_SHA256,
                KeyProperties.DIGEST_SHA384,
                KeyProperties.DIGEST_SHA512
            )
            .build()
        kpg.initialize(spec)
        kpg.generateKeyPair()
    }

    fun getPublicKeySpki(): ByteArray {
        val cert = keyStore.getCertificate(KEY_ALIAS)
        return cert.publicKey.encoded
    }

    fun getPublicKeySpkiBase64(): String =
        Base64.encodeToString(getPublicKeySpki(), Base64.NO_WRAP)

    fun signData(data: ByteArray): ByteArray {
        val privateKey = keyStore.getKey(KEY_ALIAS, null) as PrivateKey
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(privateKey)
        sig.update(data)
        return sig.sign()
    }

    fun verifyPeerPublicKey(expectedSpkiBase64: String, actualSpki: ByteArray): Boolean {
        val expected = Base64.decode(expectedSpkiBase64, Base64.DEFAULT)
        return MessageDigest.isEqual(expected, actualSpki)
    }

    fun computeSasCode(
        hostPubKeySpkiBase64: String,
        clientNonce: ByteArray,
        tokenBase64: String
    ): String {
        val hostBytes = Base64.decode(hostPubKeySpkiBase64, Base64.DEFAULT)
        val clientBytes = getPublicKeySpki()
        val digest = MessageDigest.getInstance("SHA-256").apply {
            update(hostBytes)
            update(clientBytes)
            update(clientNonce)
            update(tokenBase64.toByteArray(Charsets.UTF_8))
        }.digest()
        val raw = ((digest[0].toInt() and 0xFF)) or
            ((digest[1].toInt() and 0xFF) shl 8) or
            ((digest[2].toInt() and 0xFF) shl 16) or
            ((digest[3].toInt() and 0xFF) shl 24)
        val unsigned = raw.toLong() and 0xFFFFFFFFL
        return "%06d".format(unsigned % 1_000_000L)
    }

    fun savePairedHost(record: PairedHostRecord) {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        prefs.edit()
            .putString("hostName", record.hostName)
            .putString("hostIp", record.hostIp)
            .putInt("port", record.port)
            .putString("hostFingerprint", record.hostFingerprint)
            .putString("hostPubKeySpkiBase64", record.hostPubKeySpkiBase64)
            .putLong("lastConnectedUtcMs", record.lastConnectedUtcMs)
            .apply()
    }

    fun getPairedHost(): PairedHostRecord? {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val fp = prefs.getString("hostFingerprint", null) ?: return null
        return PairedHostRecord(
            hostName = prefs.getString("hostName", "Windows Host") ?: "Windows Host",
            hostIp = prefs.getString("hostIp", "") ?: "",
            port = prefs.getInt("port", 47890),
            hostFingerprint = fp,
            hostPubKeySpkiBase64 = prefs.getString("hostPubKeySpkiBase64", "") ?: "",
            lastConnectedUtcMs = prefs.getLong("lastConnectedUtcMs", 0L)
        )
    }

    fun clearPairedHost() {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE).edit().clear().apply()
    }

    fun authenticateBiometric(
        activity: FragmentActivity,
        onSuccess: () -> Unit,
        onFailure: (String) -> Unit
    ) {
        val bm = BiometricManager.from(context)
        val authenticators = BiometricManager.Authenticators.BIOMETRIC_STRONG or
            BiometricManager.Authenticators.DEVICE_CREDENTIAL
        if (bm.canAuthenticate(authenticators) != BiometricManager.BIOMETRIC_SUCCESS) {
            onFailure("Device lock screen or biometric credential is required for NexaLink security.")
            return
        }

        val executor = ContextCompat.getMainExecutor(context)
        val prompt = BiometricPrompt(activity, executor, object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                onSuccess()
            }

            override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                onFailure(errString.toString())
            }

            override fun onAuthenticationFailed() {
                onFailure("Biometric verification failed.")
            }
        })

        val info = BiometricPrompt.PromptInfo.Builder()
            .setTitle("Authorize NexaLink Remote Session")
            .setSubtitle("Verify your identity to control your Windows laptop")
            .setAllowedAuthenticators(authenticators)
            .build()
        prompt.authenticate(info)
    }
}
