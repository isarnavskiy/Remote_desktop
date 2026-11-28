package com.remotedesk.client.ui

import android.annotation.SuppressLint
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.graphics.SurfaceTexture
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.InputDevice
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.Surface
import android.view.TextureView
import android.view.View
import android.view.ViewConfiguration
import android.view.WindowManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.remotedesk.client.R
import com.remotedesk.client.data.HostEntry
import com.remotedesk.client.data.HostStore
import com.remotedesk.client.data.SecretBox
import com.remotedesk.client.input.KeyMap
import com.remotedesk.client.input.KeyboardInputView
import com.remotedesk.client.input.PointerSink
import com.remotedesk.client.input.TouchController
import com.remotedesk.client.input.Viewport
import com.remotedesk.client.net.Connection
import com.remotedesk.client.net.MonitorItem
import com.remotedesk.client.net.Quality
import com.remotedesk.client.video.VideoDecoder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.atomic.AtomicBoolean

class SessionActivity : AppCompatActivity(), Connection.Listener, PointerSink, KeyboardInputView.Sink {

    private val ui = Handler(Looper.getMainLooper())
    private lateinit var store: HostStore
    private lateinit var host: HostEntry
    private var password = ""

    private lateinit var video: TextureView
    private lateinit var keyboardView: KeyboardInputView
    private lateinit var topBar: View
    private lateinit var keysBar: View
    private lateinit var statusText: TextView
    private lateinit var statsText: TextView
    private lateinit var statusAction: Button
    private lateinit var modeButton: Button

    private val viewport = Viewport()
    private lateinit var touch: TouchController

    private var surface: Surface? = null
    private var decoder: VideoDecoder? = null
    private var connection: Connection? = null
    private var started = false
    private var fatalError = false
    private var reconnectDelayMs = 1000L
    private var keyboardVisible = false

    private var monitors: List<MonitorItem> = emptyList()
    private var currentMonitor = 0
    private var lastClipboard: String? = null

    private val latched = linkedSetOf<Int>() // зажатые модификаторы с панели
    private val modifierButtons = mutableMapOf<Int, Button>()

    // статистика
    private var lastFrames = 0L
    private var lastBytes = 0L
    private var rttMs = -1L

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_session)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.P) {
            // Картинка заходит под вырез камеры — используется весь экран.
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }

        store = HostStore(this)
        val loaded = store.get(intent.getStringExtra(EXTRA_HOST_ID) ?: "")
        if (loaded == null) { finish(); return }
        host = loaded
        password = SecretBox.decrypt(host.encryptedPassword) ?: intent.getStringExtra(EXTRA_PASSWORD) ?: ""

        video = findViewById(R.id.video)
        keyboardView = findViewById(R.id.keyboardSink)
        topBar = findViewById(R.id.topBar)
        keysBar = findViewById(R.id.keysBar)
        statusText = findViewById(R.id.statusText)
        statsText = findViewById(R.id.statsText)
        statusAction = findViewById(R.id.statusAction)
        modeButton = findViewById(R.id.btnMode)
        keyboardView.sink = this

        touch = TouchController(ViewConfiguration.get(this).scaledTouchSlop, viewport, this)
        touch.trackpadMode = host.trackpadMode
        updateModeButton()

        setupImmersive()
        setupToolbar()
        buildKeysBar()
        setupVideo()

        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                when {
                    topBar.visibility == View.VISIBLE -> topBar.visibility = View.GONE
                    else -> confirmExit()
                }
            }
        })
        ui.post(statsTick)
    }

    override fun onStart() {
        super.onStart()
        started = true
        maybeConnect()
    }

    override fun onStop() {
        super.onStop()
        started = false
        ui.removeCallbacks(reconnect)
        disconnect()
    }

    override fun onDestroy() {
        super.onDestroy()
        ui.removeCallbacksAndMessages(null)
        decoder?.release()
        decoder = null
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            setupImmersive()
            syncClipboardToPc(force = false)
        }
    }

    // ---------- экран ----------

    private fun setupImmersive() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val c = WindowInsetsControllerCompat(window, window.decorView)
        c.hide(WindowInsetsCompat.Type.systemBars())
        c.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun setupVideo() {
        // Клавиатура поднимает нижнюю границу — картинка ужимается, а не прячется под ней.
        val root = findViewById<View>(R.id.root)
        ViewCompat.setOnApplyWindowInsetsListener(root) { v, insets ->
            val ime = insets.getInsets(WindowInsetsCompat.Type.ime())
            v.setPadding(0, 0, 0, ime.bottom)
            val visible = insets.isVisible(WindowInsetsCompat.Type.ime())
            if (keyboardVisible && !visible && ime.bottom == 0) {
                // клавиатуру закрыли системной кнопкой
                keyboardVisible = false
                keysBar.visibility = View.GONE
            }
            insets
        }

        video.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) {
                surface = Surface(st)
                decoder = VideoDecoder(surface!!, ::onDecoderSize) { connection?.requestKeyframe() }
                maybeConnect()
            }

            override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) = applyViewport()

            override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                disconnect()
                decoder?.release()
                decoder = null
                surface?.release()
                surface = null
                return true
            }

            override fun onSurfaceTextureUpdated(st: SurfaceTexture) {}
        }
        video.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> applyViewport() }
        video.setOnTouchListener { _, e -> touch.onTouchEvent(e) }
        video.setOnGenericMotionListener { _, e ->
            if (e.isFromSource(InputDevice.SOURCE_MOUSE)) touch.onMouseEvent(e) else false
        }
    }

    private fun onDecoderSize(w: Int, h: Int) = ui.post {
        if (w > 0 && h > 0 && (viewport.videoW != w || viewport.videoH != h)) {
            viewport.videoW = w
            viewport.videoH = h
            applyViewport()
        }
    }

    private fun applyViewport() {
        viewport.viewW = video.width.toFloat().coerceAtLeast(1f)
        viewport.viewH = video.height.toFloat().coerceAtLeast(1f)
        viewport.clampPan()
        video.setTransform(viewport.matrix())
        video.invalidate()
    }

    // ---------- соединение ----------

    private fun maybeConnect() {
        if (!started || surface == null || connection != null || fatalError) return
        val deviceKey = SecretBox.decryptBytes(host.encryptedDeviceKey)
        if (deviceKey == null && password.isEmpty()) {
            showFatal("Нет ключа и пароля для этого ПК. Отсканируйте QR-код на ПК заново.")
            return
        }
        showStatus("Подключение к ${host.name}…")
        val q = Quality.entries.getOrElse(host.quality) { Quality.BALANCED }
        connection = Connection(
            host.allAddresses(), host.port, password,
            if (deviceKey != null) host.deviceId else null, deviceKey,
            host.pinSha256, q, this,
        ).also { it.start() }
    }

    private fun disconnect() {
        connection?.close()
        connection = null
    }

    private val reconnect = Runnable { maybeConnect() }

    override fun onTrustRequired(fingerprint: String, sha256Hex: String): Boolean {
        val latch = CountDownLatch(1)
        val ok = AtomicBoolean(false)
        ui.post {
            AlertDialog.Builder(this)
                .setTitle("Первое подключение к ${host.name}")
                .setMessage(
                    "Отпечаток сертификата ПК:\n\n$fingerprint\n\n" +
                        "Сверьте его с отпечатком на компьютере (значок RemoteDesk в трее → «Отпечаток»). " +
                        "Если совпадает — доверяйте. Если нет — кто-то может перехватывать соединение.",
                )
                .setCancelable(false)
                .setPositiveButton("Совпадает, доверять") { _, _ ->
                    host = host.copy(pinSha256 = sha256Hex)
                    store.save(host)
                    ok.set(true)
                    latch.countDown()
                }
                .setNegativeButton("Отмена") { _, _ -> latch.countDown() }
                .show()
        }
        latch.await()
        return ok.get()
    }

    override fun onConnected(hostName: String, viaAddress: String, addresses: List<String>) = runOnUiThread {
        reconnectDelayMs = 1000
        hideStatus()
        updateAddresses(addresses)
        val via = if (NetworkHints.isTailscale(viaAddress)) "через Tailscale" else "по Wi-Fi"
        Toast.makeText(this, "Подключено $via", Toast.LENGTH_SHORT).show()
        syncClipboardToPc(force = false)
    }

    /** ПК прислал свои текущие адреса (поменялся IP по DHCP, появился Tailscale) — запоминаем. */
    private fun updateAddresses(fromPc: List<String>) {
        if (fromPc.isEmpty()) return
        val merged = if (host.isPaired) fromPc else (listOf(host.address) + fromPc).distinct()
        val updated = host.copy(address = merged.first(), extraAddresses = merged.drop(1).take(6))
        if (updated.allAddresses() != host.allAddresses()) {
            host = updated
            store.save(host)
        }
    }

    override fun onVideoConfig(width: Int, height: Int, sps: ByteArray, pps: ByteArray) {
        decoder?.configure(width, height, sps, pps)
    }

    override fun onVideoFrame(data: ByteArray, offset: Int, length: Int, keyFrame: Boolean, ptsUs: Long) {
        decoder?.submit(data, offset, length, keyFrame, ptsUs)
        if (statusText.visibility == View.VISIBLE && keyFrame) ui.post { if (connection != null) hideStatus() }
    }

    override fun onMonitors(current: Int, monitors: List<MonitorItem>) = runOnUiThread {
        this.monitors = monitors
        currentMonitor = current
    }

    override fun onClipboard(text: String) = runOnUiThread {
        lastClipboard = text
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        cm.setPrimaryClip(ClipData.newPlainText("RemoteDesk", text))
    }

    override fun onStatus(text: String) = runOnUiThread { showStatus(text) }

    override fun onPong(rttMs: Long) {
        this.rttMs = rttMs
    }

    override fun onDisconnected(reason: String, fatal: Boolean, unreachable: Boolean) = runOnUiThread {
        connection = null
        if (!started) return@runOnUiThread
        if (fatal) {
            showFatal(reason)
        } else {
            var text = reason
            statusAction.visibility = View.GONE
            if (unreachable) {
                val hint = NetworkHints.forUnreachable(this, host.allAddresses(), host.port)
                text += "\n\n" + hint.text
                hint.action?.let { action ->
                    statusAction.text = action.title
                    statusAction.setOnClickListener { NetworkHints.perform(this, action) }
                    statusAction.visibility = View.VISIBLE
                }
            }
            showStatus("$text\n\nПереподключение через ${reconnectDelayMs / 1000} с…")
            ui.removeCallbacks(reconnect)
            ui.postDelayed(reconnect, reconnectDelayMs)
            reconnectDelayMs = (reconnectDelayMs * 2).coerceAtMost(8000)
        }
    }

    private fun showStatus(text: String) {
        statusText.text = text
        statusText.visibility = View.VISIBLE
    }

    private fun hideStatus() {
        statusText.visibility = View.GONE
        statusAction.visibility = View.GONE
    }

    private fun showFatal(reason: String) {
        fatalError = true
        hideStatus()
        AlertDialog.Builder(this)
            .setTitle("Не удалось подключиться")
            .setMessage(reason)
            .setCancelable(false)
            .setPositiveButton("OK") { _, _ -> finish() }
            .show()
    }

    private val statsTick = object : Runnable {
        override fun run() {
            val frames = decoder?.framesRendered ?: 0
            val bytes = connection?.bytesReceived ?: 0
            val fps = (frames - lastFrames).coerceAtLeast(0)
            val mbit = ((bytes - lastBytes).coerceAtLeast(0) * 8) / 1_000_000.0
            lastFrames = frames
            lastBytes = bytes
            statsText.text = if (connection == null) "" else
                "%d к/с · %.1f Мбит/с%s".format(fps, mbit, if (rttMs >= 0) " · ${rttMs} мс" else "")
            ui.postDelayed(this, 1000)
        }
    }

    // ---------- PointerSink ----------

    override fun moveTo(nx: Float, ny: Float) { connection?.sendMouseMove(nx, ny) }
    override fun button(button: Int, down: Boolean) { connection?.sendMouseButton(button, down) }
    override fun wheel(dy: Int, dx: Int) { connection?.sendWheel(dy, dx) }
    override fun viewportChanged() = applyViewport()

    override fun toggleKeyboard() {
        keyboardVisible = !keyboardVisible
        if (keyboardVisible) {
            keysBar.visibility = View.VISIBLE
            keyboardView.show()
        } else {
            keysBar.visibility = View.GONE
            keyboardView.hide()
        }
    }

    // ---------- клавиатура ----------

    override fun onText(text: String) {
        val c = connection ?: return
        if (latched.isEmpty()) {
            c.sendText(text)
            return
        }
        // С зажатым Ctrl/Alt/Win символ должен стать клавишей, иначе сочетание не сработает.
        for (ch in text) {
            val vk = KeyMap.charToVk(ch)
            if (vk != null) pressCombo(vk) else c.sendText(ch.toString())
        }
        clearLatched()
    }

    override fun onBackspace(count: Int) = repeat(count) { pressCombo(KeyMap.VK_BACK) }
    override fun onDelete(count: Int) = repeat(count) { pressCombo(KeyMap.VK_DELETE) }

    override fun onKeyEvent(event: KeyEvent): Boolean {
        val vk = KeyMap.toVk(event.keyCode) ?: return false
        if (event.action == KeyEvent.ACTION_DOWN) pressCombo(vk)
        return true
    }

    /** Аппаратная клавиатура (Bluetooth / DeX / Book Cover): клавиши уходят как есть, с нажатием и отпусканием. */
    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        val c = connection
        val fromKeyboard = event.isFromSource(InputDevice.SOURCE_KEYBOARD) &&
            event.device?.keyboardType == InputDevice.KEYBOARD_TYPE_ALPHABETIC && !event.isVirtualHardKey()
        if (c != null && fromKeyboard) {
            val vk = KeyMap.toVk(event.keyCode)
            if (vk != null) {
                when (event.action) {
                    KeyEvent.ACTION_DOWN -> c.sendKey(vk, true)
                    KeyEvent.ACTION_UP -> c.sendKey(vk, false)
                }
                return true
            }
        }
        // Правая кнопка мыши Android превращает в «Назад» — гасим, она уже ушла на ПК.
        if (event.keyCode == KeyEvent.KEYCODE_BACK && event.isFromSource(InputDevice.SOURCE_MOUSE)) return true
        return super.dispatchKeyEvent(event)
    }

    private fun KeyEvent.isVirtualHardKey() = (flags and KeyEvent.FLAG_VIRTUAL_HARD_KEY) != 0

    private fun pressCombo(vk: Int) {
        val c = connection ?: return
        val mods = latched.toList()
        mods.forEach { c.sendKey(it, true) }
        c.sendKey(vk, true)
        c.sendKey(vk, false)
        mods.asReversed().forEach { c.sendKey(it, false) }
        if (mods.isNotEmpty()) clearLatched()
    }

    private fun sendCombo(vararg vks: Int) {
        val c = connection ?: return
        vks.forEach { c.sendKey(it, true) }
        vks.reversed().forEach { c.sendKey(it, false) }
    }

    private fun clearLatched() {
        latched.clear()
        modifierButtons.values.forEach { it.isSelected = false; it.alpha = 1f }
    }

    private fun buildKeysBar() {
        val row = findViewById<LinearLayout>(R.id.keysRow)
        fun add(label: String, onClick: (Button) -> Unit): Button {
            val b = Button(this, null, 0, R.style.KeyButton)
            b.text = label
            b.isAllCaps = false
            b.setOnClickListener { onClick(b) }
            row.addView(b, LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.MATCH_PARENT))
            return b
        }
        fun modifier(label: String, vk: Int) {
            modifierButtons[vk] = add(label) { b ->
                if (latched.remove(vk)) { b.isSelected = false; b.alpha = 1f }
                else { latched.add(vk); b.isSelected = true; b.alpha = 0.55f }
            }
        }
        fun key(label: String, vk: Int) = add(label) { pressCombo(vk) }

        key("Esc", KeyMap.VK_ESCAPE)
        key("Tab", KeyMap.VK_TAB)
        modifier("Ctrl", KeyMap.VK_LCONTROL)
        modifier("Alt", KeyMap.VK_LMENU)
        modifier("Shift", KeyMap.VK_LSHIFT)
        modifier("Win", KeyMap.VK_LWIN)
        key("←", KeyMap.VK_LEFT)
        key("↑", KeyMap.VK_UP)
        key("↓", KeyMap.VK_DOWN)
        key("→", KeyMap.VK_RIGHT)
        key("Del", KeyMap.VK_DELETE)
        key("Home", KeyMap.VK_HOME)
        key("End", KeyMap.VK_END)
        key("PgUp", KeyMap.VK_PRIOR)
        key("PgDn", KeyMap.VK_NEXT)
        key("Win", KeyMap.VK_LWIN).text = "⊞"
        key("PrtSc", KeyMap.VK_SNAPSHOT)
        for (i in 1..12) key("F$i", KeyMap.VK_F1 + i - 1)
        add("Alt+Tab") { sendCombo(KeyMap.VK_LMENU, KeyMap.VK_TAB) }
        add("Ctrl+C") { sendCombo(KeyMap.VK_LCONTROL, 0x43) }
        add("Ctrl+V") { sendCombo(KeyMap.VK_LCONTROL, 0x56) }
        add("Ctrl+Z") { sendCombo(KeyMap.VK_LCONTROL, 0x5A) }
    }

    // ---------- панель ----------

    private fun setupToolbar() {
        findViewById<View>(R.id.menuHandle).setOnClickListener {
            topBar.visibility = if (topBar.visibility == View.VISIBLE) View.GONE else View.VISIBLE
        }
        findViewById<View>(R.id.btnKeyboard).setOnClickListener { toggleKeyboard() }
        modeButton.setOnClickListener {
            touch.trackpadMode = !touch.trackpadMode
            host = host.copy(trackpadMode = touch.trackpadMode)
            store.save(host)
            updateModeButton()
            Toast.makeText(this, if (touch.trackpadMode) "Режим тачпада" else "Режим прямого касания", Toast.LENGTH_SHORT).show()
        }
        findViewById<View>(R.id.btnMonitor).setOnClickListener { chooseMonitor() }
        findViewById<View>(R.id.btnQuality).setOnClickListener { chooseQuality() }
        findViewById<View>(R.id.btnZoom).setOnClickListener { touch.resetZoom() }
        findViewById<View>(R.id.btnClipboard).setOnClickListener { syncClipboardToPc(force = true) }
        findViewById<View>(R.id.btnTaskMgr).setOnClickListener {
            sendCombo(KeyMap.VK_LCONTROL, KeyMap.VK_LSHIFT, KeyMap.VK_ESCAPE)
        }
        findViewById<View>(R.id.btnDisconnect).setOnClickListener { confirmExit() }
    }

    private fun updateModeButton() {
        modeButton.text = if (touch.trackpadMode) "Тачпад" else "Касание"
    }

    private fun chooseMonitor() {
        if (monitors.size <= 1) {
            Toast.makeText(this, "На ПК один монитор", Toast.LENGTH_SHORT).show()
            return
        }
        val labels = monitors.map { "${it.index + 1}: ${it.width}×${it.height}${if (it.primary) " (основной)" else ""}" }
        AlertDialog.Builder(this)
            .setTitle("Монитор")
            .setSingleChoiceItems(labels.toTypedArray(), currentMonitor) { d, which ->
                currentMonitor = which
                connection?.setMonitor(monitors[which].index)
                touch.resetZoom()
                d.dismiss()
            }
            .show()
    }

    private fun chooseQuality() {
        val items = Quality.entries.map { it.title }.toTypedArray()
        AlertDialog.Builder(this)
            .setTitle("Качество")
            .setSingleChoiceItems(items, host.quality) { d, which ->
                host = host.copy(quality = which)
                store.save(host)
                connection?.setQuality(Quality.entries[which])
                d.dismiss()
            }
            .show()
    }

    private fun syncClipboardToPc(force: Boolean) {
        val c = connection ?: return
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        val text = cm.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString()
        if (text.isNullOrEmpty()) {
            if (force) Toast.makeText(this, "Буфер обмена пуст", Toast.LENGTH_SHORT).show()
            return
        }
        if (!force && text == lastClipboard) return
        lastClipboard = text
        c.sendClipboard(text)
        if (force) Toast.makeText(this, "Текст отправлен в буфер ПК", Toast.LENGTH_SHORT).show()
    }

    private fun confirmExit() {
        AlertDialog.Builder(this)
            .setMessage("Отключиться от ${host.name}?")
            .setPositiveButton("Отключиться") { _, _ -> finish() }
            .setNegativeButton("Остаться", null)
            .show()
    }

    override fun onGenericMotionEvent(event: MotionEvent): Boolean {
        if (event.isFromSource(InputDevice.SOURCE_MOUSE)) return touch.onMouseEvent(event)
        return super.onGenericMotionEvent(event)
    }

    companion object {
        const val EXTRA_HOST_ID = "host_id"
        const val EXTRA_PASSWORD = "password"
    }
}
