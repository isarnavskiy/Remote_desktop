package com.remotedesk.client.ui

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities

/** Подсказка, почему ПК недоступен, по типу сети телефона и виду адреса. */
object NetworkHints {
    fun forUnreachable(context: Context, address: String, port: Int): String {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val caps = cm.getNetworkCapabilities(cm.activeNetwork)
        val wifi = caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true ||
            caps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true
        val cellular = caps?.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) == true
        val vpn = caps?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true

        return when {
            isTailscale(address) && !vpn ->
                "Адрес $address из сети Tailscale, а Tailscale на телефоне выключен. Включите его в приложении Tailscale."
            isPrivateLan(address) && !wifi ->
                "Телефон сейчас в мобильной сети" + (if (cellular) " (4G/5G)" else "") +
                    ", а адрес $address работает только внутри домашнего Wi-Fi. " +
                    "Подключитесь к домашнему Wi-Fi или используйте Tailscale (адрес 100.x.x.x)."
            else ->
                "Проверьте:\n" +
                    "• на ПК в трее есть значок RemoteDesk (щит);\n" +
                    "• адрес верный: трей → «Адреса этого ПК»;\n" +
                    "• брандмауэр пропускает порт $port: на ПК выполните «RemoteDeskHost.exe firewall»;\n" +
                    "• телефон и ПК в одной сети (или оба в Tailscale)."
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
