package com.remotedesk.client.ui

import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.LayoutInflater
import android.view.Menu
import android.view.MenuItem
import android.view.View
import android.view.ViewGroup
import android.widget.ArrayAdapter
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.floatingactionbutton.ExtendedFloatingActionButton
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions
import com.google.mlkit.vision.codescanner.GmsBarcodeScanning
import com.remotedesk.client.data.PairingLink
import com.google.android.material.textfield.TextInputEditText
import com.remotedesk.client.BuildConfig
import com.remotedesk.client.R
import com.remotedesk.client.data.HostEntry
import com.remotedesk.client.data.HostStore
import com.remotedesk.client.data.SecretBox
import com.remotedesk.client.data.WakeOnLan

class MainActivity : AppCompatActivity() {
    private lateinit var store: HostStore
    private lateinit var list: ListView
    private lateinit var empty: View
    private lateinit var banner: TextView
    private var hosts: List<HostEntry> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        store = HostStore(this)
        list = findViewById(R.id.hostList)
        empty = findViewById(R.id.emptyView)
        list.emptyView = empty

        banner = findViewById(R.id.tailscaleBanner)

        findViewById<ExtendedFloatingActionButton>(R.id.addHost).setOnClickListener { scanQr() }
        findViewById<MaterialButton>(R.id.scanButton).setOnClickListener { scanQr() }
        findViewById<MaterialButton>(R.id.manualButton).setOnClickListener { editHost(null) }
        findViewById<TextView>(R.id.hostDownload).setOnClickListener {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(HOST_URL)))
        }
        list.setOnItemClickListener { _, _, pos, _ -> connect(hosts[pos]) }
        list.setOnItemLongClickListener { _, _, pos, _ -> hostMenu(hosts[pos]); true }
        handlePairIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handlePairIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        refresh()
        updateBanner()
    }

    /** QR-код, отсканированный обычной камерой Samsung, открывает приложение по ссылке remotedesk://pair. */
    private fun handlePairIntent(i: Intent?) {
        val data = i?.data?.toString() ?: return
        i.data = null
        pair(data)
    }

    /** Сканер Google (без разрешения на камеру, интерфейс от Play Services). */
    private fun scanQr() {
        val options = GmsBarcodeScannerOptions.Builder()
            .setBarcodeFormats(Barcode.FORMAT_QR_CODE)
            .enableAutoZoom()
            .build()
        GmsBarcodeScanning.getClient(this, options).startScan()
            .addOnSuccessListener { code -> code.rawValue?.let { pair(it) } }
            .addOnFailureListener {
                Toast.makeText(this, "Сканер недоступен: ${it.message}. Отсканируйте код камерой телефона.", Toast.LENGTH_LONG).show()
            }
    }

    private fun pair(text: String) {
        val parsed = PairingLink.parse(text)
        if (parsed == null) {
            Toast.makeText(this, "Это не QR-код RemoteDesk", Toast.LENGTH_LONG).show()
            return
        }
        if (parsed.addresses.isEmpty()) {
            Toast.makeText(this, "ПК не подключён к сети. Проверьте интернет на ПК и откройте QR-код снова.", Toast.LENGTH_LONG).show()
            return
        }
        val entry = PairingLink.save(store, parsed)
        refresh()
        Toast.makeText(this, "${entry.name} добавлен", Toast.LENGTH_SHORT).show()
        startActivity(Intent(this, SessionActivity::class.java).putExtra(SessionActivity.EXTRA_HOST_ID, entry.id))
    }

    /** Подсказка про доступ вне дома: показываем, только если она чем-то поможет. */
    private fun updateBanner() {
        val anyTs = hosts.any { h -> h.allAddresses().any { NetworkHints.isTailscale(it) } }
        val installed = NetworkHints.isTailscaleInstalled(this)
        val net = NetworkHints.netState(this)
        val (text, action) = when {
            hosts.isEmpty() -> null to null
            anyTs && !installed -> "🌍 Чтобы подключаться вне дома, установите Tailscale и войдите в тот же аккаунт, что на ПК  ›" to
                NetworkHints.Action.INSTALL_TAILSCALE
            anyTs && !net.wifi && !net.vpn -> "🌍 Вы не дома: включите Tailscale, чтобы подключиться к ПК  ›" to
                NetworkHints.Action.OPEN_TAILSCALE
            !anyTs && !net.wifi -> "🏠 Сейчас доступно только из домашнего Wi-Fi. Для доступа отовсюду включите Tailscale на ПК (трей → «Подключить телефон»)." to null
            else -> null to null
        }
        banner.visibility = if (text == null) View.GONE else View.VISIBLE
        banner.text = text
        banner.setOnClickListener { action?.let { NetworkHints.perform(this, it) } }
    }

    private fun refresh() {
        hosts = store.all()
        findViewById<View>(R.id.addHost).visibility = if (hosts.isEmpty()) View.GONE else View.VISIBLE
        list.adapter = object : ArrayAdapter<HostEntry>(this, R.layout.item_host, hosts) {
            override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
                val v = convertView ?: LayoutInflater.from(context).inflate(R.layout.item_host, parent, false)
                val h = hosts[position]
                v.findViewById<TextView>(R.id.hostName).text = h.name
                val addrs = h.allAddresses()
                val where = buildList {
                    if (addrs.any { !NetworkHints.isTailscale(it) }) add("дома")
                    if (addrs.any { NetworkHints.isTailscale(it) }) add("вне дома")
                }.joinToString(" и ")
                v.findViewById<TextView>(R.id.hostAddress).text =
                    (if (where.isNotEmpty()) "Доступен $where" else h.address) +
                        if (h.pinSha256 == null) " · не подтверждён" else " · 🔒"
                return v
            }
        }
    }

    private fun connect(h: HostEntry) {
        if (h.isPaired || (h.encryptedPassword != null && SecretBox.decrypt(h.encryptedPassword) != null)) {
            startActivity(Intent(this, SessionActivity::class.java).putExtra(SessionActivity.EXTRA_HOST_ID, h.id))
            return
        }
        // Пароль не сохранён — спросить.
        val view = layoutInflater.inflate(R.layout.dialog_password, null)
        val input = view.findViewById<TextInputEditText>(R.id.password)
        AlertDialog.Builder(this)
            .setTitle(h.name)
            .setView(view)
            .setPositiveButton("Подключиться") { _, _ ->
                startActivity(
                    Intent(this, SessionActivity::class.java)
                        .putExtra(SessionActivity.EXTRA_HOST_ID, h.id)
                        .putExtra(SessionActivity.EXTRA_PASSWORD, input.text?.toString() ?: ""),
                )
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun hostMenu(h: HostEntry) {
        val items = arrayOf("Изменить", "Разбудить (Wake-on-LAN)", "Сбросить отпечаток сертификата", "Удалить")
        AlertDialog.Builder(this)
            .setTitle(h.name)
            .setItems(items) { _, which ->
                when (which) {
                    0 -> editHost(h)
                    1 -> wake(h)
                    2 -> confirm("Сбросить отпечаток? При следующем подключении его нужно будет сверить заново.") {
                        store.save(h.copy(pinSha256 = null)); refresh()
                    }
                    3 -> confirm("Удалить ${h.name}?") { store.delete(h.id); refresh() }
                }
            }
            .show()
    }

    private fun wake(h: HostEntry) {
        if (WakeOnLan.parseMac(h.mac) == null) {
            Toast.makeText(this, "Укажите MAC-адрес ПК в настройках", Toast.LENGTH_LONG).show()
            return
        }
        Thread {
            val ok = WakeOnLan.send(h.mac, h.address)
            runOnUiThread {
                Toast.makeText(
                    this,
                    if (ok) "Пакет отправлен. Работает только в той же Wi-Fi сети, что и ПК." else "Неверный MAC",
                    Toast.LENGTH_LONG,
                ).show()
            }
        }.start()
    }

    private fun editHost(existing: HostEntry?) {
        val view = layoutInflater.inflate(R.layout.dialog_host, null)
        val name = view.findViewById<TextInputEditText>(R.id.name)
        val address = view.findViewById<TextInputEditText>(R.id.address)
        val port = view.findViewById<TextInputEditText>(R.id.port)
        val password = view.findViewById<TextInputEditText>(R.id.password)
        val mac = view.findViewById<TextInputEditText>(R.id.mac)
        val savePassword = view.findViewById<com.google.android.material.materialswitch.MaterialSwitch>(R.id.savePassword)

        existing?.let {
            name.setText(it.name)
            address.setText(it.address)
            port.setText(it.port.toString())
            mac.setText(it.mac)
            savePassword.isChecked = it.encryptedPassword != null
            password.hint = if (it.encryptedPassword != null) "Пароль (оставьте пустым, чтобы не менять)" else "Пароль"
        } ?: port.setText("47800")

        val dialog = AlertDialog.Builder(this)
            .setTitle(if (existing == null) "Новый компьютер" else "Изменить")
            .setView(view)
            .setPositiveButton("Сохранить", null)
            .setNegativeButton("Отмена", null)
            .create()
        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
                val addr = address.text?.toString()?.trim().orEmpty()
                val p = port.text?.toString()?.toIntOrNull() ?: 47800
                if (addr.isEmpty()) { address.error = "Укажите адрес"; return@setOnClickListener }
                if (p !in 1..65535) { port.error = "Неверный порт"; return@setOnClickListener }
                val macText = mac.text?.toString()?.trim().orEmpty()
                if (macText.isNotEmpty() && WakeOnLan.parseMac(macText) == null) {
                    mac.error = "Формат: AA:BB:CC:DD:EE:FF"; return@setOnClickListener
                }
                val pw = password.text?.toString().orEmpty()
                val encrypted = when {
                    !savePassword.isChecked -> null
                    pw.isNotEmpty() -> SecretBox.encrypt(pw)
                    else -> existing?.encryptedPassword
                }
                val base = existing ?: HostEntry(name = "", address = "")
                store.save(
                    base.copy(
                        name = name.text?.toString()?.trim().takeUnless { it.isNullOrEmpty() } ?: addr,
                        address = addr,
                        port = p,
                        mac = macText,
                        encryptedPassword = encrypted,
                        // Смена адреса (LAN → Tailscale) не сбрасывает отпечаток: сертификат ПК тот же.
                        pinSha256 = base.pinSha256,
                    ),
                )
                refresh()
                dialog.dismiss()
            }
        }
        dialog.show()
    }

    private fun confirm(message: String, action: () -> Unit) {
        AlertDialog.Builder(this)
            .setMessage(message)
            .setPositiveButton("Да") { _, _ -> action() }
            .setNegativeButton("Нет", null)
            .show()
    }

    override fun onCreateOptionsMenu(menu: Menu): Boolean {
        menu.add(0, 3, 0, "Добавить вручную")
        menu.add(0, 1, 1, "Как настроить ПК")
        menu.add(0, 2, 2, "О приложении")
        return true
    }

    override fun onOptionsItemSelected(item: MenuItem): Boolean {
        when (item.itemId) {
            1 -> startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(SETUP_URL)))
            3 -> editHost(null)
            2 -> AlertDialog.Builder(this)
                .setTitle("RemoteDesk ${BuildConfig.VERSION_NAME}")
                .setMessage(
                    "Удалённый доступ к своему ПК с Windows.\n\n" +
                        "Жесты (режим тачпада):\n" +
                        "• касание — клик, двойное касание — двойной клик\n" +
                        "• долгое нажатие или касание двумя пальцами — правый клик\n" +
                        "• два пальца — прокрутка, щипок — масштаб\n" +
                        "• двойное касание и ведение — перетаскивание\n" +
                        "• три пальца — клавиатура\n" +
                        "• кнопка ≡ сверху — панель управления",
                )
                .setPositiveButton("OK", null)
                .show()
        }
        return true
    }

    companion object {
        private const val SETUP_URL = "https://github.com/isarnavskiy/Remote_desktop/blob/main/docs/SETUP.md"
        private const val HOST_URL = "https://github.com/isarnavskiy/Remote_desktop/releases/latest"
    }
}
