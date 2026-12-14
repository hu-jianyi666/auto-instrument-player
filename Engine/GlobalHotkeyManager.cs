using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace AutoInstrumentPlayer.Engine
{
    /// <summary>
    /// Triple-layer global hotkey engine for maximum compatibility inside games:
    /// Layer 1: Win32 RegisterHotKey (WM_HOTKEY kernel dispatch)
    /// Layer 2: WH_KEYBOARD_LL low-level hook (with GetModuleHandle(null), passively observes ESC without blocking)
    /// Layer 3: GetAsyncKeyState rising-edge polling (20ms) as fallback when overlays/anti-cheat block hooks or RegisterHotKey
    /// All 3 layers route through a single thread-safe debouncer so each keypress fires exactly once.
    /// </summary>
    public class GlobalHotkeyManager : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_HOTKEY = 0x0312;
        private const uint LLKHF_INJECTED = 0x00000010;
        private const uint MOD_NOREPEAT = 0x4000;

        private const int HOTKEY_ID_PLAYPAUSE = 9001;
        private const int HOTKEY_ID_STOP = 9002;
        private const int HOTKEY_ID_PREV = 9003;
        private const int HOTKEY_ID_NEXT = 9004;
        private const int HOTKEY_ID_TOGGLE_HUD = 9005;
        private const int HOTKEY_ID_SPEED_DOWN = 9006;
        private const int HOTKEY_ID_SPEED_UP = 9007;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private IntPtr _hookId = IntPtr.Zero;
        private LowLevelKeyboardProc _proc;

        private IntPtr _windowHandle = IntPtr.Zero;
        private HwndSource _hwndSource;
        private int _registeredCount = 0;

        private Thread _pollThread;
        private volatile bool _pollRunning = false;

        private readonly object _debounceLock = new object();
        private readonly Dictionary<ushort, DateTime> _lastTriggerTimes = new Dictionary<ushort, DateTime>();

        private volatile ushort _playPauseVk = 0x78; // F9
        private volatile ushort _stopVk = 0x79;      // F10
        private volatile ushort _prevSongVk = 0x76;  // F7
        private volatile ushort _nextSongVk = 0x77;  // F8
        private volatile ushort _toggleHudVk = 0x75; // F6
        private volatile ushort _speedDownVk = 0x7A; // F11
        private volatile ushort _speedUpVk = 0x7B;   // F12
        private volatile bool _escEmergencyStop = true;
        public volatile bool IsPausedForKeyCapture = false;

        public event Action PlayPausePressed;
        public event Action StopPressed;
        public event Action PrevSongPressed;
        public event Action NextSongPressed;
        public event Action ToggleHudPressed;
        public event Action SpeedDownPressed;
        public event Action SpeedUpPressed;
        public event Action EscPressed;

        public bool IsHookInstalled
        {
            get { return _hookId != IntPtr.Zero; }
        }

        public bool IsPollingActive
        {
            get { return _pollRunning; }
        }

        public int RegisteredHotkeyCount
        {
            get { return _registeredCount; }
        }

        public string GetEngineStatusSummary()
        {
            List<string> active = new List<string>();
            if (_registeredCount > 0) active.Add("系统热键");
            if (_hookId != IntPtr.Zero) active.Add("底层钩子");
            if (_pollRunning) active.Add("全局轮询");
            return active.Count > 0 ? string.Join("+", active.ToArray()) : "未启动";
        }

        public void SetLightweightMode(bool lightweight)
        {
            if (lightweight)
            {
                // Disable WH_KEYBOARD_LL hook and 20ms polling; rely purely on Windows official RegisterHotKey
                _pollRunning = false;
                if (_hookId != IntPtr.Zero)
                {
                    try { UnhookWindowsHookEx(_hookId); } catch { }
                    _hookId = IntPtr.Zero;
                }
            }
            else
            {
                Install();
            }
        }

        public void Install()
        {
            // Layer 2: WH_KEYBOARD_LL with GetModuleHandle(null)
            if (_hookId == IntPtr.Zero)
            {
                _proc = HookCallback;
                IntPtr hMod = GetModuleHandle(null);
                _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
            }

            // Layer 3: Rising-edge GetAsyncKeyState polling thread
            if (!_pollRunning)
            {
                _pollRunning = true;
                _pollThread = new Thread(PollingLoop);
                _pollThread.IsBackground = true;
                _pollThread.Name = "GlobalHotkeyPoll";
                _pollThread.Start();
            }
        }

        public void AttachWindow(Window window)
        {
            if (window == null) return;
            WindowInteropHelper helper = new WindowInteropHelper(window);
            if (helper.Handle == IntPtr.Zero) return;

            _windowHandle = helper.Handle;
            _hwndSource = HwndSource.FromHwnd(_windowHandle);
            if (_hwndSource != null)
            {
                _hwndSource.AddHook(WndProc);
            }
            ReregisterSystemHotkeys();
        }

        public void UpdateHotkeys(string playPause, string stop, string prevSong, string nextSong, string toggleHud, string speedDown, string speedUp, bool escStop)
        {
            _playPauseVk = ScoreParser.ParseVirtualKey(playPause);
            _stopVk = ScoreParser.ParseVirtualKey(stop);
            _prevSongVk = ScoreParser.ParseVirtualKey(prevSong);
            _nextSongVk = ScoreParser.ParseVirtualKey(nextSong);
            _toggleHudVk = ScoreParser.ParseVirtualKey(toggleHud);
            _speedDownVk = ScoreParser.ParseVirtualKey(speedDown);
            _speedUpVk = ScoreParser.ParseVirtualKey(speedUp);
            _escEmergencyStop = escStop;

            ReregisterSystemHotkeys();
        }

        private void ReregisterSystemHotkeys()
        {
            if (_windowHandle == IntPtr.Zero) return;

            UnregisterAllSystemHotkeys();

            int ok = 0;
            if (_playPauseVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_PLAYPAUSE, MOD_NOREPEAT, _playPauseVk)) ok++;
            if (_stopVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_STOP, MOD_NOREPEAT, _stopVk)) ok++;
            if (_prevSongVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_PREV, MOD_NOREPEAT, _prevSongVk)) ok++;
            if (_nextSongVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_NEXT, MOD_NOREPEAT, _nextSongVk)) ok++;
            if (_toggleHudVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_TOGGLE_HUD, MOD_NOREPEAT, _toggleHudVk)) ok++;
            if (_speedDownVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_SPEED_DOWN, MOD_NOREPEAT, _speedDownVk)) ok++;
            if (_speedUpVk != 0 && RegisterHotKey(_windowHandle, HOTKEY_ID_SPEED_UP, MOD_NOREPEAT, _speedUpVk)) ok++;
            _registeredCount = ok;
        }

        private void UnregisterAllSystemHotkeys()
        {
            if (_windowHandle == IntPtr.Zero) return;
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_PLAYPAUSE); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_STOP); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_PREV); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_NEXT); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_TOGGLE_HUD); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_SPEED_DOWN); } catch { }
            try { UnregisterHotKey(_windowHandle, HOTKEY_ID_SPEED_UP); } catch { }
            _registeredCount = 0;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && !IsPausedForKeyCapture)
            {
                int id = wParam.ToInt32();
                if (id == HOTKEY_ID_PLAYPAUSE)
                {
                    TryFireHotkey(_playPauseVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_STOP)
                {
                    TryFireHotkey(_stopVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_PREV)
                {
                    TryFireHotkey(_prevSongVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_NEXT)
                {
                    TryFireHotkey(_nextSongVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_TOGGLE_HUD)
                {
                    TryFireHotkey(_toggleHudVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_SPEED_DOWN)
                {
                    TryFireHotkey(_speedDownVk);
                    handled = true;
                }
                else if (id == HOTKEY_ID_SPEED_UP)
                {
                    TryFireHotkey(_speedUpVk);
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !IsPausedForKeyCapture)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));

                    // Ignore synthetic events injected by our own SendInput
                    if ((info.flags & LLKHF_INJECTED) == 0 && info.dwExtraInfo != Win32Input.SYNTHETIC_TAG)
                    {
                        ushort vk = (ushort)info.vkCode;
                        if (IsTrackedHotkey(vk))
                        {
                            TryFireHotkey(vk);
                        }
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void PollingLoop()
        {
            bool prevPlay = false;
            bool prevStop = false;
            bool prevPrev = false;
            bool prevNext = false;
            bool prevHud = false;
            bool prevSpdDown = false;
            bool prevSpdUp = false;
            bool prevEsc = false;

            while (_pollRunning)
            {
                try
                {
                    if (!IsPausedForKeyCapture)
                    {
                        ushort vkPlay = _playPauseVk;
                        ushort vkStop = _stopVk;
                        ushort vkPrev = _prevSongVk;
                        ushort vkNext = _nextSongVk;
                        ushort vkHud = _toggleHudVk;
                        ushort vkSpdDown = _speedDownVk;
                        ushort vkSpdUp = _speedUpVk;
                        bool escOn = _escEmergencyStop;

                        bool downPlay = IsKeyDownNow(vkPlay);
                        if (downPlay && !prevPlay) TryFireHotkey(vkPlay);
                        prevPlay = downPlay;

                        bool downStop = IsKeyDownNow(vkStop);
                        if (downStop && !prevStop) TryFireHotkey(vkStop);
                        prevStop = downStop;

                        bool downPrev = IsKeyDownNow(vkPrev);
                        if (downPrev && !prevPrev) TryFireHotkey(vkPrev);
                        prevPrev = downPrev;

                        bool downNext = IsKeyDownNow(vkNext);
                        if (downNext && !prevNext) TryFireHotkey(vkNext);
                        prevNext = downNext;

                        bool downHud = IsKeyDownNow(vkHud);
                        if (downHud && !prevHud) TryFireHotkey(vkHud);
                        prevHud = downHud;

                        bool downSpdDown = IsKeyDownNow(vkSpdDown);
                        if (downSpdDown && !prevSpdDown) TryFireHotkey(vkSpdDown);
                        prevSpdDown = downSpdDown;

                        bool downSpdUp = IsKeyDownNow(vkSpdUp);
                        if (downSpdUp && !prevSpdUp) TryFireHotkey(vkSpdUp);
                        prevSpdUp = downSpdUp;

                        if (escOn)
                        {
                            bool downEsc = IsKeyDownNow(0x1B);
                            if (downEsc && !prevEsc) TryFireHotkey(0x1B);
                            prevEsc = downEsc;
                        }
                        else
                        {
                            prevEsc = false;
                        }
                    }
                }
                catch { }

                Thread.Sleep(20);
            }
        }

        private static bool IsKeyDownNow(ushort vk)
        {
            if (vk == 0) return false;
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private bool IsTrackedHotkey(ushort vk)
        {
            if (vk == 0) return false;
            return vk == _playPauseVk ||
                   vk == _stopVk ||
                   vk == _prevSongVk ||
                   vk == _nextSongVk ||
                   vk == _toggleHudVk ||
                   vk == _speedDownVk ||
                   vk == _speedUpVk ||
                   (_escEmergencyStop && vk == 0x1B);
        }

        private void TryFireHotkey(ushort vk)
        {
            if (vk == 0) return;

            lock (_debounceLock)
            {
                DateTime now = DateTime.UtcNow;
                DateTime last;
                if (_lastTriggerTimes.TryGetValue(vk, out last))
                {
                    if ((now - last).TotalMilliseconds < 320)
                    {
                        return;
                    }
                }
                _lastTriggerTimes[vk] = now;
            }

            if (vk == _playPauseVk && PlayPausePressed != null)
            {
                DispatchAsync(PlayPausePressed);
            }
            else if (vk == _stopVk && StopPressed != null)
            {
                DispatchAsync(StopPressed);
            }
            else if (vk == _prevSongVk && PrevSongPressed != null)
            {
                DispatchAsync(PrevSongPressed);
            }
            else if (vk == _nextSongVk && NextSongPressed != null)
            {
                DispatchAsync(NextSongPressed);
            }
            else if (vk == _toggleHudVk && ToggleHudPressed != null)
            {
                DispatchAsync(ToggleHudPressed);
            }
            else if (vk == _speedDownVk && SpeedDownPressed != null)
            {
                DispatchAsync(SpeedDownPressed);
            }
            else if (vk == _speedUpVk && SpeedUpPressed != null)
            {
                DispatchAsync(SpeedUpPressed);
            }
            else if (_escEmergencyStop && vk == 0x1B && EscPressed != null)
            {
                DispatchAsync(EscPressed);
            }
        }

        private static void DispatchAsync(Action handler)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { handler(); } catch { }
            });
        }

        public void Dispose()
        {
            _pollRunning = false;
            UnregisterAllSystemHotkeys();
            if (_hwndSource != null)
            {
                try { _hwndSource.RemoveHook(WndProc); } catch { }
                _hwndSource = null;
            }
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }
    }
}
