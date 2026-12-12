using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.UI
{
    public partial class FloatingHudWindow : Window
    {
        private bool _isSyncing = false;

        public event Action ClosedByUser;
        public event Action<string> SongSelected;
        public event Action PrevSongRequested;
        public event Action NextSongRequested;
        public event Action PlayPauseRequested;
        public event Action StopRequested;

        public FloatingHudWindow()
        {
            InitializeComponent();
            Left = Math.Max(40, (SystemParameters.WorkArea.Width - Width) / 2);
            Top = 24;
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
            TxtHotkeyHint.Text = string.Format(
                "{0} 播/停  |  {1} 停止  |  {2}/{3} 切歌  |  空白处拖拽移动",
                playPause, stop, prevSong, nextSong);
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
