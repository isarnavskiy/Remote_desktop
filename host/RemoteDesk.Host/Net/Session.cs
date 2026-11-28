using System.Buffers.Binary;
using System.Net.Security;
using System.Text;
using RemoteDesk.Host.Input;
using RemoteDesk.Host.Ui;
using RemoteDesk.Host.Video;

namespace RemoteDesk.Host.Net;

/// <summary>Один авторизованный клиент: видео в одну сторону, ввод и буфер обмена — в другую.</summary>
public sealed class Session
{
    private readonly SslStream _ssl;
    private readonly HostConfig _cfg;
    private readonly IHostUi _ui;
    private readonly string _remote;
    private readonly OutQueue _out = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly InputInjector _input = new();
    private readonly VideoPipeline _video;
    private readonly object _videoSync = new();

    private List<MonitorInfo> _monitors;
    private int _monitorIndex;
    private StreamSettings _settings;
    private long _lastReceiveTicks = Environment.TickCount64;

    public string ClientName { get; }

    public Session(SslStream ssl, HostConfig cfg, IHostUi ui, ClientHello hello, string remote)
    {
        _ssl = ssl;
        _cfg = cfg;
        _ui = ui;
        _remote = remote;
        ClientName = string.IsNullOrWhiteSpace(hello.Client) ? "клиент" : hello.Client[..Math.Min(hello.Client.Length, 64)];
        _settings = new StreamSettings(hello.MaxWidth, hello.Fps, hello.BitrateKbps).Clamp();
        _monitors = MonitorEnumerator.Enumerate();
        _monitorIndex = Math.Max(0, _monitors.FindIndex(m => m.Primary));

        _video = new VideoPipeline(cfg);
        _video.ConfigReady += OnVideoConfig;
        _video.FrameReady += OnVideoFrame;
        _video.Status += s => _out.EnqueueControl(Wire.EncodeText(MsgType.Status, s));
    }

    public void Close(string reason)
    {
        if (_cts.IsCancellationRequested) return;
        Log.Info($"Закрываю сеанс {ClientName}: {reason}");
        _out.EnqueueControl(Wire.EncodeText(MsgType.Bye, reason));
        // Даём шанс отправить Bye, затем рвём.
        _ = Task.Delay(300).ContinueWith(_ => _cts.Cancel());
    }

    public async Task RunAsync(CancellationToken serverCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCt, _cts.Token);
        var ct = linked.Token;

        _ui.SessionStarted(ClientName, _remote);
        if (_cfg.NotifyOnConnect) _ui.Notify("RemoteDesk", $"Подключение: {ClientName} ({_remote})");
        if (_cfg.AllowClipboard) _ui.LocalClipboardChanged += OnLocalClipboard;

        _input.WakeDisplay();
        SendMonitors();
        RestartVideo();

        var writer = WriterLoopAsync(ct);
        var reader = ReaderLoopAsync(ct);
        var watchdog = WatchdogAsync(ct);
        try
        {
            await Task.WhenAny(writer, reader, watchdog);
        }
        finally
        {
            _cts.Cancel();
            _ui.LocalClipboardChanged -= OnLocalClipboard;
            _video.Dispose();
            _input.ReleaseAll();
            _ui.SessionEnded();
            try { await Task.WhenAll(writer, reader, watchdog).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            Log.Info($"Сеанс {ClientName} завершён (выброшено кадров: {_out.DroppedFrames})");
        }
    }

    // ---------- видео ----------

    private void RestartVideo()
    {
        lock (_videoSync)
        {
            var m = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
            _video.Start(m, _settings);
        }
    }

    private void OnVideoConfig(H264Config cfg)
    {
        // [u16 w][u16 h][u16 len][SPS][u16 len][PPS]
        var payload = new byte[2 + 2 + 2 + cfg.Sps.Length + 2 + cfg.Pps.Length];
        var span = payload.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)cfg.Width);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], (ushort)cfg.Height);
        BinaryPrimitives.WriteUInt16BigEndian(span[4..], (ushort)cfg.Sps.Length);
        cfg.Sps.CopyTo(span[6..]);
        int p = 6 + cfg.Sps.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span[p..], (ushort)cfg.Pps.Length);
        cfg.Pps.CopyTo(span[(p + 2)..]);
        _out.EnqueueVideoConfig(Wire.Encode(MsgType.VideoConfig, payload));
    }

    private void OnVideoFrame(byte[] annexB, bool key, long ptsMs)
    {
        // [u8 flags][u64 pts мкс][Annex-B]
        var msg = new byte[5 + 9 + annexB.Length];
        msg[0] = (byte)MsgType.VideoFrame;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1), 9 + annexB.Length);
        msg[5] = (byte)(key ? 1 : 0);
        BinaryPrimitives.WriteInt64BigEndian(msg.AsSpan(6), ptsMs * 1000);
        annexB.CopyTo(msg, 14);
        _out.EnqueueVideoFrame(msg, key);
    }

    private void SendMonitors()
    {
        var dto = new MonitorsDto
        {
            Current = _monitorIndex,
            Monitors = _monitors.Select(m => new MonitorDto
            {
                Index = m.Index,
                Name = m.Name,
                Width = m.Width,
                Height = m.Height,
                Primary = m.Primary,
            }).ToList(),
        };
        _out.EnqueueControl(Wire.EncodeJson(MsgType.Monitors, dto));
    }

    // ---------- сеть ----------

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await _out.DequeueAsync(ct);
                await _ssl.WriteAsync(msg, ct);
                if (msg[0] == (byte)MsgType.Bye)
                {
                    await _ssl.FlushAsync(ct);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private async Task ReaderLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await Wire.ReadAsync(_ssl, Wire.MaxPayload, ct);
                Interlocked.Exchange(ref _lastReceiveTicks, Environment.TickCount64);
                if (!Handle(msg)) return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                       or EndOfStreamException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Ошибка обработки сообщения клиента", ex);
        }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                // Клиент шлёт Ping каждые 2 с. 15 с тишины — соединение мертво.
                if (Environment.TickCount64 - Interlocked.Read(ref _lastReceiveTicks) > 15_000)
                {
                    Log.Warn($"Клиент {ClientName} не отвечает, закрываю");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private bool Handle(Message msg)
    {
        var p = msg.Payload;
        var m = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
        switch (msg.Type)
        {
            case MsgType.MouseMove when p.Length >= 4:
                _input.MoveAbsolute(m, BinaryPrimitives.ReadUInt16BigEndian(p), BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)));
                break;
            case MsgType.MouseButton when p.Length >= 2:
                _input.Button(p[0], p[1] != 0);
                break;
            case MsgType.MouseWheel when p.Length >= 4:
                _input.Wheel(BinaryPrimitives.ReadInt16BigEndian(p), BinaryPrimitives.ReadInt16BigEndian(p.AsSpan(2)));
                break;
            case MsgType.Key when p.Length >= 3:
                _input.Key(BinaryPrimitives.ReadUInt16BigEndian(p), p[2] != 0);
                break;
            case MsgType.Text:
                _input.Text(Encoding.UTF8.GetString(p));
                break;
            case MsgType.Clipboard:
                if (_cfg.AllowClipboard) _ui.SetClipboard(Encoding.UTF8.GetString(p));
                break;
            case MsgType.SetMonitor when p.Length >= 1:
                _monitors = MonitorEnumerator.Enumerate();
                _monitorIndex = Math.Clamp(p[0], 0, _monitors.Count - 1);
                SendMonitors();
                RestartVideo();
                break;
            case MsgType.SetQuality:
                var q = Wire.DecodeJson<QualityRequest>(p);
                if (q != null)
                {
                    _settings = new StreamSettings(q.MaxWidth, q.Fps, q.BitrateKbps).Clamp();
                    Log.Info($"Качество: {_settings}");
                    RestartVideo();
                }
                break;
            case MsgType.RequestKeyframe:
                RestartVideo();
                break;
            case MsgType.Ping:
                _out.EnqueueControl(Wire.Encode(MsgType.Pong, p));
                break;
            case MsgType.Bye:
                return false;
        }
        return true;
    }

    private void OnLocalClipboard(string text) =>
        _out.EnqueueControl(Wire.EncodeText(MsgType.Clipboard, text));
}
