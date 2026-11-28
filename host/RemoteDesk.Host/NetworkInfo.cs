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

    /// <summary>
    /// Адреса, по которым телефон может достучаться до ПК: сначала домашняя сеть (адаптеры со шлюзом),
    /// затем внешний адрес из интернета (проброс порта на роутере) и глобальный IPv6.
    /// Виртуальные адаптеры (Hyper-V, WSL, VirtualBox, VMware, Docker) и 169.254.x.x отбрасываются.
    /// Этот список попадает в QR-код и обновляется на телефоне при каждом подключении.
    /// </summary>
    public static List<string> ConnectableAddresses(int port) =>
        LanAddresses().Concat(InternetAddresses(port)).Distinct().ToList();

    public static List<string> LanAddresses()
    {
        var lan = new List<(string Addr, bool Gateway)>();
        foreach (var (ni, props, hasGateway) in RealAdapters())
            foreach (var ua in props.UnicastAddresses)
            {
                var a = ua.Address;
                if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = a.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                lan.Add((a.ToString(), hasGateway));
            }
        // Адаптеры без шлюза (мосты Docker/WSL вроде 172.17.0.1, прямые кабели) телефону не доступны —
        // отдаём их, только если других вариантов нет.
        var reachable = lan.Any(x => x.Gateway) ? lan.Where(x => x.Gateway) : lan;
        return reachable.Select(x => x.Addr).Distinct().ToList();
    }

    /// <summary>Внешний IPv4 (через роутер) и постоянный глобальный IPv6 — для подключения по мобильной сети.</summary>
    public static List<string> InternetAddresses(int port)
    {
        var list = new List<string>();
        var st = Net.PortMapper.Current?.Status;
        if (st != null && (st.State is Net.InternetState.Open or Net.InternetState.NoUpnp) && st.Endpoint(port) is { } ep)
            list.Add(ep);
        int v6 = 0;
        foreach (var (_, props, _) in RealAdapters())
            foreach (var ua in props.UnicastAddresses)
            {
                var a = ua.Address;
                if (a.AddressFamily != AddressFamily.InterNetworkV6) continue;
                if (a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Teredo || Net.PortMapper.IsNonPublic(a)) continue;
                if ((a.GetAddressBytes()[0] & 0xE0) != 0x20) continue; // только глобальные 2000::/3
                if (ua.SuffixOrigin == SuffixOrigin.Random) continue;   // временные адреса меняются каждый день
                if (v6 < 2) { list.Add(a.ToString()); v6++; }
            }
        return list;
    }

    private static IEnumerable<(NetworkInterface Ni, IPInterfaceProperties Props, bool HasGateway)> RealAdapters()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var name = (ni.Name + " " + ni.Description).ToLowerInvariant();
            bool virtualAdapter = name.Contains("vethernet") || name.Contains("hyper-v") || name.Contains("virtualbox")
                                  || name.Contains("vmware") || name.Contains("wsl") || name.Contains("docker")
                                  || name.Contains("virtual") || name.Contains("loopback")
                                  || name.Contains("tailscale") || name.Contains("zerotier") || name.Contains("wireguard");
            if (virtualAdapter) continue;
            var props = ni.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            yield return (ni, props, hasGateway);
        }
    }

    /// <summary>Подключение из домашней сети (частные адреса и link-local), а не из интернета.</summary>
    public static bool IsLocalPeer(IPAddress a) => Net.PortMapper.IsNonPublic(a) && !IsCgnatRange(a);

    private static bool IsCgnatRange(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }
}
