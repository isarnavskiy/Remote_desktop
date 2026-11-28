using Vortice.DXGI;

namespace RemoteDesk.Host.Video;

/// <summary>
/// Монитор в терминах DXGI. Adapter/Output — это индексы, которые понимает
/// фильтр ddagrab в ffmpeg; Left/Top/Width/Height — координаты на виртуальном рабочем столе
/// (в физических пикселях, процесс помечен как PerMonitorV2 DPI aware).
/// </summary>
public sealed record MonitorInfo(
    int Index, int Adapter, int Output, string Name,
    int Left, int Top, int Width, int Height, bool Primary);

public static class MonitorEnumerator
{
    public static List<MonitorInfo> Enumerate()
    {
        var result = new List<MonitorInfo>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                    {
                        using (output)
                        {
                            var d = output!.Description;
                            if (!d.AttachedToDesktop) continue;
                            var r = d.DesktopCoordinates;
                            result.Add(new MonitorInfo(
                                result.Count, (int)a, (int)o, d.DeviceName.TrimStart('\\', '.'),
                                r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                                r.Left == 0 && r.Top == 0));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось перечислить мониторы через DXGI", ex);
        }

        if (result.Count == 0)
        {
            // Запасной вариант: основной экран по данным WinForms.
            var b = Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            result.Add(new MonitorInfo(0, 0, 0, "PRIMARY", b.Left, b.Top, b.Width, b.Height, true));
        }
        return result;
    }
}
