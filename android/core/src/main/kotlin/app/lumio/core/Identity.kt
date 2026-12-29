package app.lumio.core

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.math.BigInteger
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.Signature
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/** The P-256 key and self-signed certificate of this installation. */
class Identity private constructor(val privateKey: PrivateKey, val certificate: X509Certificate) {
    val fingerprintBytes: ByteArray = sha256(certificate.encoded)
    val fingerprint: String = fingerprintBytes.toHex()
    val deviceId: String = deviceId(fingerprintBytes)

    companion object {
        private const val TAG = "Identity"
        private const val CROCKFORD = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"

        fun deviceId(fingerprint: ByteArray): String {
            var bits = 0L
            for (i in 0 until 5) bits = (bits shl 8) or fingerprint.u8(i).toLong()
            val s = CharArray(8) { CROCKFORD[((bits ushr (35 - it * 5)) and 31).toInt()] }
            return "LM-${String(s, 0, 4)}-${String(s, 4, 4)}"
        }

        fun deviceId(fingerprintHex: String): String = deviceId(fingerprintHex.hexToBytes())

        fun fingerprint(certificate: X509Certificate): ByteArray = sha256(certificate.encoded)

        /**
         * Loads the identity from [dir], or creates it once. [dir] must be private to the app and
         * excluded from backups: two phones with one identity would trust each other's peers.
         */
        fun loadOrCreate(dir: File): Identity {
            val file = File(dir, "identity.bin")
            if (file.exists()) {
                try {
                    return read(file)
                } catch (e: Exception) {
                    Log.e(TAG, "stored identity is unreadable, a new one is made and old pairings end", e)
                    file.renameTo(File(dir, "identity.broken"))
                }
            }
            val created = create()
            dir.mkdirs()
            val temp = File(dir, "identity.tmp")
            temp.outputStream().use { out ->
                val key = created.privateKey.encoded
                val header = ByteArray(8)
                header.putU32(0, 0x4C4D4931) // "LMI1"
                header.putU32(4, key.size)
                out.write(header)
                out.write(key)
                out.write(created.certificate.encoded)
                out.fd.sync()
            }
            if (!temp.renameTo(file)) throw IOException("cannot store identity")
            return created
        }

        private fun read(file: File): Identity {
            val data = file.readBytes()
            if (data.size < 8 || data.u32(0) != 0x4C4D4931) throw IOException("bad header")
            val keyLength = data.u32(4)
            if (keyLength <= 0 || 8 + keyLength >= data.size) throw IOException("bad length")
            val key = KeyFactory.getInstance("EC").generatePrivate(PKCS8EncodedKeySpec(data.copyOfRange(8, 8 + keyLength)))
            return Identity(key, parse(data.copyOfRange(8 + keyLength, data.size)))
        }

        private fun parse(der: ByteArray): X509Certificate =
            CertificateFactory.getInstance("X.509").generateCertificate(ByteArrayInputStream(der)) as X509Certificate

        fun create(): Identity {
            val pair = KeyPairGenerator.getInstance("EC").run {
                initialize(ECGenParameterSpec("secp256r1"), SecureRandom())
                generateKeyPair()
            }
            val ecdsaSha256 = seq(oid(0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x04, 0x03, 0x02))
            val name = seq(set(seq(oid(0x55, 0x04, 0x03), der(0x0C, "Lumio".toByteArray()))))
            val now = System.currentTimeMillis()
            val day = 24L * 3600 * 1000
            val serial = BigInteger(1, ByteArray(16).also { SecureRandom().nextBytes(it) }).add(BigInteger.ONE)
            val tbs = seq(
                der(0xA0, der(0x02, byteArrayOf(2))),
                der(0x02, serial.toByteArray()),
                ecdsaSha256,
                name,
                seq(time(now - day), time(now + 30L * 365 * day)),
                name,
                pair.public.encoded,
            )
            val signature = Signature.getInstance("SHA256withECDSA").run {
                initSign(pair.private)
                update(tbs)
                sign()
            }
            val certificate = parse(seq(tbs, ecdsaSha256, der(0x03, byteArrayOf(0) + signature)))
            certificate.verify(pair.public)
            return Identity(pair.private, certificate)
        }

        private fun time(ms: Long): ByteArray {
            // RFC 5280: UTCTime until 2049, GeneralizedTime after.
            val utc = TimeZone.getTimeZone("UTC")
            val year = SimpleDateFormat("yyyy", Locale.ROOT).apply { timeZone = utc }.format(Date(ms)).toInt()
            val short = year < 2050
            val pattern = if (short) "yyMMddHHmmss'Z'" else "yyyyMMddHHmmss'Z'"
            val text = SimpleDateFormat(pattern, Locale.ROOT).apply { timeZone = utc }.format(Date(ms))
            return der(if (short) 0x17 else 0x18, text.toByteArray(Charsets.US_ASCII))
        }

        private fun oid(vararg bytes: Int) = der(0x06, ByteArray(bytes.size) { bytes[it].toByte() })
        private fun seq(vararg parts: ByteArray) = der(0x30, *parts)
        private fun set(vararg parts: ByteArray) = der(0x31, *parts)

        private fun der(tag: Int, vararg parts: ByteArray): ByteArray {
            val length = parts.sumOf { it.size }
            val out = ByteArrayOutputStream(length + 6)
            out.write(tag)
            when {
                length < 0x80 -> out.write(length)
                length < 0x100 -> { out.write(0x81); out.write(length) }
                else -> { out.write(0x82); out.write(length ushr 8); out.write(length) }
            }
            parts.forEach { out.write(it) }
            return out.toByteArray()
        }
    }
}
