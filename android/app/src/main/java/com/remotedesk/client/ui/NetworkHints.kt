package com.remotedesk.client.ui

import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
import android.provider.Settings
import com.remotedesk.client.net.HostAddress

/** Подсказки, почему ПК недоступен: дома ли телефон, знает ли он внешний адрес ПК. */
object NetworkHints {

    enum class Action(val title: String) { WIFI_SETTINGS("Настройки Wi-Fi") }

    data class Hint(val text: String, val action: Action? = null)

    data class NetState(val wifi: Boolean, val cellular: Boolean, val vpn: Boolean)

    fun netState(context: Context): NetState {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        var wifi = false
        var cellular = false
        var vpn = false
        @Suppress("DEPRECATION")
        for (n in cm.allNetworks) {
            val c = cm.getNetworkCapabilities(n) ?: continue
            if (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) wifi = true
            if (c.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) cellular = true
            if (c.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) vpn = true
        }
        return NetState(wifi, cellular, vpn)
    }

    fun forUnreachable(context: Context, addresses: List<String>, port: Int): Hint {
        val net = netState(context)
        val hasInternet = addresses.any { isInternet(it) }
        val awaySection = "На ПК: значок RemoteDesk в трее → «Подключить телефон» → раздел «Вне дома»."

        if (!net.wifi) {
            return if (!hasInternet) Hint(
                "Вы в мобильной сети, а телефон пока не знает внешний адрес ПК.\n" +
                    "Подключитесь один раз через домашний Wi-Fi — адрес запомнится. Если не поможет: $awaySection",
                Action.WIFI_SETTINGS,
            ) else Hint(
                "ПК не отвечает из интернета. Проверьте, что ПК включён и не спит.\n" +
                    "$awaySection Там должна стоять галочка ✓. Если написано «серый IP (CGNAT)» или «UPnP» — " +
                    "там же сказано, что сделать.",
            )
        }

        val generic = "Проверьте: ПК включён и не спит, в трее есть значок RemoteDesk, " +
            "брандмауэр пропускает порт $port (на ПК: «RemoteDeskHost.exe firewall»)."
        return Hint(generic)
    }

    fun perform(context: Context, action: Action) {
        when (action) {
            Action.WIFI_SETTINGS -> {
                val intent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) Intent(Settings.Panel.ACTION_WIFI)
                else Intent(Settings.ACTION_WIFI_SETTINGS)
                try { context.startActivity(intent) } catch (_: Exception) {}
            }
        }
    }

    private fun octets(a: String): List<Int>? =
        a.split('.').takeIf { it.size == 4 }?.map { it.toIntOrNull() ?: return null }

    /** Адрес домашней сети (частный IPv4, link-local/ULA IPv6, .local). */
    fun isPrivateLan(address: String): Boolean {
        val a = HostAddress.host(address).lowercase()
        if (a.contains(':')) return a.startsWith("fe80") || a.startsWith("fc") || a.startsWith("fd")
        val o = octets(a) ?: return a.endsWith(".local") || a.endsWith(".lan")
        return o[0] == 10 || (o[0] == 192 && o[1] == 168) || (o[0] == 172 && o[1] in 16..31) ||
            (o[0] == 169 && o[1] == 254)
    }

    /** Адрес, доступный из интернета: белый IPv4, глобальный IPv6 или доменное имя. */
    fun isInternet(address: String): Boolean {
        val a = HostAddress.host(address).lowercase()
        if (isPrivateLan(a)) return false
        val o = octets(a)
        if (o != null && (o[0] == 127 || (o[0] == 100 && o[1] in 64..127))) return false
        return true
    }
}
