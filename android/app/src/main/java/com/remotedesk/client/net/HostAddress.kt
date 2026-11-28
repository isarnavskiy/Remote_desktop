package com.remotedesk.client.net

/**
 * Адрес ПК в списке: "192.168.1.16", "203.0.113.5:47801" (внешний порт на роутере отличается),
 * "2001:db8::5" или "[2001:db8::5]:47801".
 */
object HostAddress {
    fun split(address: String, defaultPort: Int): Pair<String, Int> {
        val a = address.trim()
        if (a.startsWith("[")) {
            val end = a.indexOf(']')
            if (end > 0) {
                val host = a.substring(1, end)
                val port = a.substring(end + 1).removePrefix(":").toIntOrNull() ?: defaultPort
                return host to port
            }
        }
        val colons = a.count { it == ':' }
        if (colons == 1) {
            val i = a.lastIndexOf(':')
            val port = a.substring(i + 1).toIntOrNull()
            if (port != null && port in 1..65535) return a.substring(0, i) to port
        }
        return a to defaultPort
    }

    fun host(address: String): String = split(address, 0).first
}
