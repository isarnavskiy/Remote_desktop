package com.remotedesk.client.net

import android.os.Build
import android.util.Base64
import android.util.Log
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.security.SecureRandom
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket

/**
 * Соединение с хостом. Свой поток на чтение и свой на запись: из UI-потока
 * сеть трогать нельзя, а ввод не должен ждать, пока уходит видеокадр.
 */
class Connection(
    private val addresses: List<String>,
    private val port: Int,
    private val password: String,
    private val deviceId: String?,
    private val deviceKey: ByteArray?,
    private val pinnedSha256Hex: String?,
    private val quality: Quality,
    private val listener: Listener,
) {
    interface Listener {
        /** Первое подключение: показать отпечаток и спросить. Вызывается из сетевого потока, блокирует его. */
        fun onTrustRequired(fingerprint: String, sha256Hex: String): Boolean
        /** addresses — актуальные адреса ПК по его собственным данным (для обновления списка). */
        fun onConnected(hostName: String, viaAddress: String, addresses: List<String>)
        fun onVideoConfig(width: Int, height: Int, sps: ByteArray, pps: ByteArray)
        fun onVideoFrame(data: ByteArray, offset: Int, length: Int, keyFrame: Boolean, ptsUs: Long)
        fun onMonitors(current: Int, monitors: List<MonitorItem>)
        fun onClipboard(text: String)
        fun onStatus(text: String)
        fun onPong(rttMs: Long)
        /**
         * fatal = переподключаться бессмысленно (неверный пароль, подмена сертификата…).
         * unreachable = до ПК не удалось даже достучаться по TCP (сеть, адрес, брандмауэр).
         */
        fun onDisconnected(reason: String, fatal: Boolean, unreachable: Boolean = false)
    }

    private val sendQueue = LinkedBlockingQueue<ByteArray>()
    @Volatile private var socket: SSLSocket? = null
    @Volatile var usedAddress: String? = null
        private set
    @Volatile private var closed = false
    @Volatile var bytesReceived = 0L
        private set

    fun start() {
        Thread({ runReader() }, "rd-net-read").start()
    }

    fun close() {
        if (closed) return
        closed = true
        sendQueue.offer(frame(Msg.BYE, ByteArray(0)))
        Thread {
            try { Thread.sleep(150) } catch (_: InterruptedException) {}
            try { socket?.close() } catch (_: IOException) {}
        }.start()
    }

    // ---------- исходящие ----------

    fun sendMouseMove(nx: Float, ny: Float) {
        val x = (nx.coerceIn(0f, 1f) * 65535).toInt()
        val y = (ny.coerceIn(0f, 1f) * 65535).toInt()
        send(Msg.MOUSE_MOVE, byteArrayOf((x shr 8).toByte(), x.toByte(), (y shr 8).toByte(), y.toByte()))
    }

    fun sendMouseButton(button: Int, down: Boolean) =
        send(Msg.MOUSE_BUTTON, byteArrayOf(button.toByte(), if (down) 1 else 0))

    fun sendWheel(dy: Int, dx: Int) {
        val y = dy.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
        val x = dx.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
        send(Msg.MOUSE_WHEEL, byteArrayOf((y shr 8).toByte(), y.toByte(), (x shr 8).toByte(), x.toByte()))
    }

    fun sendKey(vk: Int, down: Boolean) =
        send(Msg.KEY, byteArrayOf((vk shr 8).toByte(), vk.toByte(), if (down) 1 else 0))

    fun sendText(text: String) = send(Msg.TEXT, text.toByteArray(Charsets.UTF_8))

    fun sendClipboard(text: String) = send(Msg.CLIPBOARD, text.toByteArray(Charsets.UTF_8))

    fun setMonitor(index: Int) = send(Msg.SET_MONITOR, byteArrayOf(index.toByte()))

    fun setQuality(q: Quality) = send(Msg.SET_QUALITY, qualityJson(q).toString().toByteArray())

    fun requestKeyframe() = send(Msg.REQUEST_KEYFRAME, ByteArray(0))

    private fun send(type: Int, payload: ByteArray) {
        if (!closed) sendQueue.offer(frame(type, payload))
    }

    private fun frame(type: Int, payload: ByteArray): ByteArray {
        val b = ByteBuffer.allocate(5 + payload.size)
        b.put(type.toByte()).putInt(payload.size).put(payload)
        return b.array()
    }

    private fun qualityJson(q: Quality) = JSONObject()
        .put("maxWidth", q.maxWidth).put("fps", q.fps).put("bitrateKbps", q.bitrateKbps)

    // ---------- основной цикл ----------

    private fun runReader() {
        var trust = PinningTrustManager(pinnedSha256Hex)
        var tcpConnected = false
        try {
            val attempt = connectFirst()
            val ssl = attempt.ssl
            val address = attempt.address
            trust = attempt.trust
            usedAddress = address
            tcpConnected = true
            socket = ssl
            if (closed) { ssl.close(); return }
            ssl.soTimeout = 20_000

            val input = DataInputStream(BufferedInputStream(ssl.inputStream, 1 shl 16))
            val output = DataOutputStream(BufferedOutputStream(ssl.outputStream, 1 shl 16))

            // 1. Приветствие
            val hello = qualityJson(quality)
                .put("proto", Msg.PROTOCOL_VERSION)
                .put("client", deviceName())
            if (deviceId != null) hello.put("deviceId", deviceId)
            writeFrame(output, frame(Msg.CLIENT_HELLO, hello.toString().toByteArray()))
            output.flush()

            // 2. Вызов (или отказ, если хост заблокирован)
            val (type, payload) = readFrame(input)
            if (type == Msg.AUTH_RESULT) { failFromResult(payload); return }
            if (type != Msg.SERVER_CHALLENGE) throw IOException("Неожиданный ответ хоста")
            val ch = JSONObject(String(payload))
            val certHash = trust.observedSha256 ?: throw IOException("Нет сертификата")

            // 3. Первое подключение: пользователь сверяет отпечаток ДО отправки доказательства пароля.
            if (pinnedSha256Hex == null &&
                !listener.onTrustRequired(Crypto.formatFingerprint(certHash), Crypto.hex(certHash))
            ) {
                ssl.close()
                listener.onDisconnected("Подключение отменено", true)
                return
            }

            // 4. Доказательство знания ключа устройства (QR) или пароля
            val nonce = Base64.decode(ch.getString("nonce"), Base64.DEFAULT)
            val key = if (ch.optString("mode") == "device") {
                deviceKey ?: throw IOException("Нет ключа устройства")
            } else {
                if (password.isEmpty()) {
                    closed = true
                    ssl.close()
                    listener.onDisconnected("ПК просит пароль, а он не задан. Подключите телефон заново по QR-коду.", true)
                    return
                }
                Crypto.pbkdf2(password, Base64.decode(ch.getString("salt"), Base64.DEFAULT), ch.getInt("iterations"))
            }
            writeFrame(output, frame(Msg.CLIENT_AUTH, Crypto.authProof(key, nonce, certHash)))
            output.flush()

            val (rType, rPayload) = readFrame(input)
            if (rType != Msg.AUTH_RESULT) throw IOException("Неожиданный ответ хоста")
            val result = JSONObject(String(rPayload))
            if (!result.optBoolean("ok")) { failFromResult(rPayload); return }

            val serverAddrs = result.optJSONArray("addresses")
                ?.let { a -> (0 until a.length()).map { a.getString(it) } } ?: emptyList()
            listener.onConnected(result.optString("host", address), address, serverAddrs)
            Thread({ runWriter(output) }, "rd-net-write").start()

            // 5. Поток сообщений
            while (!closed) {
                val (t, p) = readFrame(input)
                dispatch(t, p)
            }
        } catch (e: Exception) {
            Log.w(TAG, "connection ended", e)
            if (closed) return
            closed = true
            try { socket?.close() } catch (_: IOException) {}
            when {
                trust.mismatch || pinMismatch -> listener.onDisconnected(
                    "ВНИМАНИЕ: сертификат ПК изменился. Если вы не переустанавливали хост, " +
                        "кто-то может перехватывать соединение. Сбросьте отпечаток в настройках ПК, " +
                        "только если уверены.", true,
                )
                !tcpConnected && anyTcpReached -> listener.onDisconnected(
                    "Адрес $tcpReachedAddress принял подключение, но не ответил как RemoteDesk (${humanize(e)}).\n" +
                        "Обычно это значит, что подключение перехватил не ваш ПК: VPN или «защита» на телефоне, " +
                        "гостевой Wi-Fi или другая сеть. Проверьте, что телефон в том же Wi-Fi, что и ПК, " +
                        "и что на телефоне не включены другие VPN.", false,
                )
                !tcpConnected -> listener.onDisconnected(unreachableReason(e), false, unreachable = true)
                else -> listener.onDisconnected(humanize(e), false)
            }
        }
    }

    private fun runWriter(output: DataOutputStream) {
        var lastPing = 0L
        try {
            while (!closed || sendQueue.isNotEmpty()) {
                val now = System.nanoTime()
                if (now - lastPing > 2_000_000_000L) {
                    lastPing = now
                    writeFrame(output, frame(Msg.PING, ByteBuffer.allocate(8).putLong(now).array()))
                    output.flush()
                }
                val msg = sendQueue.poll(500, TimeUnit.MILLISECONDS) ?: continue
                writeFrame(output, msg)
                // Отправляем пачкой всё, что накопилось, и только потом flush.
                while (true) {
                    val next = sendQueue.poll() ?: break
                    writeFrame(output, next)
                    if (next[0].toInt() == Msg.BYE) break
                }
                output.flush()
                if (msg[0].toInt() == Msg.BYE) return
            }
        } catch (e: Exception) {
            Log.w(TAG, "writer ended", e)
            try { socket?.close() } catch (_: IOException) {}
        }
    }

    private fun dispatch(type: Int, p: ByteArray) {
        when (type) {
            Msg.VIDEO_FRAME -> if (p.size > 9) {
                val pts = ByteBuffer.wrap(p, 1, 8).long
                listener.onVideoFrame(p, 9, p.size - 9, (p[0].toInt() and 1) != 0, pts)
            }
            Msg.VIDEO_CONFIG -> {
                val b = ByteBuffer.wrap(p)
                val w = b.short.toInt() and 0xFFFF
                val h = b.short.toInt() and 0xFFFF
                val sps = ByteArray(b.short.toInt() and 0xFFFF).also { b.get(it) }
                val pps = ByteArray(b.short.toInt() and 0xFFFF).also { b.get(it) }
                listener.onVideoConfig(w, h, sps, pps)
            }
            Msg.MONITORS -> {
                val o = JSONObject(String(p))
                val arr = o.getJSONArray("monitors")
                val list = (0 until arr.length()).map {
                    val m = arr.getJSONObject(it)
                    MonitorItem(m.getInt("index"), m.optString("name"), m.getInt("width"), m.getInt("height"), m.optBoolean("primary"))
                }
                listener.onMonitors(o.optInt("current"), list)
            }
            Msg.CLIPBOARD -> listener.onClipboard(String(p, Charsets.UTF_8))
            Msg.STATUS -> listener.onStatus(String(p, Charsets.UTF_8))
            Msg.PONG -> if (p.size >= 8) {
                val sent = ByteBuffer.wrap(p).long
                listener.onPong((System.nanoTime() - sent) / 1_000_000)
            }
            Msg.BYE -> {
                closed = true
                try { socket?.close() } catch (_: IOException) {}
                listener.onDisconnected("ПК закрыл соединение: ${String(p, Charsets.UTF_8)}", false)
            }
        }
    }

    private fun failFromResult(payload: ByteArray) {
        val r = JSONObject(String(payload))
        var msg = r.optString("error", "Отказано")
        val retry = r.optInt("retryAfterSec")
        if (retry > 0) msg += " Повторите через $retry с."
        closed = true
        try { socket?.close() } catch (_: IOException) {}
        listener.onDisconnected(msg, true)
    }

    private fun readFrame(input: DataInputStream): Pair<Int, ByteArray> {
        val type = input.readUnsignedByte()
        val len = input.readInt()
        if (len < 0 || len > Msg.MAX_PAYLOAD) throw IOException("Слишком большое сообщение: $len")
        val payload = ByteArray(len)
        input.readFully(payload)
        bytesReceived += 5 + len
        return type to payload
    }

    private fun writeFrame(output: DataOutputStream, data: ByteArray) = output.write(data)

    private fun unreachableReason(e: Exception): String {
        val list = addresses.joinToString(", ")
        return when (e) {
            is java.net.SocketTimeoutException -> "ПК не отвечает ($list)"
            is java.net.ConnectException -> "ПК отклонил подключение к порту $port: хост не запущен? ($list)"
            is java.net.UnknownHostException -> "Адрес не найден: ${e.message}"
            else -> "Нет связи с ПК ($list): ${e.message ?: e.javaClass.simpleName}"
        }
    }

    private class Attempt(val ssl: SSLSocket, val address: String, val trust: PinningTrustManager)

    @Volatile private var pinMismatch = false
    @Volatile private var anyTcpReached = false
    @Volatile private var tcpReachedAddress: String? = null

    /**
     * Пробуем все адреса ПК одновременно (первый — сразу, остальные с шагом 250 мс).
     * Побеждает адрес, где прошло TLS-рукопожатие с НАШИМ сертификатом, а не просто TCP:
     * иначе «чужое» устройство, принявшее TCP (адрес Docker 172.17.x, прокси оператора), выигрывает гонку и всё виснет.
     * Дома побеждает Wi-Fi, вне дома — внешний адрес через роутер, без переключений вручную.
     */
    private fun connectFirst(): Attempt {
        if (addresses.isEmpty()) throw java.net.UnknownHostException("адрес ПК не задан")
        val won = java.util.concurrent.atomic.AtomicBoolean(false)
        val results = java.util.concurrent.LinkedBlockingQueue<Any>()
        addresses.forEachIndexed { i, addr ->
            Thread({
                var ssl: SSLSocket? = null
                try {
                    if (i > 0) Thread.sleep(250L * i)
                    if (won.get()) { results.offer(SKIP); return@Thread }
                    val trust = PinningTrustManager(pinnedSha256Hex)
                    val ctx = SSLContext.getInstance("TLS")
                    ctx.init(null, arrayOf(trust), SecureRandom())
                    val raw = Socket()
                    raw.tcpNoDelay = true
                    raw.receiveBufferSize = 1 shl 20
                    val (host, hostPort) = HostAddress.split(addr, port)
                    raw.connect(InetSocketAddress(host, hostPort), 6000)
                    anyTcpReached = true
                    tcpReachedAddress = addr
                    ssl = ctx.socketFactory.createSocket(raw, host, hostPort, true) as SSLSocket
                    ssl.soTimeout = 7000
                    try {
                        ssl.startHandshake()
                    } catch (e: Exception) {
                        if (trust.mismatch) pinMismatch = true
                        throw e
                    }
                    if (won.compareAndSet(false, true)) results.offer(Attempt(ssl, addr, trust)) else ssl.close()
                } catch (e: Exception) {
                    try { ssl?.close() } catch (_: Exception) {}
                    Log.w(TAG, "attempt $addr failed: $e")
                    results.offer(e)
                }
            }, "rd-connect-$i").start()
        }
        var lastError: Exception? = null
        for (attempt in addresses.indices) {
            val r = results.poll(20, TimeUnit.SECONDS) ?: break
            if (r is Attempt) return r
            if (r is Exception) {
                // Ошибку подмены сертификата или TLS показываем охотнее, чем «таймаут» с недоступного адреса.
                if (lastError == null || r is javax.net.ssl.SSLException) lastError = r
            }
        }
        throw lastError ?: java.net.SocketTimeoutException()
    }

    private fun deviceName(): String {
        val m = Build.MODEL
        return if (m.startsWith(Build.MANUFACTURER, ignoreCase = true)) m else "${Build.MANUFACTURER} $m"
    }

    private fun humanize(e: Exception): String = when (e) {
        is java.net.SocketTimeoutException -> "ПК не отвечает (таймаут)"
        is java.net.ConnectException -> "Не удалось подключиться: хост не запущен, неверный адрес или порт закрыт брандмауэром"
        is java.net.UnknownHostException -> "Адрес не найден: ${e.message}"
        is java.net.NoRouteToHostException -> "Нет маршрута до ПК"
        is javax.net.ssl.SSLException -> "Ошибка TLS: ${e.message}"
        is java.io.EOFException -> "Соединение закрыто"
        else -> e.message ?: e.javaClass.simpleName
    }

    companion object {
        private const val TAG = "RemoteDesk"
        private val SKIP = Any()
    }
}
