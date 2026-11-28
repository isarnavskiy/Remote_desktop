using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RemoteDesk.Host.Ui;

namespace RemoteDesk.Host.Net;

/// <summary>
/// TCP-сервер: TLS → приветствие → challenge-response по паролю → сеанс.
/// Одновременно активен один сеанс; новый успешный вход вытесняет старый
/// (удобно, когда телефон переключился с Wi-Fi на LTE и старое соединение «повисло»).
/// </summary>
public sealed class RemoteServer
{
    private readonly HostConfig _cfg;
    private readonly X509Certificate2 _cert;
    private readonly byte[] _certHash;
    private readonly IHostUi _ui;
    private readonly AuthThrottle _throttle;
    private readonly SemaphoreSlim _handshakeSlots = new(8);
    private readonly Dictionary<IPAddress, int> _perIp = new();
    private readonly object _sync = new();
    private Session? _active;

    public RemoteServer(HostConfig cfg, X509Certificate2 cert, IHostUi ui)
    {
        _cfg = cfg;
        _cert = cert;
        _certHash = CertificateManager.Sha256(cert);
        _ui = ui;
        _throttle = new AuthThrottle(cfg.MaxFailedAttempts);
    }

    public void DisconnectActive()
    {
        Session? s;
        lock (_sync) s = _active;
        s?.Close("Отключено на ПК");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.IPv6Any, _cfg.Port);
        listener.Server.DualMode = true; // IPv4 и IPv6 (мобильные сети часто дают IPv6)
        listener.Start();
        Log.Info($"Хост слушает порт {_cfg.Port}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        var remoteIp = tcp.Client.RemoteEndPoint is IPEndPoint ep
            ? (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address)
            : IPAddress.None;
        string remote = remoteIp.ToString();
        bool local = NetworkInfo.IsLocalPeer(remoteIp);

        Log.Info($"Входящее подключение от {remote}{(local ? "" : " (интернет)")}");
        // Порт открыт в интернет: не даём одному адресу занять все слоты рукопожатия.
        lock (_perIp)
        {
            _perIp.TryGetValue(remoteIp, out var n);
            if (n >= 2) { tcp.Dispose(); return; }
            _perIp[remoteIp] = n + 1;
        }
        try
        {
            await HandleClientCoreAsync(tcp, remote, local, ct);
        }
        finally
        {
            lock (_perIp)
            {
                if (_perIp.TryGetValue(remoteIp, out var n) && n > 1) _perIp[remoteIp] = n - 1;
                else _perIp.Remove(remoteIp);
            }
        }
    }

    private async Task HandleClientCoreAsync(TcpClient tcp, string remote, bool local, CancellationToken ct)
    {
        if (!await _handshakeSlots.WaitAsync(0, ct))
        {
            tcp.Dispose(); // слишком много одновременных попыток
            return;
        }

        Session? session = null;
        SslStream? ssl = null;
        try
        {
            tcp.NoDelay = true;
            tcp.ReceiveBufferSize = 256 * 1024;
            tcp.SendBufferSize = 1024 * 1024;
            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);

            using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hs.CancelAfter(TimeSpan.FromSeconds(local ? 20 : 12));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, hs.Token);

                session = await AuthenticateAsync(ssl, remote, local, hs.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException
                                       or InvalidDataException or System.Text.Json.JsonException)
        {
            Log.Warn($"Рукопожатие с {remote} не удалось: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error($"Ошибка рукопожатия с {remote}", ex);
        }
        finally
        {
            _handshakeSlots.Release();
        }

        if (session == null)
        {
            ssl?.Dispose();
            tcp.Dispose();
            return;
        }

        Session? old;
        lock (_sync)
        {
            old = _active;
            _active = session;
        }
        old?.Close("Подключился другой клиент");

        try
        {
            await session.RunAsync(ct);
        }
        catch (Exception ex)
        {
            Log.Error("Сеанс завершился с ошибкой", ex);
        }
        finally
        {
            lock (_sync)
            {
                if (_active == session) _active = null;
            }
            ssl!.Dispose();
            tcp.Dispose();
        }
    }

    private async Task<Session?> AuthenticateAsync(SslStream ssl, string remote, bool local, CancellationToken ct)
    {
        var helloMsg = await Wire.ReadAsync(ssl, Wire.MaxPreAuthPayload, ct);
        if (helloMsg.Type != MsgType.ClientHello) throw new InvalidDataException("Ожидался ClientHello");
        var hello = Wire.DecodeJson<ClientHello>(helloMsg.Payload) ?? throw new InvalidDataException("Пустой ClientHello");

        if (hello.Proto != Wire.ProtocolVersion)
        {
            await SendResult(ssl, false, $"Версии не совпадают: хост {Wire.ProtocolVersion}, клиент {hello.Proto}. Обновите приложение.", 0, ct);
            return null;
        }

        PairedDevice? device = null;
        if (!string.IsNullOrEmpty(hello.DeviceId))
        {
            device = _cfg.FindDevice(hello.DeviceId);
            if (device == null)
            {
                // Без блокировки: ключи устройств случайные 256-битные, перебирать их бессмысленно,
                // а общая блокировка позволила бы чужому сканеру из интернета запереть настоящего владельца.
                await SendResult(ssl, false, "Этот телефон больше не привязан к ПК. Отсканируйте QR-код заново (значок RemoteDesk в трее → «Подключить телефон»).", 0, ct);
                return null;
            }
        }
        else if (!local)
        {
            await SendResult(ssl, false, "Из интернета можно подключиться только телефоном, привязанным по QR-коду. Пароль работает лишь в домашней сети.", 0, ct);
            return null;
        }
        else if (!_cfg.HasPassword)
        {
            await SendResult(ssl, false, "Вход по паролю выключен. Подключите телефон по QR-коду: значок RemoteDesk в трее → «Подключить телефон».", 0, ct);
            return null;
        }

        var wait = device == null ? _throttle.RetryAfter() : TimeSpan.Zero;
        if (wait > TimeSpan.Zero)
        {
            await SendResult(ssl, false, "Слишком много неверных паролей. Подождите.", (int)Math.Ceiling(wait.TotalSeconds), ct);
            return null;
        }

        var nonce = RandomNumberGenerator.GetBytes(32);
        var challenge = new ServerChallenge
        {
            Mode = device != null ? "device" : "password",
            Salt = device != null ? "" : _cfg.PasswordSalt!,
            Iterations = device != null ? 0 : _cfg.Iterations,
            Nonce = Convert.ToBase64String(nonce),
        };
        await WriteAsync(ssl, Wire.EncodeJson(MsgType.ServerChallenge, challenge), ct);

        var authMsg = await Wire.ReadAsync(ssl, 256, ct);
        if (authMsg.Type != MsgType.ClientAuth) throw new InvalidDataException("Ожидался ClientAuth");

        var key = Convert.FromBase64String(device != null ? device.Key : _cfg.PasswordKey!);
        var expected = AuthProof.Compute(key, nonce, _certHash);
        if (!CryptographicOperations.FixedTimeEquals(expected, authMsg.Payload))
        {
            if (device == null) _throttle.Fail();
            Log.Warn($"Неверный {(device == null ? "пароль" : "ключ устройства")} от {remote} ({hello.Client})");
            _ui.Notify("RemoteDesk", $"Неудачная попытка входа с {remote}");
            await Task.Delay(1000, ct); // замедляем перебор
            await SendResult(ssl, false, "Неверный пароль", 0, ct);
            return null;
        }

        if (device == null) _throttle.Success();
        if (device != null)
        {
            bool firstTime = device.Pending;
            _cfg.MarkDeviceSeen(device.Id, hello.Client);
            if (firstTime) _ui.DevicePaired(hello.Client);
        }
        await SendResult(ssl, true, null, 0, ct);
        Log.Info($"Вход выполнен: {hello.Client} с {remote}");
        return new Session(ssl, _cfg, _ui, hello, remote);
    }

    private Task SendResult(SslStream ssl, bool ok, string? error, int retryAfter, CancellationToken ct) =>
        WriteAsync(ssl, Wire.EncodeJson(MsgType.AuthResult, new AuthResultDto
        {
            Ok = ok,
            Error = error,
            RetryAfterSec = retryAfter,
            Host = Environment.MachineName,
            Addresses = ok ? NetworkInfo.ConnectableAddresses(_cfg.Port) : null,
        }), ct);

    private static async Task WriteAsync(Stream s, byte[] data, CancellationToken ct)
    {
        await s.WriteAsync(data, ct);
        await s.FlushAsync(ct);
    }
}
