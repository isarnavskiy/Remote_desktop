package com.remotedesk.client.ui

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.Uri

/** Подсказки, почему ПК недоступен, и помощь с Tailscale на телефоне. */
object NetworkHints {
    const val TAILSCALE_PACKAGE = "com.tailscale.ipn"

    enum class Action(val title: String) { OPEN_TAILSCALE("Открыть Tailscale"), INSTALL_TAILSCALE("Установить Tailscale") }

    data class Hint(val text: String, val action: Action?)

    data class NetState(val wifi: Boolean, val cellular: Boolean, val vpn: Boolean)

    fun netState(context: Context): NetState {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        // VPN-сеть (Tailscale) становится активной поверх Wi-Fi/LTE, поэтому смотрим все сети.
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

    fun isTailscaleInstalled(context: Context) =
        context.packageManager.getLaunchIntentForPackage(TAILSCALE_PACKAGE) != null

    fun forUnreachable(context: Context, addresses: List<String>, port: Int): Hint {
        val net = netState(context)
        val hasTs = addresses.any { isTailscale(it) }
        val installed = isTailscaleInstalled(context)
        val tsAction = if (installed) Action.OPEN_TAILSCALE else Action.INSTALL_TAILSCALE

        if (!net.wifi) {
            return when {
                !hasTs -> Hint(
                    "Вы в мобильной сети, а для этого ПК не настроен доступ вне дома.\n" +
                        "На ПК: значок RemoteDesk в трее → «Подключить телефон» → «Установить Tailscale», " +
                        "затем отсканируйте QR-код ещё раз. Или подключитесь к домашнему Wi-Fi.",
                    if (installed) null else Action.INSTALL_TAILSCALE,
                )
                !installed -> Hint(
                    "Чтобы подключаться вне дома, установите на телефон Tailscale и войдите в тот же аккаунт, что и на ПК.",
                    Action.INSTALL_TAILSCALE,
                )
                !net.vpn -> Hint("Включите Tailscale на телефоне — и подключение пойдёт через него.", Action.OPEN_TAILSCALE)
                else -> Hint(
                    "Tailscale включён, но ПК не отвечает. Проверьте, что ПК включён и не спит, " +
                        "а Tailscale на нём запущен и вошёл в тот же аккаунт.",
                    Action.OPEN_TAILSCALE,
                )
            }
        }

        val generic = "Проверьте: ПК включён и не спит, в трее есть значок RemoteDesk, " +
            "брандмауэр пропускает порт $port (на ПК: «RemoteDeskHost.exe firewall»)."
        return if (hasTs && !net.vpn) {
            Hint("Если вы не дома — включите Tailscale на телефоне.\n$generic", tsAction)
        } else {
            Hint(generic, null)
        }
    }

    fun perform(context: Context, action: Action) {
        when (action) {
            Action.OPEN_TAILSCALE -> context.packageManager.getLaunchIntentForPackage(TAILSCALE_PACKAGE)
                ?.let { context.startActivity(it) }
            Action.INSTALL_TAILSCALE -> try {
                context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("market://details?id=$TAILSCALE_PACKAGE")))
            } catch (_: ActivityNotFoundException) {
                context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://play.google.com/store/apps/details?id=$TAILSCALE_PACKAGE")))
            }
        }
    }

    private fun octets(a: String): List<Int>? =
        a.split('.').takeIf { it.size == 4 }?.map { it.toIntOrNull() ?: return null }

    fun isPrivateLan(a: String): Boolean {
        val o = octets(a) ?: return a.endsWith(".local") || a.endsWith(".lan")
        return o[0] == 10 || (o[0] == 192 && o[1] == 168) || (o[0] == 172 && o[1] in 16..31)
    }

    fun isTailscale(a: String): Boolean {
        val o = octets(a) ?: return a.endsWith(".ts.net")
        return o[0] == 100 && o[1] in 64..127
    }
}
