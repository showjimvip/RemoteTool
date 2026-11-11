using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteTool.Common
{
    // Simulates mouse and keyboard input on the controlled machine via SendInput.
    // Mouse coordinates are absolute, mapped across the whole virtual desktop.
    internal class InputSimulator
    {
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
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

        private const uint KEYEVENTF_KEYUP = 0x0002;

        private static readonly Dictionary<string, ushort> _codeToVk = BuildCodeMap();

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

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT_UNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUT_UNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern short VkKeyScanW(char ch);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        public void HandleMouse(Dictionary<string, object> d)
        {
            // Switch to the current input desktop so SendInput reaches the lock screen.
            DesktopHelper.SwitchToInputDesktop();
            string action = JsonValue.GetString(d, "action");
            int x = JsonValue.GetInt(d, "x");
            int y = JsonValue.GetInt(d, "y");
            string button = JsonValue.GetString(d, "button");
            if (button == null) button = "left";

            int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            int absX = (int)((long)x * 65535 / vw);
            int absY = (int)((long)y * 65535 / vh);

            var inputs = new List<INPUT>();
            switch (action)
            {
                case "move":
                    inputs.Add(Move(absX, absY));
                    break;
                case "down":
                    inputs.Add(Move(absX, absY));
                    inputs.Add(Mouse(DownFlag(button), 0, 0, 0));
                    break;
                case "up":
                    inputs.Add(Move(absX, absY));
                    inputs.Add(Mouse(UpFlag(button), 0, 0, 0));
                    break;
                case "wheel":
                    int delta = JsonValue.GetInt(d, "delta");
                    inputs.Add(Move(absX, absY));
                    inputs.Add(Mouse(MOUSEEVENTF_WHEEL, 0, 0, (uint)(delta * 120)));
                    break;
                case "click":
                    inputs.Add(Move(absX, absY));
                    inputs.Add(Mouse(DownFlag(button), 0, 0, 0));
                    inputs.Add(Mouse(UpFlag(button), 0, 0, 0));
                    break;
                case "dblclick":
                    inputs.Add(Move(absX, absY));
                    inputs.Add(Mouse(DownFlag(button), 0, 0, 0));
                    inputs.Add(Mouse(UpFlag(button), 0, 0, 0));
                    inputs.Add(Mouse(DownFlag(button), 0, 0, 0));
                    inputs.Add(Mouse(UpFlag(button), 0, 0, 0));
                    break;
            }
            if (inputs.Count > 0)
                SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        public void HandleKey(Dictionary<string, object> d)
        {
            // Switch to the current input desktop so SendInput reaches the lock screen.
            DesktopHelper.SwitchToInputDesktop();
            string action = JsonValue.GetString(d, "action");
            ushort vk = ResolveVk(d);
            if (vk == 0) return;

            var inp = new INPUT();
            inp.type = INPUT_KEYBOARD;
            inp.u.ki.wVk = vk;
            inp.u.ki.wScan = 0;
            inp.u.ki.dwFlags = action == "up" ? KEYEVENTF_KEYUP : 0;
            inp.u.ki.time = 0;
            inp.u.ki.dwExtraInfo = IntPtr.Zero;
            SendInput(1, new INPUT[] { inp }, Marshal.SizeOf(typeof(INPUT)));
        }

        private ushort ResolveVk(Dictionary<string, object> d)
        {
            string vkStr = JsonValue.GetString(d, "vk");
            int vkDirect;
            if (!string.IsNullOrEmpty(vkStr) && int.TryParse(vkStr, out vkDirect) && vkDirect > 0)
                return (ushort)vkDirect;

            string code = JsonValue.GetString(d, "code");
            ushort vk;
            if (!string.IsNullOrEmpty(code) && _codeToVk.TryGetValue(code, out vk))
                return vk;

            string key = JsonValue.GetString(d, "key");
            if (!string.IsNullOrEmpty(key) && key.Length == 1)
            {
                short vks = VkKeyScanW(key[0]);
                if (vks != -1) return (ushort)(vks & 0xFF);
            }
            return 0;
        }

        private INPUT Move(int x, int y)
        {
            return Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, x, y, 0);
        }

        private INPUT Mouse(uint flags, int x, int y, uint data)
        {
            var i = new INPUT();
            i.type = INPUT_MOUSE;
            i.u.mi.dx = x;
            i.u.mi.dy = y;
            i.u.mi.mouseData = data;
            i.u.mi.dwFlags = flags;
            i.u.mi.time = 0;
            i.u.mi.dwExtraInfo = IntPtr.Zero;
            return i;
        }

        private uint DownFlag(string b)
        {
            if (b == "right") return MOUSEEVENTF_RIGHTDOWN;
            if (b == "middle") return MOUSEEVENTF_MIDDLEDOWN;
            return MOUSEEVENTF_LEFTDOWN;
        }

        private uint UpFlag(string b)
        {
            if (b == "right") return MOUSEEVENTF_RIGHTUP;
            if (b == "middle") return MOUSEEVENTF_MIDDLEUP;
            return MOUSEEVENTF_LEFTUP;
        }

        private static Dictionary<string, ushort> BuildCodeMap()
        {
            var m = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            m["Backspace"] = 0x08;
            m["Tab"] = 0x09;
            m["Enter"] = 0x0D;
            m["ShiftLeft"] = 0x10;
            m["ShiftRight"] = 0x10;
            m["ControlLeft"] = 0x11;
            m["ControlRight"] = 0x11;
            m["AltLeft"] = 0x12;
            m["AltRight"] = 0x12;
            m["Pause"] = 0x13;
            m["CapsLock"] = 0x14;
            m["Escape"] = 0x1B;
            m["Space"] = 0x20;
            m["PageUp"] = 0x21;
            m["PageDown"] = 0x22;
            m["End"] = 0x23;
            m["Home"] = 0x24;
            m["ArrowLeft"] = 0x25;
            m["ArrowUp"] = 0x26;
            m["ArrowRight"] = 0x27;
            m["ArrowDown"] = 0x28;
            m["PrintScreen"] = 0x2C;
            m["Insert"] = 0x2D;
            m["Delete"] = 0x2E;
            m["MetaLeft"] = 0x5B;
            m["MetaRight"] = 0x5C;
            m["NumLock"] = 0x90;
            m["ScrollLock"] = 0x91;
            m["Semicolon"] = 0xBA;
            m["Equal"] = 0xBB;
            m["Comma"] = 0xBC;
            m["Minus"] = 0xBD;
            m["Period"] = 0xBE;
            m["Slash"] = 0xBF;
            m["Backquote"] = 0xC0;
            m["BracketLeft"] = 0xDB;
            m["Backslash"] = 0xDC;
            m["BracketRight"] = 0xDD;
            m["Quote"] = 0xDE;
            m["ContextMenu"] = 0x5D;
            for (int i = 0; i <= 9; i++) m["Digit" + i] = (ushort)(0x30 + i);
            for (int i = 0; i <= 9; i++) m["Numpad" + i] = (ushort)(0x60 + i);
            for (char c = 'A'; c <= 'Z'; c++) m["Key" + c] = (ushort)c;
            for (int i = 1; i <= 12; i++) m["F" + i] = (ushort)(0x70 + i - 1);
            m["NumpadMultiply"] = 0x6A;
            m["NumpadAdd"] = 0x6B;
            m["NumpadSubtract"] = 0x6D;
            m["NumpadDecimal"] = 0x6E;
            m["NumpadDivide"] = 0x6F;
            m["NumpadEnter"] = 0x0D;
            return m;
        }
    }
}
