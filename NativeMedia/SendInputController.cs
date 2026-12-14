using System.Runtime.InteropServices;

namespace NexaLink.NativeMedia;

public interface IInputInjector
{
    void MoveMouseAbsolute(double normalizedX, double normalizedY, DisplayInfo display);
    void MoveMouseRelative(int deltaX, int deltaY);
    void MouseButton(int button, bool pressed);
    void MouseScroll(int deltaX, int deltaY);
    void KeyEvent(ushort virtualKey, bool pressed);
    void SendUnicodeText(string text);
    void ReleaseAllInputs();
    IReadOnlyCollection<ushort> GetPressedKeysSnapshot();
    IReadOnlyCollection<int> GetPressedMouseButtonsSnapshot();
}

/// <summary>
/// Real Windows SendInput API wrapper.
/// Tracks all held keys and mouse buttons and deterministically releases them on session termination,
/// workstation lock, BLE timeout, or emergency disconnect.
/// Never logs typed keyboard content.
/// </summary>
public sealed class SendInputController : IInputInjector
{
    private readonly object _stateLock = new();
    private readonly HashSet<ushort> _pressedKeys = new();
    private readonly HashSet<int> _pressedButtons = new();

    public void MoveMouseAbsolute(double normalizedX, double normalizedY, DisplayInfo display)
    {
        double clampedX = Math.Clamp(normalizedX, 0.0, 1.0);
        double clampedY = Math.Clamp(normalizedY, 0.0, 1.0);

        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        double px = display.Left + clampedX * Math.Max(1, display.Width - 1);
        double py = display.Top + clampedY * Math.Max(1, display.Height - 1);

        int absX = (int)Math.Round(((px - vLeft) * 65535.0) / Math.Max(1, vWidth - 1));
        int absY = (int)Math.Round(((py - vTop) * 65535.0) / Math.Max(1, vHeight - 1));

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(absX, 0, 65535),
                    dy = Math.Clamp(absY, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                }
            }
        };

        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void MoveMouseRelative(int deltaX, int deltaY)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(deltaX, -2000, 2000),
                    dy = Math.Clamp(deltaY, -2000, 2000),
                    dwFlags = MOUSEEVENTF_MOVE
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void MouseButton(int button, bool pressed)
    {
        uint flag = (button, pressed) switch
        {
            (0, true) => MOUSEEVENTF_LEFTDOWN,
            (0, false) => MOUSEEVENTF_LEFTUP,
            (1, true) => MOUSEEVENTF_RIGHTDOWN,
            (1, false) => MOUSEEVENTF_RIGHTUP,
            (2, true) => MOUSEEVENTF_MIDDLEDOWN,
            (2, false) => MOUSEEVENTF_MIDDLEUP,
            _ => 0
        };

        if (flag == 0) return;

        lock (_stateLock)
        {
            if (pressed) _pressedButtons.Add(button);
            else _pressedButtons.Remove(button);
        }

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void MouseScroll(int deltaX, int deltaY)
    {
        var inputs = new List<INPUT>(2);
        if (deltaY != 0)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)Math.Clamp(deltaY, -1200, 1200)),
                        dwFlags = MOUSEEVENTF_WHEEL
                    }
                }
            });
        }
        if (deltaX != 0)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)Math.Clamp(deltaX, -1200, 1200)),
                        dwFlags = MOUSEEVENTF_HWHEEL
                    }
                }
            });
        }
        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    public void KeyEvent(ushort virtualKey, bool pressed)
    {
        lock (_stateLock)
        {
            if (pressed) _pressedKeys.Add(virtualKey);
            else _pressedKeys.Remove(virtualKey);
        }

        uint flags = pressed ? 0u : KEYEVENTF_KEYUP;
        if (IsExtendedKey(virtualKey))
            flags |= KEYEVENTF_EXTENDEDKEY;

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = (ushort)MapVirtualKey(virtualKey, 0),
                    dwFlags = flags
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE
                    }
                }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
                    }
                }
            });
        }

        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    public void ReleaseAllInputs()
    {
        ushort[] keysToRelease;
        int[] buttonsToRelease;

        lock (_stateLock)
        {
            keysToRelease = _pressedKeys.ToArray();
            buttonsToRelease = _pressedButtons.ToArray();
            _pressedKeys.Clear();
            _pressedButtons.Clear();
        }

        foreach (var btn in buttonsToRelease)
        {
            uint flag = btn switch
            {
                0 => MOUSEEVENTF_LEFTUP,
                1 => MOUSEEVENTF_RIGHTUP,
                2 => MOUSEEVENTF_MIDDLEUP,
                _ => 0
            };
            if (flag != 0)
            {
                var input = new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } }
                };
                SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
            }
        }

        foreach (var vk in keysToRelease)
        {
            uint flags = KEYEVENTF_KEYUP | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u);
            var input = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)MapVirtualKey(vk, 0),
                        dwFlags = flags
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }
    }

    public IReadOnlyCollection<ushort> GetPressedKeysSnapshot()
    {
        lock (_stateLock) return _pressedKeys.ToArray();
    }

    public IReadOnlyCollection<int> GetPressedMouseButtonsSnapshot()
    {
        lock (_stateLock) return _pressedButtons.ToArray();
    }

    private static bool IsExtendedKey(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or
              0x2D or 0x2E or 0x5B or 0x5C or 0xA3 or 0xA5;

    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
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
}
