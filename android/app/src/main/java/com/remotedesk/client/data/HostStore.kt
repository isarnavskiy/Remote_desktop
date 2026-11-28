package com.remotedesk.client.data

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

data class HostEntry(
    val id: String = UUID.randomUUID().toString(),
    val name: String,
    val address: String,
    val port: Int = 47800,
    val mac: String = "",
    val pinSha256: String? = null,
    val encryptedPassword: String? = null,
    val trackpadMode: Boolean = true,
    val quality: Int = 1,
    /** Дополнительные адреса ПК (например LAN + Tailscale). Приложение пробует все сразу. */
    val extraAddresses: List<String> = emptyList(),
    /** Привязка по QR: id устройства и его ключ (зашифрован Keystore). */
    val deviceId: String? = null,
    val encryptedDeviceKey: String? = null,
) {
    fun allAddresses(): List<String> = (listOf(address) + extraAddresses).filter { it.isNotBlank() }.distinct()

    val isPaired: Boolean get() = deviceId != null && encryptedDeviceKey != null

    fun toJson(): JSONObject = JSONObject()
        .put("id", id).put("name", name).put("address", address).put("port", port)
        .put("mac", mac).put("pin", pinSha256 ?: JSONObject.NULL)
        .put("pw", encryptedPassword ?: JSONObject.NULL)
        .put("trackpad", trackpadMode).put("quality", quality)
        .put("extra", JSONArray(extraAddresses))
        .put("deviceId", deviceId ?: JSONObject.NULL)
        .put("deviceKey", encryptedDeviceKey ?: JSONObject.NULL)

    companion object {
        fun fromJson(o: JSONObject) = HostEntry(
            id = o.getString("id"),
            name = o.optString("name"),
            address = o.optString("address"),
            port = o.optInt("port", 47800),
            mac = o.optString("mac"),
            pinSha256 = if (o.isNull("pin")) null else o.optString("pin"),
            encryptedPassword = if (o.isNull("pw")) null else o.optString("pw"),
            trackpadMode = o.optBoolean("trackpad", true),
            quality = o.optInt("quality", 1),
            extraAddresses = o.optJSONArray("extra")?.let { a -> (0 until a.length()).map { a.getString(it) } } ?: emptyList(),
            deviceId = if (o.isNull("deviceId")) null else o.optString("deviceId").ifEmpty { null },
            encryptedDeviceKey = if (o.isNull("deviceKey")) null else o.optString("deviceKey").ifEmpty { null },
        )
    }
}

/** Список ПК. Пароли зашифрованы ключом из Android Keystore (ключ не покидает чип безопасности). */
class HostStore(context: Context) {
    private val prefs = context.getSharedPreferences("hosts", Context.MODE_PRIVATE)

    fun all(): List<HostEntry> {
        val arr = JSONArray(prefs.getString("list", "[]"))
        return (0 until arr.length()).map { HostEntry.fromJson(arr.getJSONObject(it)) }
    }

    fun get(id: String): HostEntry? = all().firstOrNull { it.id == id }

    fun findByPin(pin: String): HostEntry? = all().firstOrNull { it.pinSha256.equals(pin, ignoreCase = true) }

    fun save(entry: HostEntry) {
        val list = all().toMutableList()
        val idx = list.indexOfFirst { it.id == entry.id }
        if (idx >= 0) list[idx] = entry else list.add(entry)
        write(list)
    }

    fun delete(id: String) = write(all().filterNot { it.id == id })

    private fun write(list: List<HostEntry>) {
        val arr = JSONArray()
        list.forEach { arr.put(it.toJson()) }
        prefs.edit().putString("list", arr.toString()).apply()
    }
}

object SecretBox {
    private const val ALIAS = "remotedesk_passwords"

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return gen.generateKey()
    }

    fun encrypt(plain: String): String = encryptBytes(plain.toByteArray(Charsets.UTF_8))

    fun encryptBytes(plain: ByteArray): String {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key())
        return Base64.encodeToString(c.iv + c.doFinal(plain), Base64.NO_WRAP)
    }

    fun decryptBytes(data: String?): ByteArray? {
        if (data.isNullOrEmpty()) return null
        return try {
            val all = Base64.decode(data, Base64.NO_WRAP)
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, all, 0, 12))
            c.doFinal(all, 12, all.size - 12)
        } catch (e: Exception) {
            null
        }
    }

    fun decrypt(data: String?): String? {
        if (data.isNullOrEmpty()) return null
        return try {
            val all = Base64.decode(data, Base64.NO_WRAP)
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, all, 0, 12))
            String(c.doFinal(all, 12, all.size - 12), Charsets.UTF_8)
        } catch (e: Exception) {
            null
        }
    }
}

/**
 * Wake-on-LAN: «магический пакет» (6×FF + 16×MAC) широковещательно по UDP.
 * Работает только из той же локальной сети, что и ПК: через интернет/Tailscale
 * выключенный ПК недоступен (нужен роутер или другое устройство дома, см. docs/SETUP.md).
 */
object WakeOnLan {
    fun parseMac(mac: String): ByteArray? {
        val hex = mac.replace(Regex("[^0-9A-Fa-f]"), "")
        if (hex.length != 12) return null
        return ByteArray(6) { hex.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    }

    /** Блокирующий вызов, запускать не в UI-потоке. */
    fun send(mac: String, hostAddress: String?): Boolean {
        val m = parseMac(mac) ?: return false
        val packet = ByteArray(6 + 16 * 6)
        for (i in 0 until 6) packet[i] = 0xFF.toByte()
        for (i in 0 until 16) System.arraycopy(m, 0, packet, 6 + i * 6, 6)
        val targets = mutableListOf("255.255.255.255")
        if (!hostAddress.isNullOrBlank()) {
            targets += hostAddress
            // Направленный broadcast для /24 (например 192.168.1.255)
            val parts = hostAddress.split('.')
            if (parts.size == 4 && parts.all { it.toIntOrNull() != null }) targets += "${parts[0]}.${parts[1]}.${parts[2]}.255"
        }
        DatagramSocket().use { s ->
            s.broadcast = true
            for (t in targets) for (port in intArrayOf(9, 7)) {
                try {
                    s.send(DatagramPacket(packet, packet.size, InetAddress.getByName(t), port))
                } catch (_: Exception) {
                }
            }
        }
        return true
    }
}
