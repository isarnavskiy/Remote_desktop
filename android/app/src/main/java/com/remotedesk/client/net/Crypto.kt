package com.remotedesk.client.net

import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import javax.net.ssl.X509TrustManager

object Crypto {
    private val AUTH_CONTEXT = "remotedesk-auth-v1".toByteArray(Charsets.US_ASCII)

    /**
     * PBKDF2-HMAC-SHA256, реализован вручную: так кодировка пароля (UTF-8) гарантированно
     * совпадает с Windows-хостом на любой версии Android.
     */
    fun pbkdf2(password: String, salt: ByteArray, iterations: Int, length: Int = 32): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(password.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        val out = ByteArray(length)
        val blocks = (length + 31) / 32
        for (block in 1..blocks) {
            mac.update(salt)
            mac.update(byteArrayOf((block ushr 24).toByte(), (block ushr 16).toByte(), (block ushr 8).toByte(), block.toByte()))
            var u = mac.doFinal()
            val t = u.copyOf()
            for (i in 1 until iterations) {
                u = mac.doFinal(u)
                for (j in t.indices) t[j] = (t[j].toInt() xor u[j].toInt()).toByte()
            }
            val offset = (block - 1) * 32
            System.arraycopy(t, 0, out, offset, minOf(32, length - offset))
        }
        return out
    }

    /** proof = HMAC-SHA256(key, nonce || sha256(сертификат хоста) || "remotedesk-auth-v1") */
    fun authProof(key: ByteArray, nonce: ByteArray, certSha256: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        mac.update(nonce)
        mac.update(certSha256)
        mac.update(AUTH_CONTEXT)
        return mac.doFinal()
    }

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    fun hex(data: ByteArray): String = data.joinToString("") { "%02X".format(it) }

    /** Как на ПК: первые 16 байт SHA-256 группами по 4 символа. */
    fun formatFingerprint(sha256: ByteArray): String =
        hex(sha256.copyOf(16)).chunked(4).joinToString(" ")
}

/**
 * Проверка сертификата «по отпечатку» (certificate pinning).
 * Хост использует самоподписанный сертификат, поэтому обычная проверка через центры
 * сертификации не подходит. При первом подключении отпечаток показывается пользователю
 * (TOFU), затем сохраняется и сверяется при каждом подключении.
 */
class PinningTrustManager(private val expectedSha256Hex: String?) : X509TrustManager {
    @Volatile var observedSha256: ByteArray? = null
        private set
    @Volatile var mismatch = false
        private set

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw CertificateException("Хост не прислал сертификат")
        val hash = Crypto.sha256(leaf.encoded)
        observedSha256 = hash
        if (expectedSha256Hex != null && !Crypto.hex(hash).equals(expectedSha256Hex, ignoreCase = true)) {
            mismatch = true
            throw CertificateException("Отпечаток сертификата не совпадает")
        }
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("Не используется")
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}
