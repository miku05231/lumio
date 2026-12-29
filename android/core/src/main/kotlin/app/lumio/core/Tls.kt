package app.lumio.core

import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.Principal
import java.security.PrivateKey
import java.security.Provider
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509ExtendedTrustManager

/**
 * TLS with a self-signed certificate on both sides. The handshake proves that the peer holds the key of
 * its certificate; whether that certificate is trusted is decided afterwards by its fingerprint.
 */
class Tls(private val identity: Identity, provider: Provider? = null) {
    private val context: SSLContext =
        (if (provider == null) SSLContext.getInstance("TLS") else SSLContext.getInstance("TLS", provider)).apply {
            init(arrayOf(Keys()), arrayOf(AnySelfSigned), SecureRandom())
        }

    /** Connects and completes the handshake, or throws. */
    fun connect(address: InetAddress, port: Int, timeoutMs: Int = 5_000): SSLSocket {
        val plain = Socket()
        try {
            plain.connect(InetSocketAddress(address, port), timeoutMs)
            return handshake(plain, client = true, address.hostAddress ?: "", port, timeoutMs)
        } catch (e: Throwable) {
            plain.close()
            throw e
        }
    }

    fun accept(plain: Socket, timeoutMs: Int = 5_000): SSLSocket =
        handshake(plain, client = false, plain.inetAddress?.hostAddress ?: "", plain.port, timeoutMs)

    private fun handshake(plain: Socket, client: Boolean, host: String, port: Int, timeoutMs: Int): SSLSocket {
        plain.tcpNoDelay = true
        plain.soTimeout = timeoutMs
        val tls = context.socketFactory.createSocket(plain, host, port, true) as SSLSocket
        tls.useClientMode = client
        tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
        if (!client) tls.needClientAuth = true
        tls.startHandshake()
        if (!tls.session.isValid) throw SSLException("handshake failed")
        return tls
    }

    private inner class Keys : X509ExtendedKeyManager() {
        private fun alias(types: Array<out String>?) = if (types == null || types.any { it.startsWith("EC") }) ALIAS else null
        private fun alias(type: String?) = if (type == null || type.startsWith("EC")) ALIAS else null
        override fun chooseClientAlias(types: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?) = alias(types)
        override fun chooseEngineClientAlias(types: Array<out String>?, issuers: Array<out Principal>?, engine: SSLEngine?) = alias(types)
        override fun chooseServerAlias(type: String?, issuers: Array<out Principal>?, socket: Socket?) = alias(type)
        override fun chooseEngineServerAlias(type: String?, issuers: Array<out Principal>?, engine: SSLEngine?) = alias(type)
        override fun getClientAliases(type: String?, issuers: Array<out Principal>?) = arrayOf(ALIAS)
        override fun getServerAliases(type: String?, issuers: Array<out Principal>?) = arrayOf(ALIAS)
        override fun getCertificateChain(alias: String?): Array<X509Certificate> = arrayOf(identity.certificate)
        override fun getPrivateKey(alias: String?): PrivateKey = identity.privateKey
    }

    /** Checks the form of the certificate only. Callers must compare [fingerprintOf] with the trust store. */
    private object AnySelfSigned : X509ExtendedTrustManager() {
        private fun check(chain: Array<out X509Certificate>?) {
            if (chain.isNullOrEmpty()) throw CertificateException("the peer sent no certificate")
            if (chain[0].publicKey.algorithm != "EC") throw CertificateException("unexpected key type")
        }
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, type: String?) = check(chain)
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, type: String?) = check(chain)
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, type: String?, socket: Socket?) = check(chain)
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, type: String?, socket: Socket?) = check(chain)
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, type: String?, engine: SSLEngine?) = check(chain)
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, type: String?, engine: SSLEngine?) = check(chain)
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        private const val ALIAS = "lumio"
        fun fingerprintOf(socket: SSLSocket): ByteArray =
            Identity.fingerprint(socket.session.peerCertificates[0] as X509Certificate)
    }
}
