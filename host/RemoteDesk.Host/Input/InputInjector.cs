using System.Runtime.InteropServices;
using RemoteDesk.Host.Video;

namespace RemoteDesk.Host.Input;

/// <summary>
/// Эмуляция мыши и клавиатуры через SendInput.
///
/// Важно: Windows не пускает ввод от обычного процесса в окна, запущенные от администратора
/// (UIPI). Поэтому хост запускается задачей планировщика с наивысшими правами.
/// Ввод на защищённый рабочий стол (UAC, Ctrl+Alt+Del, экран блокировки) невозможен
/// без системной службы — см. docs/ARCHITECTURE.md.
/// </summary>
public sealed class InputInjector
{
    private readonly HashSet<ushort> _pressedKeys = new();
    private readonly HashSet<int> _pressedButtons = new();

    public void MoveAbsolute(MonitorInfo m, ushort nx, ushort ny)
    {
        int px = m.Left + (int)((long)nx * Math.Max(m.Width - 1, 1) / 65535);
        int py = m.Top + (int)((long)ny * Math.Max(m.Height - 1, 1) / 65535);

        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(GetSystemMetrics(SM_CXVIRTUALSCREEN) - 1, 1);
        int vh = Math.Max(GetSystemMetrics(SM_CYVIRTUALSCREEN) - 1, 1);

        int ax = (int)((long)(px - vx) * 65535 / vw);
        int ay = (int)((long)(py - vy) * 65535 / vh);
        SendMouse(ax, ay, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    /// <summary>button: 0 — левая, 1 — правая, 2 — средняя, 3/4 — X1/X2.</summary>
    public void Button(int button, bool down)
    {
        uint flags;
        uint data = 0;
        switch (button)
        {
            case 0: flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
            case 1: flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
            case 2: flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
            case 3: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 1; break;
            case 4: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 2; break;
            default: return;
        }
        if (down) _pressedButtons.Add(button); else _pressedButtons.Remove(button);
        SendMouse(0, 0, data, flags);
    }

    /// <summary>Прокрутка в единицах WHEEL_DELTA (120 = один «щелчок» колеса).</summary>
    public void Wheel(short dy, short dx)
    {
        if (dy != 0) SendMouse(0, 0, unchecked((uint)dy), MOUSEEVENTF_WHEEL);
        if (dx != 0) SendMouse(0, 0, unchecked((uint)dx), MOUSEEVENTF_HWHEEL);
    }

    public void Key(ushort vk, bool down)
    {
        if (vk == 0 || vk > 0xFE) return;
        if (down) _pressedKeys.Add(vk); else _pressedKeys.Remove(vk);
        uint flags = down ? 0u : KEYEVENTF_KEYUP;
        if (IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
        };
        Send(input);
    }

    /// <summary>Ввод произвольного текста (кириллица, эмодзи) через KEYEVENTF_UNICODE.</summary>
    public void Text(string text)
    {
        foreach (char c in text)
        {
            if (c == '\n') { Key(0x0D, true); Key(0x0D, false); continue; }
            if (c == '\r') continue;
            if (c == '\b') { Key(0x08, true); Key(0x08, false); continue; }
            if (c == '\t') { Key(0x09, true); Key(0x09, false); continue; }
            var down = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE } },
            };
            var up = down;
            up.U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            Send(down, up);
        }
    }

    /// <summary>Отпускает всё, что осталось нажатым (обрыв связи посреди Ctrl+… или перетаскивания).</summary>
    public void ReleaseAll()
    {
        foreach (var vk in _pressedKeys.ToArray()) Key(vk, false);
        foreach (var b in _pressedButtons.ToArray()) Button(b, false);
    }

    /// <summary>Лёгкое движение мыши, чтобы разбудить погасший монитор.</summary>
    public void WakeDisplay()
    {
        SendMouse(1, 0, 0, MOUSEEVENTF_MOVE);
        SendMouse(-1, 0, 0, MOUSEEVENTF_MOVE);
    }

    private static bool IsExtended(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or // PgUp PgDn End Home
        0x25 or 0x26 or 0x27 or 0x28 or // стрелки
        0x2C or 0x2D or 0x2E or         // PrtSc Ins Del
        0x5B or 0x5C or 0x5D or         // Win, Apps
        0x6F or 0x90 or                 // Num /, NumLock
        0xA3 or 0xA5;                   // правые Ctrl / Alt

    private static void SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
        };
        Send(input);
    }

    private static void Send(params INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            // Обычно это защищённый рабочий стол (UAC/блокировка) или окно с более высокими правами.
            int err = Marshal.GetLastWin32Error();
            if (err != 0) Log.Warn($"SendInput не прошёл, ошибка {err}");
        }
    }

    // ---- WinAPI ----
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
        MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_XDOWN = 0x0080, MOUSEEVENTF_XUP = 0x0100,
        MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000, MOUSEEVENTF_VIRTUALDESK = 0x4000,
        MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    private const uint MAPVK_VK_TO_VSC = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);
}
