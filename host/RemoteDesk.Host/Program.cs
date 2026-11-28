using System.Runtime.InteropServices;
using System.Text;
using RemoteDesk.Host.Net;
using RemoteDesk.Host.Ui;

namespace RemoteDesk.Host;

internal static class Program
{
    private const string Usage = """
        RemoteDesk Host — сервер удалённого рабочего стола для Android-клиента.

        Команды:
          RemoteDeskHost.exe                 запуск (значок в трее); при первом запуске — окно с QR-кодом
          RemoteDeskHost.exe setup           задать пароль для ручного подключения (без QR)
          RemoteDeskHost.exe install         автозапуск с правами администратора + правило брандмауэра
          RemoteDeskHost.exe firewall        только открыть порт в брандмауэре
          RemoteDeskHost.exe uninstall       убрать автозапуск и правило брандмауэра
          RemoteDeskHost.exe console         запуск с выводом лога в консоль (отладка)
          RemoteDeskHost.exe fingerprint     показать отпечаток сертификата
          RemoteDeskHost.exe reset-cert      пересоздать сертификат (телефон попросит подтвердить заново)
          RemoteDeskHost.exe uac-secure-desktop off|on
                                             окна UAC на обычном рабочем столе (видны удалённо) или на защищённом
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Log.Init();

        var cmd = args.Length > 0 ? args[0].Trim().TrimStart('-', '/').ToLowerInvariant() : "run";
        try
        {
            switch (cmd)
            {
                case "run":
                    return Run(withConsole: false);
                case "console":
                    return Run(withConsole: true);
                case "setup":
                    ConsoleUi.Open();
                    Setup(force: true);
                    ConsoleUi.Pause();
                    return 0;
                case "fingerprint":
                    ConsoleUi.Open();
                    using (var cert = CertificateManager.LoadOrCreate())
                        Console.WriteLine("Отпечаток: " + CertificateManager.FormatFingerprint(CertificateManager.Sha256(cert)));
                    ConsoleUi.Pause();
                    return 0;
                case "reset-cert":
                    ConsoleUi.Open();
                    CertificateManager.Delete();
                    using (var cert = CertificateManager.LoadOrCreate())
                        Console.WriteLine("Новый отпечаток: " + CertificateManager.FormatFingerprint(CertificateManager.Sha256(cert)));
                    Console.WriteLine("Перезапустите хост. На телефоне сбросьте отпечаток в настройках ПК.");
                    ConsoleUi.Pause();
                    return 0;
                case "install":
                    return Installer.Install(args);
                case "firewall":
                    return Installer.Firewall(args);
                case "uninstall":
                    return Installer.Uninstall(args);
                case "uac-secure-desktop":
                    return Installer.SetUacSecureDesktop(args);
                case "selftest":
                    return SelfTest.Run(args);
                default:
                    ConsoleUi.Open();
                    Console.WriteLine(Usage);
                    ConsoleUi.Pause();
                    return cmd is "help" or "h" or "?" ? 0 : 1;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Необработанная ошибка", ex);
            MessageBox.Show(ex.Message, "RemoteDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    private const string MutexName = @"Local\RemoteDeskHost";
    private const string ShowEventName = @"Local\RemoteDeskHost.ShowPairing";

    private static int Run(bool withConsole)
    {
        // Ждём несколько секунд: при перезапуске через задачу старый экземпляр ещё закрывается.
        using var mutex = new Mutex(false, MutexName);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        bool owned;
        try
        {
            owned = mutex.WaitOne(0);
            if (!owned)
            {
                // Хост уже запущен (часто — свёрнут в трей): просим его показать окно с QR-кодом.
                showEvent.Set();
                owned = mutex.WaitOne(TimeSpan.FromSeconds(8)); // успеем, если старый экземпляр как раз перезапускается
            }
        }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            if (withConsole) { ConsoleUi.Open(); Console.WriteLine("Хост уже запущен."); ConsoleUi.Pause(); }
            return 0;
        }

        try
        {
            if (withConsole)
            {
                ConsoleUi.Open();
                Log.ConsoleEnabled = true;
            }

            var cfg = HostConfig.Load();
            cfg.Save(); // создаёт config.json при первом запуске

            using var cert = CertificateManager.LoadOrCreate();
            var certHash = CertificateManager.Sha256(cert);
            Log.Info($"RemoteDesk Host запущен. Порт {cfg.Port}, отпечаток {CertificateManager.FormatFingerprint(certHash)}, " +
                     $"администратор: {Installer.IsElevated()}, exe: {Environment.ProcessPath}");
            Log.Info("Адреса: " + string.Join(", ", NetworkInfo.LocalAddresses().Select(a => $"{a.Address} ({a.Interface})")));

            using var cts = new CancellationTokenSource();
            var ui = new TrayUi(cfg, certHash);
            var server = new RemoteServer(cfg, cert, ui);
            ui.DisconnectRequested += server.DisconnectActive;

            var serverTask = Task.Run(() => server.RunAsync(cts.Token));
            using var portMapper = new PortMapper(cfg);
            portMapper.Start();
            serverTask.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception!.GetBaseException();
                    Log.Error("Сервер остановился", ex);
                    MessageBox.Show(
                        $"Не удалось запустить сервер на порту {cfg.Port}:\n{ex.Message}\n\nВозможно, хост уже запущен или порт занят.",
                        "RemoteDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    ui.ExitThread();
                }
            }, TaskScheduler.Default);

            // Повторный запуск exe, пока хост работает, открывает окно с QR-кодом.
            var showThread = new Thread(() =>
            {
                while (true)
                {
                    showEvent.WaitOne();
                    ui.RequestShowPairing();
                }
            }) { IsBackground = true, Name = "show-pairing" };
            showThread.Start();

            // Пока не привязан ни один телефон — сразу окно с QR-кодом (там же брандмауэр и автозапуск).
            if (!cfg.HasPairedDevices) ui.ShowPairing();
            else EnsureFirewall(cfg);

            Application.Run(ui);
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
            Log.Info("RemoteDesk Host остановлен");
            return 0;
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    /// <summary>Перезапуск через задачу Планировщика (с правами администратора, без окна UAC).</summary>
    public static void RestartViaTask()
    {
        Installer.StartTask(); // новый экземпляр подождёт, пока этот освободит мьютекс
        Application.Exit();
    }

    /// <summary>
    /// Без правила брандмауэра Windows молча отбрасывает входящие пакеты, а телефон видит только
    /// «ПК не отвечает (таймаут)». Поэтому при запуске проверяем правило и предлагаем добавить.
    /// </summary>
    private static void EnsureFirewall(HostConfig cfg)
    {
        if (Installer.HasFirewallRule()) return;
        Log.Warn("Правило брандмауэра не найдено");
        if (Installer.IsElevated())
        {
            // Запущены задачей автозапуска с правами администратора — обновляем правило молча.
            Installer.Firewall(new[] { "firewall", "--quiet" });
            if (Installer.HasFirewallRule()) return;
        }
        var answer = MessageBox.Show(
            $"Брандмауэр Windows не пропускает подключения к порту {cfg.Port}: телефон будет писать «ПК не отвечает».\n\n" +
            "Открыть порт? Из интернета будут пускаться только телефоны, привязанные по QR-коду. (понадобятся права администратора)",
            "RemoteDesk Host", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer != DialogResult.Yes) return;
        int rc = Installer.RelaunchElevated(new[] { "firewall", "--quiet" });
        if (rc != 0 || !Installer.HasFirewallRule())
            MessageBox.Show("Не удалось добавить правило. Запустите «RemoteDeskHost.exe install» от имени администратора.",
                "RemoteDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private static void Setup(bool force)
    {
        var cfg = HostConfig.Load();
        Console.WriteLine("=== Настройка RemoteDesk Host ===");
        Console.WriteLine();
        if (cfg.HasPassword && !force) return;

        Console.WriteLine("Придумайте пароль для подключения с телефона (минимум 8 символов).");
        Console.WriteLine("Совет: длинная фраза надёжнее короткого сложного пароля.");
        string password;
        while (true)
        {
            Console.Write("Пароль: ");
            password = ConsoleUi.ReadPassword();
            if (password.Length < 8) { Console.WriteLine("Слишком короткий."); continue; }
            Console.Write("Повторите: ");
            if (ConsoleUi.ReadPassword() != password) { Console.WriteLine("Не совпадает, ещё раз."); continue; }
            break;
        }

        Console.Write($"Порт [{cfg.Port}]: ");
        var portText = Console.ReadLine();
        if (int.TryParse(portText, out int port) && port is > 1024 and < 65536) cfg.Port = port;

        Console.WriteLine("Считаю ключ из пароля…");
        cfg.SetPassword(password);
        cfg.Save();

        using var cert = CertificateManager.LoadOrCreate();
        Console.WriteLine();
        Console.WriteLine("Готово. Отпечаток сертификата этого ПК:");
        Console.WriteLine();
        Console.WriteLine("    " + CertificateManager.FormatFingerprint(CertificateManager.Sha256(cert)));
        Console.WriteLine();
        Console.WriteLine("Телефон покажет его при первом подключении: сверьте символы.");
        Console.WriteLine("Адреса этого ПК:");
        foreach (var (addr, iface) in NetworkInfo.LocalAddresses())
            Console.WriteLine($"    {addr}   ({iface})");
        Console.WriteLine();
        Console.WriteLine("Проще подключать телефон по QR-коду: значок RemoteDesk в трее → «Подключить телефон».");
    }
}

internal static class ConsoleUi
{
    private static bool _opened;

    public static void Open()
    {
        if (_opened) return;
        // Приложение собрано как WinExe (без окна). Консоль создаём только когда она нужна.
        // Всегда отдельное окно: при подключении к родительскому cmd ввод пароля конфликтует с самим cmd.
        AllocConsole();
        _opened = true;
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.InputEncoding = Encoding.UTF8;
        }
        catch { }
        Console.WriteLine();
    }

    public static void Pause()
    {
        if (!_opened) return;
        Console.WriteLine();
        Console.WriteLine("Нажмите любую клавишу…");
        try { Console.ReadKey(true); } catch { }
    }

    public static void Close()
    {
        if (!_opened) return;
        FreeConsole();
        _opened = false;
    }

    public static string ReadPassword()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return sb.ToString(); }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); }
                continue;
            }
            if (!char.IsControl(key.KeyChar)) { sb.Append(key.KeyChar); Console.Write('*'); }
        }
    }

    [DllImport("kernel32.dll")] private static extern bool AllocConsole();
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
}
