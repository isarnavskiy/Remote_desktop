using System.Diagnostics;
using System.Text;

namespace RemoteDesk.Host.Video;

public sealed record StreamSettings(int MaxWidth, int Fps, int BitrateKbps)
{
    public StreamSettings Clamp() => new(
        Math.Clamp(MaxWidth <= 0 ? 3840 : MaxWidth, 640, 7680),
        Math.Clamp(Fps, 5, 120),
        Math.Clamp(BitrateKbps, 500, 150_000));
}

/// <summary>
/// Захват экрана + кодирование в H.264 через ffmpeg:
///   ddagrab (Desktop Duplication API, кадры остаются в видеопамяти)
///   → аппаратный кодер NVENC / AMF / QuickSync (или x264 на процессоре)
///   → FLV в stdout → <see cref="FlvH264Reader"/>.
///
/// Если ffmpeg падает (экран блокировки, UAC на защищённом рабочем столе, смена разрешения,
/// переподключение монитора), он автоматически перезапускается.
/// </summary>
public sealed class VideoPipeline : IDisposable
{
    private static string? s_workingEncoder;

    private readonly HostConfig _cfg;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _task;

    public event Action<H264Config>? ConfigReady;
    public event Action<byte[], bool, long>? FrameReady;
    public event Action<string>? Status;

    public VideoPipeline(HostConfig cfg) => _cfg = cfg;

    public void Start(MonitorInfo monitor, StreamSettings settings)
    {
        lock (_sync)
        {
            StopLocked();
            var cts = new CancellationTokenSource();
            _cts = cts;
            _task = Task.Run(() => RunLoopAsync(monitor, settings.Clamp(), cts.Token));
        }
    }

    public void Stop()
    {
        lock (_sync) StopLocked();
    }

    private void StopLocked()
    {
        if (_cts == null) return;
        _cts.Cancel();
        try { _task?.Wait(TimeSpan.FromSeconds(3)); } catch { /* отмена */ }
        _cts.Dispose();
        _cts = null;
        _task = null;
    }

    public void Dispose() => Stop();

    private async Task RunLoopAsync(MonitorInfo monitor, StreamSettings s, CancellationToken ct)
    {
        var failed = new HashSet<string>();
        int backoffMs = 300;
        while (!ct.IsCancellationRequested)
        {
            var encoder = PickEncoder(failed);
            if (encoder == null)
            {
                Status?.Invoke("Не удалось запустить видеокодер. Проверьте ffmpeg (см. host.log).");
                failed.Clear();
                await SafeDelay(5000, ct);
                continue;
            }

            bool produced = await RunFfmpegAsync(encoder, monitor, s, ct);
            if (ct.IsCancellationRequested) break;

            if (produced)
            {
                s_workingEncoder = encoder;
                backoffMs = 300;
                Status?.Invoke("Видеопоток прервался, перезапускаю…");
            }
            else if (encoder == s_workingEncoder || !string.IsNullOrEmpty(_cfg.ForcedEncoder))
            {
                // Кодер раньше работал — значит, недоступен сам экран:
                // блокировка, UAC на защищённом рабочем столе, выключенный монитор.
                Status?.Invoke("Экран недоступен для захвата (блокировка Windows или окно UAC?). Повторяю…");
                backoffMs = Math.Min(backoffMs * 2, 3000);
            }
            else
            {
                Log.Warn($"Кодер {encoder} не запустился, пробую следующий");
                failed.Add(encoder);
                backoffMs = 100;
            }
            await SafeDelay(backoffMs, ct);
        }
    }

    private string? PickEncoder(HashSet<string> failed)
    {
        if (!string.IsNullOrWhiteSpace(_cfg.ForcedEncoder)) return _cfg.ForcedEncoder;
        if (s_workingEncoder != null) return s_workingEncoder;
        return _cfg.EncoderPreference.FirstOrDefault(e => !failed.Contains(e));
    }

    private static async Task SafeDelay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }

    private async Task<bool> RunFfmpegAsync(string encoder, MonitorInfo m, StreamSettings s, CancellationToken ct)
    {
        var (w, h) = OutputSize(encoder, m, s);
        var args = BuildArgs(encoder, m, s, w, h);
        var psi = new ProcessStartInfo(ResolveFfmpeg())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось запустить ffmpeg ({psi.FileName})", ex);
            Status?.Invoke("ffmpeg.exe не найден. Положите его рядом с RemoteDeskHost.exe.");
            await SafeDelay(5000, ct);
            return false;
        }
        if (proc == null) return false;

        using (proc)
        {
            Log.Info($"ffmpeg [{encoder}] монитор {m.Index} {w}x{h}@{s.Fps} {s.BitrateKbps} кбит/с");
            Log.Info("ffmpeg " + string.Join(' ', args));

            var stderrTask = Task.Run(async () =>
            {
                int lines = 0;
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) != null)
                    if (lines++ < 100) Log.Warn("ffmpeg: " + line);
            });

            bool produced = false;
            using var reg = ct.Register(() => KillQuietly(proc));
            try
            {
                var reader = new FlvH264Reader(proc.StandardOutput.BaseStream);
                await Task.Run(() => reader.Run(
                    cfg => ConfigReady?.Invoke(cfg with { Width = w, Height = h }),
                    (data, key, pts) =>
                    {
                        produced = true;
                        FrameReady?.Invoke(data, key, pts);
                    }));
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or InvalidDataException or ObjectDisposedException)
            {
                // ffmpeg завершился или был убит.
            }
            catch (Exception ex)
            {
                Log.Error("Ошибка чтения видеопотока", ex);
            }

            KillQuietly(proc);
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            int code = proc.HasExited ? proc.ExitCode : -1;
            if (!ct.IsCancellationRequested)
                Log.Info($"ffmpeg [{encoder}] завершился с кодом {code}, кадры были: {produced}");
            return produced;
        }
    }

    private static void KillQuietly(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>
    /// Аппаратные кодеры получают кадры прямо из видеопамяти в родном разрешении
    /// (масштабирование на GPU сильно зависит от сборки ffmpeg). x264 масштабирует на CPU.
    /// </summary>
    private static (int W, int H) OutputSize(string encoder, MonitorInfo m, StreamSettings s)
    {
        int w = m.Width, h = m.Height;
        if (encoder == "libx264" && w > s.MaxWidth)
        {
            h = (int)Math.Round(h * (double)s.MaxWidth / w);
            w = s.MaxWidth;
        }
        return (w & ~1, h & ~1);
    }

    private List<string> BuildArgs(string encoder, MonitorInfo m, StreamSettings s, int w, int h)
    {
        int gop = s.Fps * 2;             // ключевой кадр каждые ~2 с: быстрое восстановление после потерь
        int br = s.BitrateKbps;
        int buf = Math.Max(br / 4, 300); // маленький VBV-буфер = низкая задержка

        if (!string.IsNullOrWhiteSpace(_cfg.CustomFfmpegArgs))
        {
            var custom = _cfg.CustomFfmpegArgs
                .Replace("{ADAPTER}", m.Adapter.ToString())
                .Replace("{OUTPUT}", m.Output.ToString())
                .Replace("{FPS}", s.Fps.ToString())
                .Replace("{BITRATE}", br.ToString())
                .Replace("{BUFSIZE}", buf.ToString())
                .Replace("{GOP}", gop.ToString())
                .Replace("{WIDTH}", w.ToString())
                .Replace("{HEIGHT}", h.ToString());
            return SplitArgs(custom);
        }

        string grab = $"ddagrab=output_idx={m.Output}:framerate={s.Fps}:draw_mouse=1";
        string filter = encoder switch
        {
            "h264_qsv" => $"{grab},hwmap=derive_device=qsv,format=qsv[v]",
            "libx264" => $"{grab},hwdownload,format=bgra" +
                         (w != (m.Width & ~1) ? $",scale={w}:{h}:flags=bilinear" : "") +
                         ",format=yuv420p[v]",
            _ => $"{grab}[v]",
        };

        var a = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-nostdin",
            "-init_hw_device", $"d3d11va=dx:{m.Adapter}",
            "-filter_hw_device", "dx",
            "-filter_complex", filter,
            "-map", "[v]",
            "-an",
        };

        switch (encoder)
        {
            case "h264_nvenc":
                a.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ull", "-zerolatency", "1",
                    "-rc", "cbr", "-profile:v", "high" });
                break;
            case "h264_amf":
                a.AddRange(new[] { "-c:v", "h264_amf", "-usage", "ultralowlatency", "-quality", "speed",
                    "-rc", "cbr" });
                break;
            case "h264_qsv":
                a.AddRange(new[] { "-c:v", "h264_qsv", "-preset", "veryfast", "-async_depth", "1" });
                break;
            default:
                a.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency" });
                break;
        }

        a.AddRange(new[]
        {
            "-b:v", $"{br}k", "-maxrate", $"{br}k", "-bufsize", $"{buf}k",
            "-g", gop.ToString(), "-bf", "0",
            "-flush_packets", "1",
            "-f", "flv", "pipe:1",
        });
        return a;
    }

    private string ResolveFfmpeg()
    {
        if (!string.IsNullOrWhiteSpace(_cfg.FfmpegPath)) return _cfg.FfmpegPath!;
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDir, "ffmpeg.exe"),
                     Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe"),
                     Path.Combine(baseDir, "ffmpeg", "bin", "ffmpeg.exe"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return "ffmpeg.exe"; // из PATH
    }

    private static List<string> SplitArgs(string s)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false;
        foreach (char c in s)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
                continue;
            }
            cur.Append(c);
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }
}
