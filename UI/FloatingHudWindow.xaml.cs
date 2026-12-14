using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.UI
{
    public partial class FloatingHudWindow : Window
    {
        private const uint WDA_NONE = 0x00000000;
        private const uint WDA_MONITOR = 0x00000001;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int VK_MENU = 0x12; // Alt key

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private bool _isSyncing = false;
        private bool _obsDwmHide = false;
        private bool _clickThrough = false;
        private bool _altPeeking = false;
        private DispatcherTimer _altPeekTimer;
        private string _playHotkey = "F9";
        private string _stopHotkey = "F10";
        private string _prevHotkey = "F7";
        private string _nextHotkey = "F8";
        private string _toggleHudHotkey = "F6";

        public event Action ClosedByUser;
        public event Action<string> SongSelected;
        public event Action PrevSongRequested;
        public event Action NextSongRequested;
        public event Action PlayPauseRequested;
        public event Action StopRequested;
        public event Action<bool> ClickThroughToggled;
        public event Action<double> SeekRequested;
        public event Action<double, double> PositionChanged;

        public bool IsObsDwmHidden
        {
            get { return _obsDwmHide; }
        }

        public FloatingHudWindow()
        {
            InitializeComponent();
            Left = Math.Max(40, (SystemParameters.WorkArea.Width - Width) / 2);
            Top = 24;
            SourceInitialized += delegate
            {
                ApplyCaptureExclusion(_obsDwmHide);
                ApplyClickThrough(_clickThrough);
            };
            Closed += delegate
            {
                if (_altPeekTimer != null) _altPeekTimer.Stop();
            };

            _altPeekTimer = new DispatcherTimer();
            _altPeekTimer.Interval = TimeSpan.FromMilliseconds(90);
            _altPeekTimer.Tick += AltPeekTimer_Tick;
        }

        private void AltPeekTimer_Tick(object sender, EventArgs e)
        {
            if (!_clickThrough)
            {
                _altPeekTimer.Stop();
                if (_altPeeking)
                {
                    _altPeeking = false;
                    ApplyClickThrough(false);
                }
                return;
            }

            bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
            if (altDown != _altPeeking)
            {
                _altPeeking = altDown;
                // Holding Alt temporarily lifts WS_EX_TRANSPARENT so user can click [透], drag, or click [✕]!
                ApplyClickThrough(!altDown);
                UpdateClickThroughButtonVisual();
                RefreshFooterHint();
            }
        }

        public void RestorePosition(double savedLeft, double savedTop)
        {
            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;

            if (savedLeft >= vLeft - 20 && savedLeft <= vRight - 80 && savedTop >= vTop - 10 && savedTop <= vBottom - 40)
            {
                Left = savedLeft;
                Top = savedTop;
            }
            else
            {
                Left = Math.Max(40, (SystemParameters.WorkArea.Width - Width) / 2);
                Top = 24;
            }
        }

        public void SetHudOpacity(double opacity)
        {
            Opacity = Math.Max(0.35, Math.Min(1.0, opacity));
        }

        public void SetClickThrough(bool enabled)
        {
            _clickThrough = enabled;
            _altPeeking = false;
            ApplyClickThrough(enabled);
            if (_altPeekTimer != null)
            {
                if (enabled) _altPeekTimer.Start();
                else _altPeekTimer.Stop();
            }
            UpdateClickThroughButtonVisual();
            RefreshFooterHint();
        }

        private void UpdateClickThroughButtonVisual()
        {
            if (_clickThrough && _altPeeking)
            {
                BtnHudClickThrough.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
                BtnHudClickThrough.BorderBrush = new SolidColorBrush(Color.FromRgb(125, 211, 252));
                BtnHudClickThrough.Foreground = new SolidColorBrush(Colors.White);
            }
            else if (_clickThrough)
            {
                BtnHudClickThrough.Background = new SolidColorBrush(Color.FromRgb(180, 83, 9));
                BtnHudClickThrough.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                BtnHudClickThrough.Foreground = new SolidColorBrush(Colors.White);
            }
            else
            {
                BtnHudClickThrough.Background = new SolidColorBrush(Color.FromRgb(22, 31, 46));
                BtnHudClickThrough.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82));
                BtnHudClickThrough.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            }
        }

        private void ApplyClickThrough(bool enabled)
        {
            WindowInteropHelper helper = new WindowInteropHelper(this);
            if (helper.Handle == IntPtr.Zero) return;
            int ex = GetWindowLong(helper.Handle, GWL_EXSTYLE);
            if (enabled) ex |= WS_EX_TRANSPARENT;
            else ex &= ~WS_EX_TRANSPARENT;
            SetWindowLong(helper.Handle, GWL_EXSTYLE, ex);
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try
                {
                    DragMove();
                    if (PositionChanged != null) PositionChanged(Left, Top);
                }
                catch { }
            }
        }

        private void BtnHudClickThrough_Click(object sender, RoutedEventArgs e)
        {
            bool next = !_clickThrough;
            SetClickThrough(next);
            if (ClickThroughToggled != null) ClickThroughToggled(next);
        }

        private void HudProgressHitArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            double width = HudProgressHitArea.ActualWidth;
            if (width <= 1) return;
            Point pt = e.GetPosition(HudProgressHitArea);
            double ratio = Math.Max(0.0, Math.Min(1.0, pt.X / width));
            HudProgress.Value = ratio;
            if (SeekRequested != null) SeekRequested(ratio);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            if (ClosedByUser != null) ClosedByUser();
        }

        private void BtnHudPrev_Click(object sender, RoutedEventArgs e)
        {
            if (PrevSongRequested != null) PrevSongRequested();
        }

        private void BtnHudNext_Click(object sender, RoutedEventArgs e)
        {
            if (NextSongRequested != null) NextSongRequested();
        }

        private void BtnHudPlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (PlayPauseRequested != null) PlayPauseRequested();
        }

        private void BtnHudStop_Click(object sender, RoutedEventArgs e)
        {
            if (StopRequested != null) StopRequested();
        }

        public bool SetObsDwmHide(bool hide)
        {
            _obsDwmHide = hide;
            bool ok = ApplyCaptureExclusion(hide);
            RefreshFooterHint();
            return ok;
        }

        private bool ApplyCaptureExclusion(bool hide)
        {
            WindowInteropHelper helper = new WindowInteropHelper(this);
            if (helper.Handle == IntPtr.Zero) return true;

            if (!hide)
            {
                return SetWindowDisplayAffinity(helper.Handle, WDA_NONE);
            }

            // Note: Only for OBS / WGC / Screenshot tools. NVIDIA ShadowPlay treats WDA flags as DRM and refuses recording.
            if (SetWindowDisplayAffinity(helper.Handle, WDA_EXCLUDEFROMCAPTURE))
            {
                return true;
            }
            return SetWindowDisplayAffinity(helper.Handle, WDA_MONITOR);
        }

        private void CmbHudSongs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncing) return;
            SongEntry chosen = CmbHudSongs.SelectedItem as SongEntry;
            if (chosen != null && SongSelected != null)
            {
                SongSelected(chosen.Id);
            }
        }

        public void SyncSongs(List<SongEntry> songs, string selectedSongId)
        {
            _isSyncing = true;
            try
            {
                CmbHudSongs.ItemsSource = null;
                if (songs == null || songs.Count == 0)
                {
                    TxtSongIndex.Text = "0/0";
                    return;
                }

                List<SongEntry> copy = new List<SongEntry>(songs);
                CmbHudSongs.ItemsSource = copy;

                int selectedIdx = 0;
                for (int i = 0; i < copy.Count; i++)
                {
                    if (copy[i].Id == selectedSongId)
                    {
                        selectedIdx = i;
                        break;
                    }
                }
                CmbHudSongs.SelectedIndex = selectedIdx;
                TxtSongIndex.Text = string.Format("{0}/{1}", selectedIdx + 1, copy.Count);
            }
            finally
            {
                _isSyncing = false;
            }
        }

        public void UpdateHotkeyHint(string playPause, string stop, string prevSong, string nextSong, string toggleHud)
        {
            _playHotkey = playPause;
            _stopHotkey = stop;
            _prevHotkey = prevSong;
            _nextHotkey = nextSong;
            _toggleHudHotkey = toggleHud;
            BtnHudQuickHide.ToolTip = string.Format("一键隐藏悬浮条 ({0})，兼容 NVIDIA 录屏，再按 {0} 重新呼出", _toggleHudHotkey);
            RefreshFooterHint();
        }

        private void RefreshFooterHint()
        {
            if (_clickThrough && _altPeeking)
            {
                TxtHotkeyHint.Text = "🔓 Alt 按住中 · 可直接点[透]解锁 / 拖动 / 关闭";
                TxtHotkeyHint.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                return;
            }
            if (_clickThrough)
            {
                TxtHotkeyHint.Text = "🔒 已穿透 · 按住 Alt 可点[透]解锁 / 拖动 / 关闭";
                TxtHotkeyHint.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                return;
            }

            string extra = _obsDwmHide ? " · OBS隐身" : " · 拖拽";
            TxtHotkeyHint.Text = string.Format(
                "{0}播/停 · {1}停 · {2}/{3}切 · {4}隐{5}",
                _playHotkey, _stopHotkey, _prevHotkey, _nextHotkey, _toggleHudHotkey, extra);
            TxtHotkeyHint.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        }

        public void UpdateSnapshot(PlaybackStatusSnapshot snap)
        {
            if (snap == null) return;

            TxtCurrentNote.Text = string.IsNullOrEmpty(snap.CurrentNoteDisplay) ? "-" : snap.CurrentNoteDisplay;
            if (!string.IsNullOrEmpty(snap.CurrentLyric))
            {
                TxtUpcoming.Text = "♪ " + snap.CurrentLyric;
                TxtUpcoming.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
            }
            else
            {
                TxtUpcoming.Text = string.IsNullOrEmpty(snap.UpcomingNotesDisplay) ? "" : "下接: " + snap.UpcomingNotesDisplay;
                TxtUpcoming.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            }
            HudProgress.Value = snap.ProgressRatio;

            if (snap.State == PlaybackState.Playing)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                TxtModeBadge.Text = snap.Mode == PlaybackMode.LiveGameInput
                    ? string.Format("{0} BPM", snap.EffectiveBpm)
                    : string.Format("试听 {0}", snap.EffectiveBpm);
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                BtnHudPlayPause.Content = "⏸";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(146, 64, 14));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            }
            else if (snap.State == PlaybackState.Paused)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                TxtModeBadge.Text = "暂停";
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                BtnHudPlayPause.Content = "▶";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                TxtModeBadge.Text = "待命";
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                BtnHudPlayPause.Content = "▶";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            }

            HudLmbBadge.Background = new SolidColorBrush(snap.LeftMouseDown ? Color.FromRgb(217, 119, 6) : Color.FromRgb(30, 41, 59));
            HudMmbBadge.Background = new SolidColorBrush(snap.MiddleMouseDown ? Color.FromRgb(124, 58, 237) : Color.FromRgb(30, 41, 59));
            HudRmbBadge.Background = new SolidColorBrush(snap.RightMouseDown ? Color.FromRgb(2, 132, 199) : Color.FromRgb(30, 41, 59));
        }
    }
}
