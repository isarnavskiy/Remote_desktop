namespace RemoteDesk.Host.Net;

/// <summary>
/// Очередь исходящих сообщений. Служебные сообщения идут первыми и никогда не теряются.
/// Видео ограничено по длине: если сеть не успевает, лишние кадры выбрасываются
/// до следующего ключевого кадра, чтобы задержка не копилась.
/// </summary>
public sealed class OutQueue
{
    private readonly object _sync = new();
    private readonly Queue<byte[]> _control = new();
    private readonly LinkedList<(byte[] Data, bool IsConfig)> _video = new();
    private readonly SemaphoreSlim _signal = new(0);
    private bool _waitForKey;

    public int MaxVideoFrames { get; set; } = 6;
    public long DroppedFrames { get; private set; }

    public void EnqueueControl(byte[] message)
    {
        lock (_sync) _control.Enqueue(message);
        _signal.Release();
    }

    public void EnqueueVideoConfig(byte[] message)
    {
        lock (_sync)
        {
            // Новый поток — старые кадры больше не нужны.
            _video.Clear();
            _video.AddLast((message, true));
            _waitForKey = false;
        }
        _signal.Release();
    }

    public void EnqueueVideoFrame(byte[] message, bool keyFrame)
    {
        lock (_sync)
        {
            if (_waitForKey)
            {
                if (!keyFrame) { DroppedFrames++; return; }
                _waitForKey = false;
            }

            if (_video.Count >= MaxVideoFrames)
            {
                // Сеть не успевает: выкидываем всё, кроме конфигурации.
                var node = _video.First;
                while (node != null)
                {
                    var next = node.Next;
                    if (!node.Value.IsConfig) { _video.Remove(node); DroppedFrames++; }
                    node = next;
                }
                if (!keyFrame)
                {
                    _waitForKey = true;
                    DroppedFrames++;
                    return;
                }
            }
            _video.AddLast((message, false));
        }
        _signal.Release();
    }

    public async Task<byte[]> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            lock (_sync)
            {
                if (_control.Count > 0) return _control.Dequeue();
                if (_video.Count > 0)
                {
                    var first = _video.First!.Value.Data;
                    _video.RemoveFirst();
                    return first;
                }
            }
            // Сигнал остался от выброшенного кадра — ждём дальше.
        }
    }
}
