using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RemoteDesk.Host;

public static class NetworkInfo
{
    public static IEnumerable<(string Address, string Interface)> LocalAddresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                yield return (ua.Address.ToString(), ni.Name);
            }
        }
    }

    public static bool IsTailscale(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }

    /// <summary>
    /// Адреса, по которым телефон может достучаться до ПК: сначала домашняя сеть (адаптеры со шлюзом),
    /// затем Tailscale. Виртуальные адаптеры (Hyper-V, WSL, VirtualBox, VMware) и 169.254.x.x отбрасываются.
    /// Этот список попадает в QR-код и обновляется на телефоне при каждом подключении.
    /// </summary>
    public static List<string> ConnectableAddresses()
    {
        var lan = new List<(string Addr, bool Gateway)>();
        var tailscale = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var name = (ni.Name + " " + ni.Description).ToLowerInvariant();
            bool virtualAdapter = name.Contains("vethernet") || name.Contains("hyper-v") || name.Contains("virtualbox")
                                  || name.Contains("vmware") || name.Contains("wsl") || name.Contains("docker")
                                  || name.Contains("virtual") || name.Contains("loopback");
            var props = ni.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                             && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in props.UnicastAddresses)
            {
                var a = ua.Address;
                if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = a.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                if (IsTailscale(a)) { tailscale.Add(a.ToString()); continue; }
                if (virtualAdapter) continue;
                lan.Add((a.ToString(), hasGateway));
            }
        }
        // Адаптеры без шлюза (мосты Docker/WSL вроде 172.17.0.1, прямые кабели) телефону не доступны —
        // отдаём их, только если других вариантов нет.
        var reachable = lan.Any(x => x.Gateway) ? lan.Where(x => x.Gateway) : lan;
        return reachable.Select(x => x.Addr).Concat(tailscale).Distinct().ToList();
    }
}

public enum TailscaleState { NotInstalled, NotConnected, Connected }

/// <summary>Помощник для Tailscale на ПК: определить состояние, установить, войти.</summary>
public static class TailscaleHelper
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale");
    private static string Cli => Path.Combine(Dir, "tailscale.exe");
    private static string Gui => Path.Combine(Dir, "tailscale-ipn.exe");

    public static string? Address()
    {
        foreach (var (addr, _) in NetworkInfo.LocalAddresses())
            if (IPAddress.TryParse(addr, out var ip) && NetworkInfo.IsTailscale(ip)) return addr;
        return null;
    }

    public static TailscaleState State()
    {
        if (Address() != null) return TailscaleState.Connected;
        return File.Exists(Cli) || File.Exists(Gui) ? TailscaleState.NotConnected : TailscaleState.NotInstalled;
    }

    /// <summary>Тихая установка через winget (есть в Windows 11), иначе — страница загрузки.</summary>
    public static void Install()
    {
        try
        {
            var psi = new ProcessStartInfo("winget.exe")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized,
            };
            foreach (var a in new[] { "install", "--id", "Tailscale.Tailscale", "-e", "--silent",
                         "--accept-source-agreements", "--accept-package-agreements" })
                psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch
        {
            OpenUrl("https://tailscale.com/download/windows");
        }
    }

    /// <summary>Открывает вход в Tailscale (в браузере).</summary>
    public static void Login()
    {
        try
        {
            if (File.Exists(Gui)) Process.Start(new ProcessStartInfo(Gui) { UseShellExecute = true });
            if (File.Exists(Cli))
                Process.Start(new ProcessStartInfo(Cli, "login") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Не удалось запустить вход в Tailscale: " + ex.Message);
        }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
