package com.nexalink.mobile.network

import android.util.Base64
import com.nexalink.mobile.protocol.PairingQrPayload
import com.nexalink.mobile.protocol.ProtocolConstants
import com.nexalink.mobile.security.AndroidIdentityManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyStore
import java.security.Principal
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509TrustManager

/**
 * Mutually authenticated TLS 1.3 signaling client.
 * Strictly pins the Windows Host's ECDSA public key (never accepts invalid or unpinned certificates).
 */
class MtlsSignalingClient(private val identity: AndroidIdentityManager) {
    private var socket: SSLSocket? = null
    private var input: DataInputStream? = null
    private var output: DataOutputStream? = null
    private val writeMutex = Mutex()

    suspend fun connect(hostIp: String, port: Int, expectedHostPubKeySpkiBase64: String): Result<Unit> =
        withContext(Dispatchers.IO) {
            try {
                if (!PairingQrPayload.isPrivateIpv4(hostIp)) {
                    return@withContext Result.failure(SecurityException("Refusing connection to non-local IP: $hostIp"))
                }

                val trustManager = object : X509TrustManager {
                    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
                    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                        val serverCert = chain?.firstOrNull()
                            ?: throw CertificateException("Missing server certificate.")
                        if (!identity.verifyPeerPublicKey(expectedHostPubKeySpkiBase64, serverCert.publicKey.encoded)) {
                            throw CertificateException("Server public key does not match pinned Windows Host identity!")
                        }
                    }
                    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
                }

                val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
                val kmf = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply {
                    init(ks, null)
                }
                val baseKm = kmf.keyManagers.filterIsInstance<X509ExtendedKeyManager>().firstOrNull()
                val pinnedKm = object : X509ExtendedKeyManager() {
                    override fun getClientAliases(keyType: String?, issuers: Array<out Principal>?): Array<String> =
                        arrayOf(AndroidIdentityManager.KEY_ALIAS)

                    override fun chooseClientAlias(keyTypes: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?): String? =
                        if (keyTypes?.any { it.contains("EC", ignoreCase = true) } == true) AndroidIdentityManager.KEY_ALIAS else null

                    override fun chooseEngineClientAlias(keyTypes: Array<out String>?, issuers: Array<out Principal>?, engine: SSLEngine?): String? =
                        if (keyTypes?.any { it.contains("EC", ignoreCase = true) } == true) AndroidIdentityManager.KEY_ALIAS else null

                    override fun getServerAliases(keyType: String?, issuers: Array<out Principal>?): Array<String>? =
                        baseKm?.getServerAliases(keyType, issuers)

                    override fun chooseServerAlias(keyType: String?, issuers: Array<out Principal>?, socket: Socket?): String? =
                        baseKm?.chooseServerAlias(keyType, issuers, socket)

                    override fun getCertificateChain(alias: String?): Array<X509Certificate>? =
                        ks.getCertificateChain(alias)?.filterIsInstance<X509Certificate>()?.toTypedArray()

                    override fun getPrivateKey(alias: String?): PrivateKey? =
                        ks.getKey(alias, null) as? PrivateKey
                }

                val sslContext = SSLContext.getInstance("TLSv1.3").apply {
                    init(arrayOf(pinnedKm), arrayOf(trustManager), SecureRandom())
                    clientSessionContext.sessionCacheSize = 0
                }

                val rawSocket = Socket().apply {
                    soTimeout = 60000
                    connect(InetSocketAddress(hostIp, port), 5000)
                }
                val sslSocket = (sslContext.socketFactory.createSocket(rawSocket, hostIp, port, true) as SSLSocket).apply {
                    enabledProtocols = arrayOf("TLSv1.3")
                    startHandshake()
                    soTimeout = 0 // Keep signaling channel open for the lifetime of the WebRTC session
                }

                socket = sslSocket
                input = DataInputStream(sslSocket.inputStream)
                output = DataOutputStream(sslSocket.outputStream)
                Result.success(Unit)
            } catch (e: Exception) {
                close()
                Result.failure(e)
            }
        }

    suspend fun sendEnvelope(type: String, sessionId: String, payload: JSONObject) = withContext(Dispatchers.IO) {
        writeMutex.withLock {
            val out = output ?: throw IllegalStateException("Signaling socket not connected.")
            val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
            val env = JSONObject().apply {
                put("v", ProtocolConstants.PROTOCOL_VERSION)
                put("type", type)
                put("sessionId", sessionId)
                put("nonce", Base64.encodeToString(nonce, Base64.NO_WRAP))
                put("ts", System.currentTimeMillis())
                put("payload", payload.toString())
            }
            val bytes = env.toString().toByteArray(Charsets.UTF_8)
            if (bytes.size > ProtocolConstants.MAX_SIGNALING_BYTES) {
                throw IllegalArgumentException("Signaling payload exceeds limit.")
            }
            out.writeInt(bytes.size)
            out.write(bytes)
            out.flush()
        }
    }

    suspend fun readEnvelope(): JSONObject? = withContext(Dispatchers.IO) {
        val inp = input ?: return@withContext null
        val len = try {
            inp.readInt()
        } catch (_: Exception) {
            return@withContext null
        }
        if (len <= 0 || len > ProtocolConstants.MAX_SIGNALING_BYTES) {
            throw SecurityException("Invalid signaling frame length: $len")
        }
        val buf = ByteArray(len)
        inp.readFully(buf)
        val env = JSONObject(String(buf, Charsets.UTF_8))
        if (env.optInt("v", -1) != ProtocolConstants.PROTOCOL_VERSION) {
            throw SecurityException("Unsupported protocol version.")
        }
        env
    }

    fun close() {
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        input = null
        output = null
    }
}
