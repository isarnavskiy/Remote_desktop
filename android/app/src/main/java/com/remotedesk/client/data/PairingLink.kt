package com.remotedesk.client.data

import android.net.Uri
import android.util.Base64
import com.remotedesk.client.net.Crypto
import org.json.JSONObject

/**
 * Ссылка привязки из QR-кода на ПК:
 * remotedesk://pair?d=<base64url(JSON)>, JSON = {v, n: имя ПК, p: порт, a: [адреса], f: sha256 сертификата,
 * i: id устройства, k: ключ устройства}. Отпечаток в QR избавляет от ручной сверки, ключ — от пароля.
 */
object PairingLink {
    class Parsed(val name: String, val port: Int, val addresses: List<String>, val pinHex: String, val deviceId: String, val key: ByteArray)

    private const val B64 = Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP

    fun parse(text: String): Parsed? = try {
        val uri = Uri.parse(text.trim())
        if (uri.scheme != "remotedesk" || uri.host != "pair") null
        else {
            val o = JSONObject(String(Base64.decode(uri.getQueryParameter("d"), B64), Charsets.UTF_8))
            val arr = o.getJSONArray("a")
            Parsed(
                name = o.optString("n", "Компьютер"),
                port = o.optInt("p", 47800),
                addresses = (0 until arr.length()).map { arr.getString(it) },
                pinHex = Crypto.hex(Base64.decode(o.getString("f"), B64)),
                deviceId = o.getString("i"),
                key = Base64.decode(o.getString("k"), B64),
            )
        }
    } catch (e: Exception) {
        null
    }

    /** Создаёт или обновляет запись ПК (тот же сертификат = тот же ПК). */
    fun save(store: HostStore, p: Parsed): HostEntry {
        val existing = store.findByPin(p.pinHex)
        val base = existing ?: HostEntry(name = p.name, address = "")
        val entry = base.copy(
            name = existing?.name ?: p.name,
            address = p.addresses.firstOrNull().orEmpty(),
            extraAddresses = p.addresses.drop(1),
            port = p.port,
            pinSha256 = p.pinHex,
            deviceId = p.deviceId,
            encryptedDeviceKey = SecretBox.encryptBytes(p.key),
        )
        store.save(entry)
        return entry
    }
}
