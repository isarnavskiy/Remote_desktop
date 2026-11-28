using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteDesk.Host.Ui;

/// <summary>То, что нужно сеансу от «рабочего стола»: уведомления, буфер обмена, запрет сна.</summary>
public interface IHostUi
{
    event Action<string>? LocalClipboardChanged;
    void Notify(string title, string text);
    void SessionStarted(string clientName, string remote);
    void SessionEnded();
    void SetClipboard(string text);
    void DevicePaired(string name);
}

/// <summary>
/// Значок в трее. Работает в UI-потоке (STA), там же живут буфер обмена и
/// SetThreadExecutionState — им нужен постоянный поток с циклом сообщений.
/// </summary>
public sealed class TrayUi : ApplicationContext, IHostUi
{
    private readonly NotifyIcon _icon;
    private readonly SynchronizationContext _ui;
    private readonly System.Windows.Forms.Timer _clipboardTimer;
    private readonly string _fingerprint;
    private readonly int _port;
    private readonly HostConfig _cfg;
    private readonly byte[] _certHash;
    private readonly ToolStripMenuItem _devicesItem;
    private PairForm? _pairForm;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _disconnectItem;
    private uint _clipboardSeq;
    private string? _lastRemoteClipboard;
    private bool _sessionActive;

    public event Action<string>? LocalClipboardChanged;
    public event Action? DisconnectRequested;
    public event Action<string>? DevicePairedEvent;

    public TrayUi(HostConfig cfg, byte[] certHash)
    {
        _cfg = cfg;
        _certHash = certHash;
        _fingerprint = Net.CertificateManager.FormatFingerprint(certHash);
        _port = cfg.Port;
        var fingerprint = _fingerprint;
        var port = _port;
        _ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(_ui);

        _statusItem = new ToolStripMenuItem($"Ожидание подключения (порт {port})") { Enabled = false };
        _disconnectItem = new ToolStripMenuItem("Отключить клиента", null, (_, _) => DisconnectRequested?.Invoke())
        {
            Enabled = false,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("RemoteDesk Host") { Enabled = false, Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("📱 Подключить телефон…", null, (_, _) => ShowPairing())
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        });
        _devicesItem = new ToolStripMenuItem("Привязанные телефоны");
        menu.Items.Add(_devicesItem);
        menu.Opening += (_, _) => RebuildDevicesMenu();
        menu.Items.Add(new ToolStripMenuItem($"Отпечаток: {fingerprint}", null, (_, _) => ShowFingerprint()));
        menu.Items.Add(new ToolStripMenuItem("Адреса этого ПК…", null, (_, _) => ShowAddresses()));
        menu.Items.Add(_disconnectItem);
        menu.Items.Add(new ToolStripMenuItem("Открыть папку с логами", null, (_, _) => OpenLogs()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitThread()));

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "RemoteDesk: ожидание",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => ShowPairing();

        _clipboardSeq = GetClipboardSequenceNumber();
        _clipboardTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _clipboardTimer.Tick += (_, _) => PollClipboard();
        _clipboardTimer.Start();
    }

    public void Notify(string title, string text) =>
        _ui.Post(_ => _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.Info), null);

    public void SessionStarted(string clientName, string remote) => _ui.Post(_ =>
    {
        _sessionActive = true;
        _statusItem.Text = $"Подключён: {clientName} ({remote})";
        _icon.Text = Truncate($"RemoteDesk: {clientName}", 63);
        _disconnectItem.Enabled = true;
        // Не даём ПК уснуть и погасить экран, пока идёт сеанс:
        // Desktop Duplication не отдаёт кадры с выключенного дисплея.
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        _clipboardSeq = GetClipboardSequenceNumber();
    }, null);

    public void SessionEnded() => _ui.Post(_ =>
    {
        _sessionActive = false;
        _statusItem.Text = $"Ожидание подключения (порт {_port})";
        _icon.Text = "RemoteDesk: ожидание";
        _disconnectItem.Enabled = false;
        SetThreadExecutionState(ES_CONTINUOUS);
    }, null);

    public void SetClipboard(string text) => _ui.Post(_ =>
    {
        if (string.IsNullOrEmpty(text)) return;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                _lastRemoteClipboard = text;
                Clipboard.SetText(text);
                break;
            }
            catch (ExternalException)
            {
                Thread.Sleep(50); // буфер занят другим приложением
            }
        }
        _clipboardSeq = GetClipboardSequenceNumber();
    }, null);

    public void DevicePaired(string name) => _ui.Post(_ =>
    {
        DevicePairedEvent?.Invoke(name);
        _icon.ShowBalloonTip(5000, "RemoteDesk", $"Телефон «{name}» привязан", ToolTipIcon.Info);
    }, null);

    public void RequestShowPairing() => _ui.Post(_ => ShowPairing(), null);

    public void ShowPairing()
    {
        try
        {
            if (_pairForm is not { IsDisposed: false })
                _pairForm = new PairForm(_cfg, _certHash, this);
            if (_pairForm.WindowState == FormWindowState.Minimized) _pairForm.WindowState = FormWindowState.Normal;
            // Окно из трея Windows любит открывать «за» другими: на мгновение поверх всех.
            _pairForm.TopMost = true;
            _pairForm.Show();
            _pairForm.Activate();
            _pairForm.TopMost = false;
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось открыть окно подключения", ex);
            MessageBox.Show("Не удалось открыть окно подключения:\n" + ex.Message + "\n\nПодробности в " + Paths.LogFile,
                "RemoteDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RebuildDevicesMenu()
    {
        _devicesItem.DropDownItems.Clear();
        List<PairedDevice> devices;
        lock (_cfg.Sync) devices = _cfg.Devices.Where(d => !d.Pending).ToList();
        if (devices.Count == 0)
        {
            _devicesItem.DropDownItems.Add(new ToolStripMenuItem("нет") { Enabled = false });
            return;
        }
        foreach (var d in devices)
        {
            var seen = d.LastSeenUtc?.ToLocalTime().ToString("dd.MM HH:mm") ?? "—";
            var item = new ToolStripMenuItem($"{d.Name}   (был {seen})");
            item.DropDownItems.Add(new ToolStripMenuItem("Отвязать", null, (_, _) =>
            {
                if (MessageBox.Show($"Отвязать «{d.Name}»? Этот телефон больше не сможет подключиться без нового QR-кода.",
                        "RemoteDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _cfg.RemoveDevice(d.Id);
                    DisconnectRequested?.Invoke();
                }
            }));
            _devicesItem.DropDownItems.Add(item);
        }
    }

    private void PollClipboard()
    {
        uint seq = GetClipboardSequenceNumber();
        if (seq == _clipboardSeq) return;
        _clipboardSeq = seq;
        if (!_sessionActive) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText();
            if (text.Length == 0 || text.Length > 1_000_000 || text == _lastRemoteClipboard) return;
            _lastRemoteClipboard = text;
            LocalClipboardChanged?.Invoke(text);
        }
        catch (ExternalException)
        {
            // занято, попробуем на следующем тике
            _clipboardSeq = 0;
        }
    }

    private void ShowFingerprint() => MessageBox.Show(
        $"Отпечаток сертификата этого ПК:\n\n{_fingerprint}\n\n" +
        "При первом подключении телефон покажет отпечаток. Он должен совпасть с этим. " +
        "Если не совпадает, не подключайтесь: кто-то может перехватывать соединение.",
        "RemoteDesk: отпечаток", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private void ShowAddresses()
    {
        var lan = NetworkInfo.LanAddresses();
        var net = NetworkInfo.InternetAddresses(_port);
        var st = Net.PortMapper.Current?.Status;
        string inet = st?.State switch
        {
            Net.InternetState.Open => "порт открыт на роутере",
            Net.InternetState.NoUpnp => "роутер не открыл порт автоматически (UPnP)",
            Net.InternetState.Cgnat => "провайдер выдаёт серый IP (CGNAT)",
            Net.InternetState.Disabled => "выключено",
            _ => "проверяется",
        };
        MessageBox.Show(
            "Дома (порт " + _port + "):\n" + string.Join("\n", lan) +
            "\n\nИз интернета: " + inet + (net.Count > 0 ? "\n" + string.Join("\n", net) : ""),
            "RemoteDesk: адреса", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void OpenLogs()
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", Paths.DataDir) { UseShellExecute = true }); }
        catch { }
    }

    protected override void ExitThreadCore()
    {
        _clipboardTimer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        SetThreadExecutionState(ES_CONTINUOUS);
        base.ExitThreadCore();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001, ES_DISPLAY_REQUIRED = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
