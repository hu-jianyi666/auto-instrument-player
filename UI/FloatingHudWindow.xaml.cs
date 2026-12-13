using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.UI
{
    public partial class FloatingHudWindow : Window
    {
        private const uint WDA_NONE = 0x00000000;
        private const uint WDA_MONITOR = 0x00000001;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        private bool _isSyncing = false;
        private bool _hideFromCapture = false;
        private string _playHotkey = "F9";
        private string _stopHotkey = "F10";
        private string _prevHotkey = "F7";
        private string _nextHotkey = "F8";

        public event Action ClosedByUser;
        public event Action<string> SongSelected;
        public event Action PrevSongRequested;
        public event Action NextSongRequested;
        public event Action PlayPauseRequested;
        public event Action StopRequested;
        public event Action<bool> HideFromCaptureToggled;

        public bool IsHiddenFromCapture
        {
            get { return _hideFromCapture; }
        }

        public FloatingHudWindow()
        {
            InitializeComponent();
            Left = Math.Max(40, (SystemParameters.WorkArea.Width - Width) / 2);
            Top = 24;
            SourceInitialized += delegate
            {
                ApplyCaptureExclusion(_hideFromCapture);
            };
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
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

        private void BtnHudHideCapture_Click(object sender, RoutedEventArgs e)
        {
            bool next = !_hideFromCapture;
            SetHideFromCapture(next);
            if (HideFromCaptureToggled != null) HideFromCaptureToggled(_hideFromCapture);
        }

        public bool SetHideFromCapture(bool hide)
        {
            _hideFromCapture = hide;
            bool ok = ApplyCaptureExclusion(hide);
            UpdateHideCaptureVisuals();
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

            // Windows 10 2004+ / Windows 11: completely invisible in OBS/screen recordings/screenshots
            if (SetWindowDisplayAffinity(helper.Handle, WDA_EXCLUDEFROMCAPTURE))
            {
                return true;
            }
            // Fallback for older Windows 10 builds
            return SetWindowDisplayAffinity(helper.Handle, WDA_MONITOR);
        }

        private void UpdateHideCaptureVisuals()
        {
            if (_hideFromCapture)
            {
                BtnHudHideCapture.Content = "✓ 隐录中";
                BtnHudHideCapture.Background = new SolidColorBrush(Color.FromRgb(91, 33, 182));
                BtnHudHideCapture.BorderBrush = new SolidColorBrush(Color.FromRgb(167, 139, 250));
                BtnHudHideCapture.Foreground = new SolidColorBrush(Colors.White);
                BtnHudHideCapture.ToolTip = "防录屏已生效：OBS/录屏/截屏中自动隐藏本悬浮条（仅自己屏幕可见），点击关闭";
            }
            else
            {
                BtnHudHideCapture.Content = "防录屏";
                BtnHudHideCapture.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                BtnHudHideCapture.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
                BtnHudHideCapture.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                BtnHudHideCapture.ToolTip = "点击开启：录屏/直播/截屏时隐藏悬浮条（自己屏幕仍可见）";
            }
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

        public void UpdateHotkeyHint(string playPause, string stop, string prevSong, string nextSong)
        {
            _playHotkey = playPause;
            _stopHotkey = stop;
            _prevHotkey = prevSong;
            _nextHotkey = nextSong;
            RefreshFooterHint();
        }

        private void RefreshFooterHint()
        {
            string capTag = _hideFromCapture ? "  |  🛡 录屏已隐藏" : "  |  空白处拖拽移动";
            TxtHotkeyHint.Text = string.Format(
                "{0} 播/停  |  {1} 停止  |  {2}/{3} 切歌{4}",
                _playHotkey, _stopHotkey, _prevHotkey, _nextHotkey, capTag);
        }

        public void UpdateSnapshot(PlaybackStatusSnapshot snap)
        {
            if (snap == null) return;

            TxtCurrentNote.Text = string.IsNullOrEmpty(snap.CurrentNoteDisplay) ? "-" : snap.CurrentNoteDisplay;
            TxtUpcoming.Text = string.IsNullOrEmpty(snap.UpcomingNotesDisplay) ? "" : "下接: " + snap.UpcomingNotesDisplay;
            HudProgress.Value = snap.ProgressRatio;

            if (snap.State == PlaybackState.Playing)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                TxtModeBadge.Text = snap.Mode == PlaybackMode.LiveGameInput
                    ? string.Format("实战 · {0} BPM", snap.EffectiveBpm)
                    : string.Format("试听 · {0} BPM", snap.EffectiveBpm);
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                BtnHudPlayPause.Content = "⏸ 暂停";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(146, 64, 14));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            }
            else if (snap.State == PlaybackState.Paused)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                TxtModeBadge.Text = "已暂停";
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                BtnHudPlayPause.Content = "▶ 继续";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                TxtModeBadge.Text = "待命";
                TxtModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                BtnHudPlayPause.Content = "▶ 演奏";
                BtnHudPlayPause.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
                BtnHudPlayPause.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            }

            HudLmbBadge.Background = new SolidColorBrush(snap.LeftMouseDown ? Color.FromRgb(217, 119, 6) : Color.FromRgb(30, 41, 59));
            HudMmbBadge.Background = new SolidColorBrush(snap.MiddleMouseDown ? Color.FromRgb(124, 58, 237) : Color.FromRgb(30, 41, 59));
            HudRmbBadge.Background = new SolidColorBrush(snap.RightMouseDown ? Color.FromRgb(2, 132, 199) : Color.FromRgb(30, 41, 59));
        }
    }
}
