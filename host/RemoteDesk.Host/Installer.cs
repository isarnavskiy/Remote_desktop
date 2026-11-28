using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace RemoteDesk.Host;

/// <summary>
/// Автозапуск через Планировщик заданий, а не через папку «Автозагрузка»:
///  * RunLevel=Highest — хост работает с правами администратора без окна UAC при каждом входе,
///    и SendInput может управлять окнами, запущенными от администратора (UIPI);
///  * ExecutionTimeLimit=PT0S — иначе Windows убьёт задачу через 72 часа;
///  * Priority=4 — по умолчанию задачи получают пониженный приоритет 7, это даёт рывки видео;
///  * перезапуск при сбое.
/// </summary>
internal static class Installer
{
    private const string TaskName = "RemoteDesk Host";
    private const string FirewallRule = "RemoteDesk Host (internet)";
    private const string LegacyFirewallRule = "RemoteDesk Host";

    public static int Install(string[] args)
    {
        if (!IsAdmin()) return RelaunchElevated(args);
        bool quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        if (!quiet) ConsoleUi.Open();
        var cfg = HostConfig.Load();

        var exe = Environment.ProcessPath!;
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>RemoteDesk: удалённый доступ с телефона</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(user)}</UserId></LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
                <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>run</Arguments>
                  <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe)!)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
        var xmlPath = Path.Combine(Path.GetTempPath(), "remotedesk-task.xml");
        File.WriteAllText(xmlPath, xml, Encoding.Unicode);

        Console.WriteLine("Создаю задачу автозапуска…");
        int rc = RunTool("schtasks.exe", "/Create", "/TN", TaskName, "/XML", xmlPath, "/F");
        File.Delete(xmlPath);
        if (rc != 0) { Console.WriteLine("Не удалось создать задачу."); if (!quiet) ConsoleUi.Pause(); return rc; }

        Console.WriteLine("Добавляю правило брандмауэра…");
        if (!AddFirewallRule(cfg.Port, exe))
            Console.WriteLine("Правило брандмауэра не добавилось, добавьте вручную (см. docs/SETUP.md).");

        if (quiet) return 0; // мастер сам перезапустит хост через задачу

        Console.WriteLine("Запускаю хост…");
        RunTool("schtasks.exe", "/Run", "/TN", TaskName);

        Console.WriteLine();
        Console.WriteLine("Готово. Хост будет запускаться при входе в Windows (значок щита в трее).");
        Console.WriteLine("Совет: чтобы видеть и подтверждать окна UAC с телефона, выполните");
        Console.WriteLine("        RemoteDeskHost.exe uac-secure-desktop off");
        ConsoleUi.Pause();
        return 0;
    }

    /// <summary>«RemoteDeskHost.exe firewall»: только правило брандмауэра (вызывается и из трея при первом запуске).</summary>
    public static int Firewall(string[] args)
    {
        if (!IsAdmin()) return RelaunchElevated(args);
        var cfg = HostConfig.Load();
        bool ok = AddFirewallRule(cfg.Port, Environment.ProcessPath!);
        bool quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        if (!quiet)
        {
            ConsoleUi.Open();
            Console.WriteLine(ok ? $"Порт {cfg.Port} открыт в брандмауэре." : "Не удалось добавить правило.");
            ConsoleUi.Pause();
        }
        return ok ? 0 : 1;
    }

    /// <summary>Есть ли наше разрешающее правило (проверка работает без прав администратора).</summary>
    public static bool HasAutostart()
    {
        try { return RunTool("schtasks.exe", quietOnError: true, "/Query", "/TN", TaskName) == 0; }
        catch { return false; }
    }

    public static void StartTask() => RunTool("schtasks.exe", quietOnError: true, "/Run", "/TN", TaskName);

    public static bool IsElevated() => IsAdmin();

    public static bool HasFirewallRule()
    {
        try
        {
            return RunTool("netsh.exe", quietOnError: true, "advfirewall", "firewall", "show", "rule", $"name={FirewallRule}") == 0;
        }
        catch
        {
            return true; // не можем проверить — не пристаём к пользователю
        }
    }

    /// <summary>
    /// Удаляет все правила для нашего exe (включая автоматические БЛОКИРУЮЩИЕ, которые Windows создаёт,
    /// если в окне «Разрешить доступ?» нажать «Отмена»; блокирующее правило сильнее разрешающего),
    /// затем добавляет разрешение на порт для всех адресов (нужно для подключения по мобильной сети;
    /// из интернета хост пускает только телефоны с ключом из QR-кода) и всех профилей сети
    /// (домашняя сеть в Windows часто помечена как «Общедоступная»).
    /// </summary>
    private static bool AddFirewallRule(int port, string exe)
    {
        RunTool("netsh.exe", quietOnError: true, "advfirewall", "firewall", "delete", "rule", "name=all", $"program={exe}");
        RunTool("netsh.exe", quietOnError: true, "advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}");
        RunTool("netsh.exe", quietOnError: true, "advfirewall", "firewall", "delete", "rule", $"name={LegacyFirewallRule}");
        int rc = RunTool("netsh.exe", "advfirewall", "firewall", "add", "rule",
            $"name={FirewallRule}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={port}", $"program={exe}",
            "remoteip=any",
            "profile=any", "enable=yes");
        if (rc == 0) Log.Info($"Правило брандмауэра для порта {port} добавлено");
        return rc == 0;
    }

    public static int Uninstall(string[] args)
    {
        if (!IsAdmin()) return RelaunchElevated(args);
        ConsoleUi.Open();
        RunTool("schtasks.exe", "/End", "/TN", TaskName);
        RunTool("schtasks.exe", "/Delete", "/TN", TaskName, "/F");
        RunTool("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}");
        RunTool("netsh.exe", quietOnError: true, "advfirewall", "firewall", "delete", "rule", $"name={LegacyFirewallRule}");
        Console.WriteLine("Автозапуск и правило брандмауэра удалены. Настройки остались в " + Paths.DataDir);
        ConsoleUi.Pause();
        return 0;
    }

    /// <summary>
    /// PromptOnSecureDesktop=0: окно UAC рисуется на обычном рабочем столе, его видно в трансляции,
    /// и хост (с правами администратора) может нажать «Да». Минус: вредонос, работающий
    /// с правами администратора, теоретически тоже сможет «нажать» UAC. Это осознанный компромисс.
    /// </summary>
    public static int SetUacSecureDesktop(string[] args)
    {
        if (!IsAdmin()) return RelaunchElevated(args);
        ConsoleUi.Open();
        var mode = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        if (mode is not ("on" or "off"))
        {
            Console.WriteLine("Использование: RemoteDeskHost.exe uac-secure-desktop off|on");
            ConsoleUi.Pause();
            return 1;
        }
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true)!;
        key.SetValue("PromptOnSecureDesktop", mode == "on" ? 1 : 0, RegistryValueKind.DWord);
        Console.WriteLine(mode == "off"
            ? "UAC теперь показывается на обычном рабочем столе: его видно и можно подтвердить с телефона."
            : "UAC снова на защищённом рабочем столе (с телефона его не видно).");
        ConsoleUi.Pause();
        return 0;
    }

    private static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static int RelaunchElevated(string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit();
            return p?.ExitCode ?? 1;
        }
        catch (Win32Exception)
        {
            MessageBox.Show("Для этой команды нужны права администратора.", "RemoteDesk Host",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static int RunTool(string file, params string[] args) => RunTool(file, false, args);

    private static int RunTool(string file, bool quietOnError, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !quietOnError)
        {
            Console.WriteLine($"  {file} → код {p.ExitCode}: {output.Trim()}");
            Log.Warn($"{file} {string.Join(' ', args)} → {p.ExitCode}: {output.Trim()}");
        }
        return p.ExitCode;
    }
}
