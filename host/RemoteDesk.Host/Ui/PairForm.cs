using System.Text;
using System.Text.Json;
using QRCoder;

namespace RemoteDesk.Host.Ui;

/// <summary>
/// Мастер подключения телефона: QR-код (адреса ПК + отпечаток сертификата + ключ устройства),
/// состояние домашней сети, Tailscale и автозапуска — всё в одном окне, без консоли.
/// </summary>
public sealed class PairForm : Form
{
    private readonly HostConfig _cfg;
    private readonly byte[] _certHash;
    private readonly TrayUi _tray;
    private readonly PairedDevice _device;
    private bool _paired;
    private string _qrAddresses = "";

    private readonly PictureBox _qr = new() { Size = new Size(300, 300), SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 8, 0, 4) };
    private readonly Label _pairStatus = MakeLabel("Ожидание телефона…", 11, FontStyle.Bold);
    private readonly Label _homeStatus = MakeLabel("", 10);
    private readonly Label _awayStatus = MakeLabel("", 10);
    private readonly Button _awayButton = MakeButton("");
    private readonly Label _pcStatus = MakeLabel("", 10);
    private readonly Button _pcButton = MakeButton("Настроить автозапуск (одно подтверждение)");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };

    public PairForm(HostConfig cfg, byte[] certHash, TrayUi tray)
    {
        _cfg = cfg;
        _certHash = certHash;
        _tray = tray;
        _device = cfg.CreatePendingDevice();

        Text = "RemoteDesk — подключение телефона";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 860);
        BackColor = Color.White;
        Icon = SystemIcons.Shield;

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(28, 20, 28, 16),
        };
        Controls.Add(flow);

        flow.Controls.Add(MakeLabel("Подключите телефон", 18, FontStyle.Bold));
        flow.Controls.Add(MakeLabel(
            "1. Установите RemoteDesk на телефон.\n" +
            "2. Откройте приложение и нажмите «Сканировать QR-код».\n" +
            "3. Наведите камеру на этот код. Пароль не нужен.", 10));
        flow.Controls.Add(_qr);
        flow.Controls.Add(_pairStatus);

        flow.Controls.Add(Section("Дома"));
        flow.Controls.Add(_homeStatus);

        flow.Controls.Add(Section("Вне дома — Tailscale"));
        flow.Controls.Add(_awayStatus);
        flow.Controls.Add(_awayButton);
        flow.Controls.Add(MakeLabel(
            "Tailscale — бесплатная защищённая сеть между вашими устройствами. Работает через 4G/5G и любой Wi-Fi, " +
            "порты на роутере открывать не нужно. На телефоне установите Tailscale из Google Play и войдите в тот же аккаунт.",
            9, FontStyle.Regular, Color.DimGray));

        flow.Controls.Add(Section("Этот компьютер"));
        flow.Controls.Add(_pcStatus);
        flow.Controls.Add(_pcButton);

        var manual = new LinkLabel { Text = "Подключение без QR-кода (адрес и пароль)…", AutoSize = true, Margin = new Padding(0, 18, 0, 4) };
        manual.LinkClicked += (_, _) => new ManualForm(_cfg).ShowDialog(this);
        flow.Controls.Add(manual);

        var done = MakeButton("Готово");
        done.Click += (_, _) => Close();
        flow.Controls.Add(done);

        _awayButton.Click += (_, _) => OnAwayButton();
        _pcButton.Click += (_, _) => OnAutostart();
        _tray.DevicePairedEvent += OnPaired;
        _timer.Tick += (_, _) => Refresh_();
        Refresh_();
        _timer.Start();
    }

    private void Refresh_()
    {
        var addrs = NetworkInfo.ConnectableAddresses();
        var joined = string.Join(",", addrs);
        if (joined != _qrAddresses)
        {
            _qrAddresses = joined;
            _qr.Image?.Dispose();
            _qr.Image = RenderQr(BuildPairUri(addrs));
        }

        var lan = addrs.Where(a => !a.StartsWith("100.")).ToList();
        _homeStatus.Text = lan.Count > 0
            ? $"✓  Wi-Fi / локальная сеть: {string.Join(", ", lan)}, порт {_cfg.Port}"
            : "⚠  ПК не подключён к домашней сети";

        switch (TailscaleHelper.State())
        {
            case TailscaleState.Connected:
                _awayStatus.Text = $"✓  Tailscale подключён: {TailscaleHelper.Address()}";
                _awayButton.Visible = false;
                break;
            case TailscaleState.NotConnected:
                _awayStatus.Text = "⚠  Tailscale установлен, но вход не выполнен";
                _awayButton.Text = "Войти в Tailscale";
                _awayButton.Visible = true;
                break;
            default:
                _awayStatus.Text = "○  Tailscale не установлен — подключение будет работать только дома";
                _awayButton.Text = "Установить Tailscale";
                _awayButton.Visible = true;
                break;
        }

        bool autostart = Installer.HasAutostart();
        bool firewall = Installer.HasFirewallRule();
        bool elevated = Installer.IsElevated();
        if (autostart && firewall && elevated)
        {
            _pcStatus.Text = "✓  Автозапуск, брандмауэр и права администратора настроены";
            _pcButton.Visible = false;
        }
        else
        {
            var missing = new List<string>();
            if (!autostart) missing.Add("автозапуск");
            if (!firewall) missing.Add("брандмауэр");
            if (!elevated) missing.Add("права администратора (для окон администратора и UAC)");
            _pcStatus.Text = "⚠  Не настроено: " + string.Join(", ", missing);
            _pcButton.Visible = true;
        }
    }

    private string BuildPairUri(List<string> addrs)
    {
        var payload = new Dictionary<string, object>
        {
            ["v"] = 1,
            ["n"] = Environment.MachineName,
            ["p"] = _cfg.Port,
            ["a"] = addrs,
            ["f"] = B64Url(_certHash),
            ["i"] = _device.Id,
            ["k"] = B64Url(Convert.FromBase64String(_device.Key)),
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        return "remotedesk://pair?d=" + B64Url(json);
    }

    private static Image RenderQr(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10);
        return Image.FromStream(new MemoryStream(png));
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void OnPaired(string name)
    {
        if (IsDisposed) return;
        _paired = true;
        _pairStatus.Text = $"✓  Телефон «{name}» подключён!";
        _pairStatus.ForeColor = Color.SeaGreen;
    }

    private void OnAwayButton()
    {
        if (TailscaleHelper.State() == TailscaleState.NotInstalled)
        {
            TailscaleHelper.Install();
            _awayStatus.Text = "…  Устанавливаю Tailscale. Когда появится окно входа, войдите (Google, Microsoft или Apple).";
        }
        else
        {
            TailscaleHelper.Login();
            _awayStatus.Text = "…  Завершите вход в открывшемся окне браузера";
        }
    }

    private void OnAutostart()
    {
        int rc = Installer.RelaunchElevated(new[] { "install", "--quiet" });
        if (rc != 0)
        {
            MessageBox.Show(this, "Не получилось. Подтвердите запрос прав администратора или запустите «RemoteDeskHost.exe install».",
                "RemoteDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!Installer.IsElevated())
        {
            // Перезапуск через задачу Планировщика — уже с правами администратора и без окна UAC.
            MessageBox.Show(this, "Готово. Хост перезапустится с правами администратора, окно подключения откроется снова.",
                "RemoteDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Program.RestartViaTask();
            return;
        }
        Refresh_();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _tray.DevicePairedEvent -= OnPaired;
        if (!_paired && (_cfg.FindDevice(_device.Id)?.Pending ?? false))
            _cfg.RemoveDevice(_device.Id); // ключ из QR больше не действует
        base.OnFormClosed(e);
    }

    private static Label MakeLabel(string text, float size, FontStyle style = FontStyle.Regular, Color? color = null) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(500, 0),
        Font = new Font("Segoe UI", size, style),
        ForeColor = color ?? Color.FromArgb(30, 30, 30),
        Margin = new Padding(0, 4, 0, 4),
    };

    private static Label Section(string text)
    {
        var l = MakeLabel(text, 12, FontStyle.Bold, Color.FromArgb(37, 99, 235));
        l.Margin = new Padding(0, 16, 0, 2);
        return l;
    }

    private static Button MakeButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Padding = new Padding(10, 4, 10, 4),
        Margin = new Padding(0, 4, 0, 4),
        FlatStyle = FlatStyle.System,
    };
}

/// <summary>Ручное подключение: адреса и пароль (для случаев, когда QR не подходит).</summary>
public sealed class ManualForm : Form
{
    public ManualForm(HostConfig cfg)
    {
        Text = "Подключение без QR-кода";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 330);

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(20) };
        Controls.Add(flow);
        var addrs = NetworkInfo.ConnectableAddresses();
        flow.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(420, 0),
            Text = $"В приложении нажмите «Ввести вручную» и укажите:\n\nАдрес: {string.Join("  или  ", addrs)}\nПорт: {cfg.Port}\n\n" +
                   (cfg.HasPassword ? "Пароль уже задан. Можно сменить:" : "Задайте пароль (от 8 символов):"),
        });
        var p1 = new TextBox { Width = 400, UseSystemPasswordChar = true, PlaceholderText = "Пароль" };
        var p2 = new TextBox { Width = 400, UseSystemPasswordChar = true, PlaceholderText = "Повторите пароль" };
        var ok = new Button { Text = "Сохранить пароль", AutoSize = true, FlatStyle = FlatStyle.System };
        flow.Controls.Add(p1);
        flow.Controls.Add(p2);
        flow.Controls.Add(ok);
        ok.Click += (_, _) =>
        {
            if (p1.Text.Length < 8) { MessageBox.Show(this, "Минимум 8 символов."); return; }
            if (p1.Text != p2.Text) { MessageBox.Show(this, "Пароли не совпадают."); return; }
            Cursor = Cursors.WaitCursor;
            cfg.SetPassword(p1.Text);
            cfg.Save();
            Cursor = Cursors.Default;
            MessageBox.Show(this, "Пароль сохранён.", "RemoteDesk");
            Close();
        };
    }
}
