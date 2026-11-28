using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RemoteDesk.Host.Net;

public enum InternetState
{
    /// <summary>Ещё проверяем.</summary>
    Checking,
    /// <summary>Выключено в настройках.</summary>
    Disabled,
    /// <summary>Порт открыт на роутере, внешний IP белый — телефон подключится напрямую.</summary>
    Open,
    /// <summary>Роутер не ответил по UPnP (выключен или не поддерживается).</summary>
    NoUpnp,
    /// <summary>Провайдер выдаёт серый IP (CGNAT) — напрямую из интернета ПК не достать.</summary>
    Cgnat,
    /// <summary>Нет интернета или другая ошибка.</summary>
    Error,
}

public sealed record InternetStatus(InternetState State, string? PublicIp, int ExternalPort, string? Router, string? Detail)
{
    /// <summary>Адрес для телефона: "ip" или "ip:port", если внешний порт отличается от нашего.</summary>
    public string? Endpoint(int localPort) => PublicIp == null ? null
        : ExternalPort == 0 || ExternalPort == localPort ? PublicIp : $"{PublicIp}:{ExternalPort}";
}

/// <summary>
/// Доступ из интернета без VPN: хост сам просит роутер открыть порт (UPnP IGD) и узнаёт внешний IP.
/// Сопоставление продлевается каждые 20 минут и при смене сети; при выходе — удаляется.
/// Если внешний IP роутера серый (CGNAT), честно сообщаем, что нужен ретранслятор.
/// </summary>
public sealed class PortMapper : IDisposable
{
    private const string Description = "RemoteDesk";
    private static readonly TimeSpan Renew = TimeSpan.FromMinutes(20);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    private readonly HostConfig _cfg;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private System.Threading.Timer? _timer;
    private Gateway? _mapped;
    private int _mappedPort;

    public static PortMapper? Current { get; private set; }

    public InternetStatus Status { get; private set; } = new(InternetState.Checking, null, 0, null, null);
    public event Action<InternetStatus>? Changed;

    public PortMapper(HostConfig cfg)
    {
        _cfg = cfg;
        Current = this;
    }

    public void Start()
    {
        _timer = new System.Threading.Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(1), Renew);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    private DateTime _lastNetChange;
    private void OnNetworkChanged(object? s, EventArgs e)
    {
        // Событие приходит пачками — пересчитываем не чаще раза в 5 секунд и с задержкой.
        if (DateTime.UtcNow - _lastNetChange < TimeSpan.FromSeconds(5)) return;
        _lastNetChange = DateTime.UtcNow;
        _timer?.Change(TimeSpan.FromSeconds(5), Renew);
    }

    public Task RefreshAsync() => RefreshCoreAsync(_cts.Token);

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            var st = _cfg.InternetAccess ? await ProbeAsync(ct) : new InternetStatus(InternetState.Disabled, null, 0, null, null);
            if (!_cfg.InternetAccess) await UnmapAsync();
            bool changed = st != Status;
            Status = st;
            if (changed)
            {
                Log.Info($"Доступ из интернета: {st.State} {st.PublicIp}:{st.ExternalPort} {st.Router} {st.Detail}");
                Changed?.Invoke(st);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn("Проверка доступа из интернета: " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<InternetStatus> ProbeAsync(CancellationToken ct)
    {
        var publicTask = PublicIpAsync(ct);
        var gw = await Gateway.DiscoverAsync(ct);
        var publicIp = await publicTask;

        if (gw == null)
        {
            // UPnP нет. Порт мог быть проброшен вручную — адрес всё равно отдаём телефону как кандидата.
            return new InternetStatus(publicIp == null ? InternetState.Error : InternetState.NoUpnp,
                publicIp, _cfg.Port, null, publicIp == null ? "Нет доступа в интернет" : null);
        }

        string? wanIp = null;
        try { wanIp = await gw.ExternalIpAsync(ct); } catch (Exception ex) { Log.Warn("UPnP GetExternalIPAddress: " + ex.Message); }

        int port = 0;
        string? err = null;
        try { port = await MapAsync(gw, ct); }
        catch (Exception ex) { err = ex.Message; Log.Warn("UPnP AddPortMapping: " + ex.Message); }

        var routerName = gw.Name;
        bool wanGrey = wanIp != null && IPAddress.TryParse(wanIp, out var w) && IsNonPublic(w);
        bool mismatch = wanIp != null && publicIp != null && wanIp != publicIp;
        if (wanGrey || mismatch)
        {
            return new InternetStatus(InternetState.Cgnat, publicIp ?? wanIp, port, routerName,
                $"Внешний адрес роутера {wanIp}, а в интернете виден {publicIp ?? "?"}");
        }
        if (port == 0)
            return new InternetStatus(InternetState.NoUpnp, publicIp ?? wanIp, _cfg.Port, routerName, err);

        return new InternetStatus(InternetState.Open, publicIp ?? wanIp, port, routerName, null);
    }

    /// <summary>Открывает порт на роутере. Если наш порт занят чужим правилом, берёт соседний.</summary>
    private async Task<int> MapAsync(Gateway gw, CancellationToken ct)
    {
        var local = gw.LocalAddress.ToString();
        int start = _mappedPort != 0 ? _mappedPort : _cfg.Port;
        for (int i = 0; i < 10; i++)
        {
            int ext = i == 0 ? start : _cfg.Port + i;
            var existing = await gw.GetMappingAsync(ext, ct);
            if (existing != null && (existing.Value.Client != local || existing.Value.Port != _cfg.Port))
                continue; // занято другим устройством
            await gw.AddMappingAsync(ext, _cfg.Port, local, Description, ct);
            _mapped = gw;
            _mappedPort = ext;
            return ext;
        }
        throw new IOException("Порты 47800–47809 на роутере заняты другими правилами");
    }

    private async Task UnmapAsync()
    {
        if (_mapped == null || _mappedPort == 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _mapped.DeleteMappingAsync(_mappedPort, cts.Token);
            Log.Info($"Проброс порта {_mappedPort} на роутере удалён");
        }
        catch (Exception ex) { Log.Warn("UPnP DeletePortMapping: " + ex.Message); }
        _mapped = null;
        _mappedPort = 0;
    }

    /// <summary>Внешний IPv4, как его видит интернет. Сервисы получают только сам запрос, без данных о пользователе.</summary>
    private static async Task<string?> PublicIpAsync(CancellationToken ct)
    {
        foreach (var url in new[] { "https://api.ipify.org", "https://ipv4.icanhazip.com", "https://v4.ident.me" })
        {
            try
            {
                var s = (await Http.GetStringAsync(url, ct)).Trim();
                if (IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork) return s;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    /// <summary>Частные, CGNAT (100.64/10) и служебные адреса — не «белые».</summary>
    public static bool IsNonPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b6 = a.GetAddressBytes();
            return IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (b6[0] & 0xFE) == 0xFC;
        }
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 127 || b[0] == 0
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254)
               || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _timer?.Dispose();
        _cts.Cancel();
        try { UnmapAsync().Wait(2500); } catch { }
    }

    // ---------------- UPnP IGD ----------------

    private sealed class Gateway
    {
        public required Uri ControlUrl { get; init; }
        public required string ServiceType { get; init; }
        public required IPAddress LocalAddress { get; init; }
        public string? Name { get; init; }

        private static readonly string[] SearchTargets =
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
            "urn:schemas-upnp-org:service:WANIPConnection:1",
            "urn:schemas-upnp-org:service:WANPPPConnection:1",
        };

        /// <summary>SSDP M-SEARCH с каждого адаптера со шлюзом; первый роутер с WANIP/WANPPP-сервисом.</summary>
        public static async Task<Gateway?> DiscoverAsync(CancellationToken ct)
        {
            var locals = GatewayAdapters().ToList();
            var tasks = locals.Select(l => DiscoverOnAsync(l, ct)).ToList();
            foreach (var t in tasks)
            {
                var gw = await t;
                if (gw != null) return gw;
            }
            return null;
        }

        private static IEnumerable<IPAddress> GatewayAdapters()
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var p = ni.GetIPProperties();
                if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                    continue;
                foreach (var ua in p.UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsNonPublic(ua.Address))
                        yield return ua.Address;
            }
        }

        private static async Task<Gateway?> DiscoverOnAsync(IPAddress local, CancellationToken ct)
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(local, 0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                for (int round = 0; round < 2; round++)
                    foreach (var st in SearchTargets)
                    {
                        var msg = $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n";
                        var bytes = Encoding.ASCII.GetBytes(msg);
                        await udp.SendAsync(bytes, bytes.Length, target);
                    }

                var seen = new HashSet<string>();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    using var rcv = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rcv.CancelAfter(deadline - DateTime.UtcNow);
                    UdpReceiveResult r;
                    try { r = await udp.ReceiveAsync(rcv.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                    var text = Encoding.ASCII.GetString(r.Buffer);
                    var m = Regex.Match(text, @"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    if (!m.Success || !seen.Add(m.Groups[1].Value)) continue;
                    if (!Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out var loc)) continue;
                    var gw = await FromDescriptionAsync(loc, local, ct);
                    if (gw != null) return gw;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"UPnP поиск на {local}: {ex.Message}");
            }
            return null;
        }

        private static async Task<Gateway?> FromDescriptionAsync(Uri location, IPAddress local, CancellationToken ct)
        {
            try
            {
                var xml = XDocument.Parse(await Http.GetStringAsync(location, ct));
                XNamespace ns = "urn:schemas-upnp-org:device-1-0";
                var baseText = xml.Root?.Element(ns + "URLBase")?.Value;
                var baseUri = Uri.TryCreate(baseText, UriKind.Absolute, out var b) ? b : location;
                var name = xml.Descendants(ns + "friendlyName").FirstOrDefault()?.Value;
                var services = xml.Descendants(ns + "service")
                    .Select(s => (Type: s.Element(ns + "serviceType")?.Value ?? "", Control: s.Element(ns + "controlURL")?.Value ?? ""))
                    .Where(s => s.Type.Contains(":WANIPConnection:") || s.Type.Contains(":WANPPPConnection:"))
                    .OrderBy(s => s.Type.Contains(":WANIPConnection:") ? 0 : 1)
                    .ToList();
                foreach (var s in services)
                {
                    if (!Uri.TryCreate(baseUri, s.Control, out var control)) continue;
                    var gw = new Gateway { ControlUrl = control, ServiceType = s.Type, LocalAddress = local, Name = name };
                    // У некоторых роутеров есть и WANIP, и WANPPP — живой тот, что знает внешний IP.
                    try
                    {
                        if (await gw.ExternalIpAsync(ct) != null || services.Count == 1) return gw;
                    }
                    catch { if (services.Count == 1) return gw; }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"UPnP описание {location}: {ex.Message}");
            }
            return null;
        }

        public async Task<string?> ExternalIpAsync(CancellationToken ct)
        {
            var r = await SoapAsync("GetExternalIPAddress", "", ct);
            var ip = Field(r, "NewExternalIPAddress");
            return string.IsNullOrWhiteSpace(ip) ? null : ip.Trim();
        }

        public async Task<(string Client, int Port)?> GetMappingAsync(int externalPort, CancellationToken ct)
        {
            try
            {
                var r = await SoapAsync("GetSpecificPortMappingEntry",
                    $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>", ct);
                var client = Field(r, "NewInternalClient");
                return int.TryParse(Field(r, "NewInternalPort"), out var p) && client != null ? (client, p) : null;
            }
            catch (UpnpFault) { return null; } // 714 NoSuchEntryInArray — свободно
        }

        public async Task AddMappingAsync(int externalPort, int internalPort, string client, string description, CancellationToken ct)
        {
            string Body(int lease) =>
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>" +
                $"<NewInternalPort>{internalPort}</NewInternalPort><NewInternalClient>{client}</NewInternalClient>" +
                $"<NewEnabled>1</NewEnabled><NewPortMappingDescription>{SecurityElement.Escape(description)}</NewPortMappingDescription>" +
                $"<NewLeaseDuration>{lease}</NewLeaseDuration>";
            try
            {
                // Аренда на 2 часа (продлеваем каждые 20 минут): если ПК выключат, правило само исчезнет.
                await SoapAsync("AddPortMapping", Body(7200), ct);
            }
            catch (UpnpFault f) when (f.Code == 725)
            {
                await SoapAsync("AddPortMapping", Body(0), ct); // роутер умеет только бессрочные правила
            }
        }

        public Task DeleteMappingAsync(int externalPort, CancellationToken ct) =>
            SoapAsync("DeletePortMapping",
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>", ct);

        private async Task<string> SoapAsync(string action, string args, CancellationToken ct)
        {
            var body =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                $"<s:Body><u:{action} xmlns:u=\"{ServiceType}\">{args}</u:{action}></s:Body></s:Envelope>";
            using var req = new HttpRequestMessage(HttpMethod.Post, ControlUrl);
            req.Content = new StringContent(body, Encoding.UTF8);
            req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
            req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{ServiceType}#{action}\"");
            using var resp = await Http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                int.TryParse(Field(text, "errorCode"), out var code);
                throw new UpnpFault(code, $"{action}: {(int)resp.StatusCode} {Field(text, "errorDescription") ?? resp.ReasonPhrase} ({code})");
            }
            return text;
        }

        private static string? Field(string xml, string name)
        {
            var m = Regex.Match(xml, $"<(?:\\w+:)?{name}[^>]*>([^<]*)</(?:\\w+:)?{name}>");
            return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
        }
    }

    private sealed class UpnpFault(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
