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
import com.google.android.material.floatingactionbutton.FloatingActionButton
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
    private var hosts: List<HostEntry> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        store = HostStore(this)
        list = findViewById(R.id.hostList)
        empty = findViewById(R.id.emptyView)
        list.emptyView = empty

        findViewById<FloatingActionButton>(R.id.addHost).setOnClickListener { editHost(null) }
        list.setOnItemClickListener { _, _, pos, _ -> connect(hosts[pos]) }
        list.setOnItemLongClickListener { _, _, pos, _ -> hostMenu(hosts[pos]); true }
    }

    override fun onResume() {
        super.onResume()
        refresh()
    }

    private fun refresh() {
        hosts = store.all()
        list.adapter = object : ArrayAdapter<HostEntry>(this, R.layout.item_host, hosts) {
            override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
                val v = convertView ?: LayoutInflater.from(context).inflate(R.layout.item_host, parent, false)
                val h = hosts[position]
                v.findViewById<TextView>(R.id.hostName).text = h.name
                v.findViewById<TextView>(R.id.hostAddress).text =
                    "${h.address}:${h.port}" + if (h.pinSha256 == null) " · не подтверждён" else " · 🔒"
                return v
            }
        }
    }

    private fun connect(h: HostEntry) {
        if (h.encryptedPassword != null && SecretBox.decrypt(h.encryptedPassword) != null) {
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
        menu.add(0, 1, 0, "Как настроить ПК")
        menu.add(0, 2, 1, "О приложении")
        return true
    }

    override fun onOptionsItemSelected(item: MenuItem): Boolean {
        when (item.itemId) {
            1 -> startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(SETUP_URL)))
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
    }
}
