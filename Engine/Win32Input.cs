using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AutoInstrumentPlayer.Engine
{
    public class Win32Input
    {
        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_SCANCODE = 0x0008;

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

        private const uint MAPVK_VK_TO_VSC = 0;

        public static readonly IntPtr SYNTHETIC_TAG = new IntPtr(0x504C4159);

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;
            [FieldOffset(0)]
            public KEYBDINPUT ki;
            [FieldOffset(0)]
            public HARDWAREINPUT hi;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("winmm.dll")]
        public static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        public static extern uint timeEndPeriod(uint uPeriod);

        private readonly object _stateLock = new object();
        private readonly HashSet<ushort> _heldKeys = new HashSet<ushort>();
        private bool _leftHeld;
        private bool _middleHeld;
        private bool _rightHeld;

        public bool IsLeftMouseHeld
        {
            get { lock (_stateLock) { return _leftHeld; } }
        }

        public bool IsMiddleMouseHeld
        {
            get { lock (_stateLock) { return _middleHeld; } }
        }

        public bool IsRightMouseHeld
        {
            get { lock (_stateLock) { return _rightHeld; } }
        }

        public static int GetInputStructSize()
        {
            return Marshal.SizeOf(typeof(INPUT));
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool RestartAsAdministrator()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo(exePath);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void KeyDown(ushort vk)
        {
            lock (_stateLock)
            {
                SendKeyInternal(vk, false);
                _heldKeys.Add(vk);
            }
        }

        public void KeyUp(ushort vk)
        {
            lock (_stateLock)
            {
                SendKeyInternal(vk, true);
                _heldKeys.Remove(vk);
            }
        }

        /// <summary>
        /// Presses multiple keys in ONE single atomic Win32 SendInput syscall (0ms skew for true simultaneous chords).
        /// </summary>
        public void KeysDown(IList<ushort> vks)
        {
            if (vks == null || vks.Count == 0) return;
            if (vks.Count == 1) { KeyDown(vks[0]); return; }
            lock (_stateLock)
            {
                INPUT[] batch = new INPUT[vks.Count];
                for (int i = 0; i < vks.Count; i++)
                {
                    batch[i] = BuildKeyInput(vks[i], false);
                    _heldKeys.Add(vks[i]);
                }
                SendInput((uint)batch.Length, batch, Marshal.SizeOf(typeof(INPUT)));
            }
        }

        /// <summary>
        /// Releases multiple keys in ONE single atomic Win32 SendInput syscall.
        /// </summary>
        public void KeysUp(IList<ushort> vks)
        {
            if (vks == null || vks.Count == 0) return;
            if (vks.Count == 1) { KeyUp(vks[0]); return; }
            lock (_stateLock)
            {
                INPUT[] batch = new INPUT[vks.Count];
                for (int i = 0; i < vks.Count; i++)
                {
                    batch[i] = BuildKeyInput(vks[i], true);
                    _heldKeys.Remove(vks[i]);
                }
                SendInput((uint)batch.Length, batch, Marshal.SizeOf(typeof(INPUT)));
            }
        }

        public void SetMouseButton(bool left, bool middle, bool right, bool toggleMode)
        {
            lock (_stateLock)
            {
                if (toggleMode)
                {
                    if (left != _leftHeld)
                    {
                        ClickMouseInternal(MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
                        _leftHeld = left;
                    }
                    if (middle != _middleHeld)
                    {
                        ClickMouseInternal(MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP);
                        _middleHeld = middle;
                    }
                    if (right != _rightHeld)
                    {
                        ClickMouseInternal(MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP);
                        _rightHeld = right;
                    }
                }
                else
                {
                    // Release unneeded buttons first to avoid conflicting octave modifiers
                    if (!left && _leftHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_LEFTUP);
                        _leftHeld = false;
                    }
                    if (!right && _rightHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_RIGHTUP);
                        _rightHeld = false;
                    }
                    if (!middle && _middleHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_MIDDLEUP);
                        _middleHeld = false;
                    }

                    // Press newly required buttons
                    if (left && !_leftHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_LEFTDOWN);
                        _leftHeld = true;
                    }
                    if (right && !_rightHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_RIGHTDOWN);
                        _rightHeld = true;
                    }
                    if (middle && !_middleHeld)
                    {
                        SendMouseFlag(MOUSEEVENTF_MIDDLEDOWN);
                        _middleHeld = true;
                    }
                }
            }
        }

        public void ReleaseAll(bool toggleMode)
        {
            lock (_stateLock)
            {
                if (_heldKeys.Count > 0)
                {
                    ushort[] keys = new ushort[_heldKeys.Count];
                    _heldKeys.CopyTo(keys);
                    for (int i = 0; i < keys.Length; i++)
                    {
                        SendKeyInternal(keys[i], true);
                    }
                    _heldKeys.Clear();
                }

                if (toggleMode)
                {
                    if (_leftHeld) { ClickMouseInternal(MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP); _leftHeld = false; }
                    if (_middleHeld) { ClickMouseInternal(MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP); _middleHeld = false; }
                    if (_rightHeld) { ClickMouseInternal(MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP); _rightHeld = false; }
                }
                else
                {
                    if (_leftHeld) { SendMouseFlag(MOUSEEVENTF_LEFTUP); _leftHeld = false; }
                    if (_middleHeld) { SendMouseFlag(MOUSEEVENTF_MIDDLEUP); _middleHeld = false; }
                    if (_rightHeld) { SendMouseFlag(MOUSEEVENTF_RIGHTUP); _rightHeld = false; }
                }
            }
        }

        private INPUT BuildKeyInput(ushort vk, bool keyUp)
        {
            uint scan = MapVirtualKey(vk, MAPVK_VK_TO_VSC);
            uint flags = KEYEVENTF_SCANCODE;
            if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
            if (keyUp) flags |= KEYEVENTF_KEYUP;

            INPUT inp = new INPUT();
            inp.type = INPUT_KEYBOARD;
            inp.U.ki.wVk = 0;
            inp.U.ki.wScan = (ushort)(scan & 0xFF);
            inp.U.ki.dwFlags = flags;
            inp.U.ki.time = 0;
            inp.U.ki.dwExtraInfo = SYNTHETIC_TAG;

            if (scan == 0)
            {
                inp.U.ki.wVk = vk;
                inp.U.ki.dwFlags = keyUp ? KEYEVENTF_KEYUP : 0;
            }
            return inp;
        }

        private void SendKeyInternal(ushort vk, bool keyUp)
        {
            INPUT[] inputs = new INPUT[1];
            inputs[0] = BuildKeyInput(vk, keyUp);
            SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private void SendMouseFlag(uint mouseFlag)
        {
            INPUT[] inputs = new INPUT[1];
            inputs[0].type = INPUT_MOUSE;
            inputs[0].U.mi.dx = 0;
            inputs[0].U.mi.dy = 0;
            inputs[0].U.mi.mouseData = 0;
            inputs[0].U.mi.dwFlags = mouseFlag;
            inputs[0].U.mi.time = 0;
            inputs[0].U.mi.dwExtraInfo = SYNTHETIC_TAG;

            SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private void ClickMouseInternal(uint downFlag, uint upFlag)
        {
            SendMouseFlag(downFlag);
            System.Threading.Thread.Sleep(12);
            SendMouseFlag(upFlag);
        }

        private static bool IsExtendedKey(ushort vk)
        {
            return (vk >= 0x21 && vk <= 0x2E) || vk == 0xA3 || vk == 0xA5;
        }
    }
}
