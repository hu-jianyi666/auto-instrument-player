using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using AutoInstrumentPlayer.Engine;
using AutoInstrumentPlayer.Models;
using AutoInstrumentPlayer.Storage;

namespace AutoInstrumentPlayer.UI
{
    public partial class MainWindow : Window
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private AppConfig _config;
        private SongEntry _selectedSong;
        private ParsedScore _parsedScore;
        private readonly PlaybackEngine _engine = new PlaybackEngine();
        private readonly GlobalHotkeyManager _hotkeys = new GlobalHotkeyManager();
        private FloatingHudWindow _hudWindow;

        private bool _isLoadingUi = true;
        private int _suonaCalibStep = 0; // 0=idle, 1=waiting High 1 (F4), 2=waiting Low 1 (F4)
        private bool _manualPreviewLeft = false;
        private bool _manualPreviewMiddle = false;
        private bool _manualPreviewRight = false;

        private readonly Border[] _deckKeyBorders = new Border[8];
        private readonly TextBlock[] _deckNoteLabels = new TextBlock[8];
        private readonly TextBlock[] _deckKeyLabels = new TextBlock[8];
        private TextBox[] _keyBindingBoxes;

        public MainWindow()
        {
            InitializeComponent();
            InitializeHotkeyCombos();
            BuildVirtualKeyDeck();

            _keyBindingBoxes = new TextBox[] { TxtKey0, TxtKey1, TxtKey2, TxtKey3, TxtKey4, TxtKey5, TxtKey6, TxtKey7 };

            _config = ConfigStore.Load();
            ApplyConfigToUi();
            RefreshAdminBadge();
            RefreshSongList(_config.SelectedSongId);

            _engine.StatusChanged += Engine_StatusChanged;

            _hotkeys.PlayPausePressed += Hotkey_PlayPause;
            _hotkeys.StopPressed += Hotkey_Stop;
            _hotkeys.PrevSongPressed += Hotkey_PrevSong;
            _hotkeys.NextSongPressed += Hotkey_NextSong;
            _hotkeys.ToggleHudPressed += Hotkey_ToggleHud;
            _hotkeys.CalibrationPointPressed += Hotkey_SuonaCalibrationPoint;
            _hotkeys.EscPressed += Hotkey_EscEmergencyStop;
            ApplyHotkeysToManager();
            _hotkeys.Install();

            SourceInitialized += delegate
            {
                try
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    int dark = 1;
                    DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
                    int captionColor = 0x00150E0A; // COLORREF BGR for #0A0E15
                    DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int)); // DWMWA_CAPTION_COLOR (Win11)
                }
                catch { }
                _hotkeys.AttachWindow(this);
                UpdateHotkeyHeaderText();
            };

            if (_config.Settings.ShowFloatingHud)
            {
                ShowOrHideHud(true);
            }
        }

        private void InitializeHotkeyCombos()
        {
            string[] candidates = new string[]
            {
                "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
                "HOME", "END", "INSERT", "PAGEUP", "PAGEDOWN", "PAUSE", "SCROLL",
                "[", "]", "-", "=",
                "NUMPAD0", "NUMPAD1", "NUMPAD2", "NUMPAD3", "NUMPAD4", "NUMPAD5", "NUMPAD6", "NUMPAD7", "NUMPAD8", "NUMPAD9"
            };

            ComboBox[] combos = new ComboBox[] { CmbPlayPauseHotkey, CmbStopHotkey, CmbPrevHotkey, CmbNextHotkey, CmbToggleHudHotkey };
            for (int c = 0; c < combos.Length; c++)
            {
                combos[c].Items.Clear();
                for (int i = 0; i < candidates.Length; i++)
                {
                    combos[c].Items.Add(candidates[i]);
                }
            }
        }

        private void BuildVirtualKeyDeck()
        {
            KeyDeckGrid.Children.Clear();
            for (int i = 0; i < 8; i++)
            {
                int slot = i;
                Border card = new Border();
                card.Background = new SolidColorBrush(Color.FromRgb(27, 35, 49));
                card.BorderBrush = new SolidColorBrush(Color.FromRgb(46, 60, 82));
                card.BorderThickness = new Thickness(1.2);
                card.CornerRadius = new CornerRadius(8);
                card.Margin = new Thickness(3);
                card.Cursor = Cursors.Hand;

                StackPanel sp = new StackPanel();
                sp.VerticalAlignment = VerticalAlignment.Center;
                sp.HorizontalAlignment = HorizontalAlignment.Center;

                TextBlock noteTxt = new TextBlock();
                noteTxt.FontFamily = new FontFamily("Cambria, Microsoft YaHei UI");
                noteTxt.FontSize = 22;
                noteTxt.FontWeight = FontWeights.Bold;
                noteTxt.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                noteTxt.HorizontalAlignment = HorizontalAlignment.Center;

                Border keyPill = new Border();
                keyPill.Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
                keyPill.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
                keyPill.BorderThickness = new Thickness(1);
                keyPill.CornerRadius = new CornerRadius(4);
                keyPill.Padding = new Thickness(8, 1, 8, 1);
                keyPill.Margin = new Thickness(0, 6, 0, 0);
                keyPill.HorizontalAlignment = HorizontalAlignment.Center;

                TextBlock keyTxt = new TextBlock();
                keyTxt.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
                keyTxt.FontSize = 12;
                keyTxt.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                keyPill.Child = keyTxt;

                sp.Children.Add(noteTxt);
                sp.Children.Add(keyPill);
                card.Child = sp;

                card.MouseLeftButtonDown += delegate (object s, MouseButtonEventArgs e)
                {
                    PreviewDeckSlotClick(slot);
                };

                _deckKeyBorders[i] = card;
                _deckNoteLabels[i] = noteTxt;
                _deckKeyLabels[i] = keyTxt;
                KeyDeckGrid.Children.Add(card);
            }
        }

        private void PreviewDeckSlotClick(int slot)
        {
            NotePitch p = BuildPitchForDeckSlot(slot, _manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight);
            _engine.PlaySinglePreviewNote(p, _config.Settings.PreviewInstrument);

            List<int> active = new List<int>();
            active.Add(slot);
            UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, active);
            TxtDeckCurrentNote.Text = "试听: " + p.ToDisplaySymbol();

            System.Windows.Threading.DispatcherTimer clearTimer = new System.Windows.Threading.DispatcherTimer();
            clearTimer.Interval = TimeSpan.FromMilliseconds(260);
            clearTimer.Tick += delegate
            {
                clearTimer.Stop();
                if (_engine.State != PlaybackState.Playing)
                {
                    UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
                }
            };
            clearTimer.Start();
        }

        private NotePitch BuildPitchForDeckSlot(int slot, bool left, bool middle, bool right)
        {
            NotePitch p = new NotePitch();
            p.Accidental = middle ? 1 : 0;

            if (slot < 7)
            {
                p.Degree = slot + 1;
                if (left) p.Octave = 1;
                else if (right) p.Octave = -1;
                else p.Octave = 0;
            }
            else
            {
                p.Degree = 1;
                if (left) p.Octave = 2;
                else if (right) p.Octave = 0;
                else p.Octave = 1;
            }
            return p;
        }

        private void CardMouseLeft_Click(object sender, MouseButtonEventArgs e)
        {
            if (_engine.State == PlaybackState.Playing) return;
            _manualPreviewLeft = !_manualPreviewLeft;
            if (_manualPreviewLeft) _manualPreviewRight = false;
            UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
        }

        private void CardMouseMiddle_Click(object sender, MouseButtonEventArgs e)
        {
            if (_engine.State == PlaybackState.Playing) return;
            _manualPreviewMiddle = !_manualPreviewMiddle;
            UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
        }

        private void CardMouseRight_Click(object sender, MouseButtonEventArgs e)
        {
            if (_engine.State == PlaybackState.Playing) return;
            _manualPreviewRight = !_manualPreviewRight;
            if (_manualPreviewRight) _manualPreviewLeft = false;
            UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
        }

        private void UpdateVirtualDeckVisuals(bool left, bool middle, bool right, List<int> activeSlots)
        {
            string[] normalNotes = { "1", "2", "3", "4", "5", "6", "7", "1̇" };
            string[] highNotes = { "1̇", "2̇", "3̇", "4̇", "5̇", "6̇", "7̇", "1̈" };
            string[] lowNotes = { "1̣", "2̣", "3̣", "4̣", "5̣", "6̣", "7̣", "1" };

            string[] labels = normalNotes;
            Color octaveColor = Color.FromRgb(241, 245, 249);
            if (left)
            {
                labels = highNotes;
                octaveColor = Color.FromRgb(251, 191, 36);
            }
            else if (right)
            {
                labels = lowNotes;
                octaveColor = Color.FromRgb(56, 189, 248);
            }

            string sharpPrefix = middle ? "#" : "";

            for (int i = 0; i < 8; i++)
            {
                bool isActive = (activeSlots != null && activeSlots.Contains(i));
                _deckNoteLabels[i].Text = sharpPrefix + labels[i];
                _deckNoteLabels[i].Foreground = new SolidColorBrush(isActive ? Colors.White : octaveColor);

                string keyLabel = (_config != null && _config.KeyBindings != null && i < _config.KeyBindings.NoteKeys.Length)
                    ? _config.KeyBindings.NoteKeys[i]
                    : "";
                _deckKeyLabels[i].Text = keyLabel;

                if (isActive)
                {
                    _deckKeyBorders[i].Background = new SolidColorBrush(left ? Color.FromRgb(217, 119, 6) : (right ? Color.FromRgb(2, 132, 199) : Color.FromRgb(5, 150, 105)));
                    _deckKeyBorders[i].BorderBrush = new SolidColorBrush(Colors.White);
                }
                else
                {
                    _deckKeyBorders[i].Background = new SolidColorBrush(Color.FromRgb(27, 35, 49));
                    _deckKeyBorders[i].BorderBrush = new SolidColorBrush(Color.FromRgb(46, 60, 82));
                }
            }

            CardMouseLeft.Background = new SolidColorBrush(left ? Color.FromRgb(180, 83, 9) : Color.FromRgb(27, 35, 49));
            CardMouseLeft.BorderBrush = new SolidColorBrush(left ? Color.FromRgb(251, 191, 36) : Color.FromRgb(46, 60, 82));

            CardMouseMiddle.Background = new SolidColorBrush(middle ? Color.FromRgb(109, 40, 217) : Color.FromRgb(27, 35, 49));
            CardMouseMiddle.BorderBrush = new SolidColorBrush(middle ? Color.FromRgb(167, 139, 250) : Color.FromRgb(46, 60, 82));

            CardMouseRight.Background = new SolidColorBrush(right ? Color.FromRgb(3, 105, 161) : Color.FromRgb(27, 35, 49));
            CardMouseRight.BorderBrush = new SolidColorBrush(right ? Color.FromRgb(56, 189, 248) : Color.FromRgb(46, 60, 82));
        }

        private void ApplyConfigToUi()
        {
            _isLoadingUi = true;
            try
            {
                PlaybackSettings s = _config.Settings;
                KeyBindingConfig k = _config.KeyBindings;

                SldSpeed.Value = Math.Max(0.5, Math.Min(2.0, s.SpeedMultiplier));
                TxtSpeedLabel.Text = string.Format(CultureInfo.InvariantCulture, "倍速 {0:0.00}x", SldSpeed.Value);
                ChkLoop.IsChecked = s.LoopPlayback;
                ChkFloatingHud.IsChecked = s.ShowFloatingHud;
                ChkObsDwmHide.IsChecked = s.ObsDwmHideHud;
                ChkAlwaysOnTop.IsChecked = s.AlwaysOnTop;
                Topmost = s.AlwaysOnTop;

                CmbPlayPauseHotkey.SelectedItem = k.PlayPauseHotkey;
                CmbStopHotkey.SelectedItem = k.StopHotkey;
                CmbPrevHotkey.SelectedItem = k.PrevSongHotkey;
                CmbNextHotkey.SelectedItem = k.NextSongHotkey;
                CmbToggleHudHotkey.SelectedItem = k.ToggleHudHotkey;
                ChkEscStop.IsChecked = k.EscEmergencyStop;

                for (int i = 0; i < 8; i++)
                {
                    _keyBindingBoxes[i].Text = k.NoteKeys[i];
                }

                CmbMouseMode.SelectedIndex = Math.Max(0, Math.Min(1, s.MouseMode));
                CmbHighOneMode.SelectedIndex = Math.Max(0, Math.Min(2, s.HighOneMode));
                CmbPressStyle.SelectedIndex = Math.Max(0, Math.Min(1, s.PressStyle));
                ChkKeepMouseHeld.IsChecked = s.KeepMouseModifierHeld;

                SelectInstrumentByTag(s.PreviewInstrument);

                TxtModifierLeadMs.Text = s.ModifierLeadMs.ToString();
                TxtModifierTailMs.Text = s.ModifierTailMs.ToString();
                TxtMinGapMs.Text = s.MinReleaseGapMs.ToString();
                TxtSustainRatio.Text = s.SustainRatio.ToString("0.00", CultureInfo.InvariantCulture);
                TxtTapHoldMs.Text = s.TapHoldMs.ToString();
                TxtCountdownMs.Text = s.CountdownMs.ToString();

                CmbInstrumentMode.SelectedIndex = Math.Max(0, Math.Min(1, s.InstrumentMode));
                BtnQuickCalibSuona.Visibility = (s.InstrumentMode == (int)InstrumentPlayMode.SuonaMouseSlider) ? Visibility.Visible : Visibility.Collapsed;
                CmbSuonaDragMode.SelectedIndex = s.SuonaUseRelativeDrag ? 1 : 0;
                ChkSuonaHoldAcross.IsChecked = s.SuonaHoldAcrossNotes;
                ChkSuonaAutoFit.IsChecked = s.SuonaAutoFitOctave;
                TxtSuonaTopX.Text = s.SuonaTopX.ToString();
                TxtSuonaTopY.Text = s.SuonaTopY.ToString();
                TxtSuonaBottomX.Text = s.SuonaBottomX.ToString();
                TxtSuonaBottomY.Text = s.SuonaBottomY.ToString();
                TxtSuonaSlideSteps.Text = s.SuonaSlideSteps.ToString();
                TxtSuonaRelPx.Text = s.SuonaRelativePxPerSemitone.ToString();
                TxtSuonaTranspose.Text = s.SuonaTransposeSemitones.ToString();

                UpdateHotkeyHeaderText();
                UpdateVirtualDeckVisuals(false, false, false, new List<int>());
            }
            finally
            {
                _isLoadingUi = false;
            }
        }

        private void SelectInstrumentByTag(int gmProgram)
        {
            for (int i = 0; i < CmbPreviewInstrument.Items.Count; i++)
            {
                ComboBoxItem item = CmbPreviewInstrument.Items[i] as ComboBoxItem;
                if (item != null && item.Tag != null && item.Tag.ToString() == gmProgram.ToString())
                {
                    CmbPreviewInstrument.SelectedIndex = i;
                    return;
                }
            }
            CmbPreviewInstrument.SelectedIndex = 0;
        }

        private void RefreshAdminBadge()
        {
            if (Win32Input.IsRunningAsAdministrator())
            {
                BtnAdminStatus.Content = "✓ 管理员模式 (已就绪)";
                BtnAdminStatus.Background = new SolidColorBrush(Color.FromRgb(6, 78, 59));
                BtnAdminStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                BtnAdminStatus.IsEnabled = false;
            }
            else
            {
                BtnAdminStatus.Content = "⚠ 普通权限 · 以管理员重启";
                BtnAdminStatus.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
                BtnAdminStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                BtnAdminStatus.ToolTip = "若游戏以管理员身份运行，普通权限可能无法发送键鼠信号；点击此按钮一键提权重启";
            }
        }

        private void BtnAdminStatus_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentSongEdits();
            ConfigStore.Save(_config);
            if (Win32Input.RestartAsAdministrator())
            {
                Application.Current.Shutdown();
            }
        }

        private void RefreshSongList(string selectSongId)
        {
            string query = (TxtSearchSong.Text ?? "").Trim().ToLowerInvariant();
            List<SongEntry> filtered = new List<SongEntry>();

            for (int i = 0; i < _config.Songs.Count; i++)
            {
                SongEntry song = _config.Songs[i];
                if (string.IsNullOrEmpty(query) ||
                    (song.Name != null && song.Name.ToLowerInvariant().Contains(query)) ||
                    (song.Category != null && song.Category.ToLowerInvariant().Contains(query)))
                {
                    filtered.Add(song);
                }
            }

            _isLoadingUi = true;
            try
            {
                LstSongs.ItemsSource = null;
                LstSongs.ItemsSource = filtered;
                TxtSongCount.Text = string.Format("{0} 首", filtered.Count);

                SongEntry toSelect = null;
                if (!string.IsNullOrEmpty(selectSongId))
                {
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        if (filtered[i].Id == selectSongId) { toSelect = filtered[i]; break; }
                    }
                }
                if (toSelect == null && filtered.Count > 0) toSelect = filtered[0];
                LstSongs.SelectedItem = toSelect;
                LoadSongIntoEditor(toSelect);
                SyncHudSongSelection();
            }
            finally
            {
                _isLoadingUi = false;
            }
        }

        private void SyncHudSongSelection()
        {
            if (_hudWindow != null && _config != null)
            {
                _hudWindow.SyncSongs(_config.Songs, _selectedSong != null ? _selectedSong.Id : "");
            }
        }

        private void LoadSongIntoEditor(SongEntry song)
        {
            bool prevLoading = _isLoadingUi;
            _isLoadingUi = true;
            try
            {
                _selectedSong = song;
                if (song == null)
                {
                    TxtSongName.Text = "";
                    TxtBpm.Text = "80";
                    TxtSongDescription.Text = "";
                    TxtScoreEditor.Text = "";
                    _parsedScore = new ParsedScore();
                    return;
                }

                _config.SelectedSongId = song.Id;
                TxtSongName.Text = song.Name ?? "";
                TxtBpm.Text = song.Bpm.ToString();
                TxtSongDescription.Text = string.IsNullOrEmpty(song.Notes) ? "提示：在下方直接编写简谱，或使用上方快捷按钮插入音符。" : song.Notes;
                TxtScoreEditor.Text = song.ScoreText ?? "";
                ReparseEditorScore();
            }
            finally
            {
                _isLoadingUi = prevLoading;
            }
        }

        private void SaveCurrentSongEdits()
        {
            if (_selectedSong == null) return;
            _selectedSong.Name = string.IsNullOrWhiteSpace(TxtSongName.Text) ? "未命名曲谱" : TxtSongName.Text.Trim();
            int bpmVal;
            if (int.TryParse(TxtBpm.Text.Trim(), out bpmVal) && bpmVal >= 20 && bpmVal <= 360)
            {
                _selectedSong.Bpm = bpmVal;
            }
            _selectedSong.ScoreText = TxtScoreEditor.Text ?? "";
        }

        private void ReparseEditorScore()
        {
            if (TxtBpm == null || TxtScoreEditor == null || TxtParseSummary == null || TxtParseWarnings == null) return;
            int fallbackBpm = 80;
            int.TryParse(TxtBpm.Text.Trim(), out fallbackBpm);
            if (fallbackBpm < 20 || fallbackBpm > 360) fallbackBpm = 80;

            _parsedScore = ScoreParser.Parse(TxtScoreEditor.Text, fallbackBpm);

            double speed = _config != null ? _config.Settings.SpeedMultiplier : 1.0;
            double totalSeconds = (_parsedScore.TotalBeats * 60.0 / Math.Max(20, _parsedScore.Bpm)) / Math.Max(0.25, speed);
            int noteEvents = 0;
            for (int i = 0; i < _parsedScore.Events.Count; i++)
            {
                if (!_parsedScore.Events[i].IsRest) noteEvents++;
            }

            TxtParseSummary.Text = string.Format(
                "已解析 {0} 个音符 · 共 {1:0.#} 拍 · 预计时长 {2:0.0} 秒 (生效 BPM: {3})",
                noteEvents, _parsedScore.TotalBeats, totalSeconds, _parsedScore.Bpm);

            if (_parsedScore.Warnings.Count > 0)
            {
                TxtParseWarnings.Text = string.Format("提示({0}): {1}", _parsedScore.Warnings.Count, _parsedScore.Warnings[0]);
            }
            else
            {
                TxtParseWarnings.Text = "";
            }
        }

        // ==================== PLAYBACK CONTROLS ====================

        private void StartPlayback(PlaybackMode mode, int countdownOverrideMs)
        {
            SaveCurrentSongEdits();
            ReparseEditorScore();

            if (_parsedScore == null || _parsedScore.Events.Count == 0)
            {
                MessageBox.Show("当前曲谱为空或没有可演奏的音符，请先编写或选择一首曲谱。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ConfigStore.Save(_config);
            string title = (_selectedSong != null) ? _selectedSong.Name : "当前曲谱";
            _engine.StartOrTogglePause(title, _parsedScore, _config.KeyBindings, _config.Settings, mode, countdownOverrideMs);
        }

        private void BtnPlayLive_Click(object sender, RoutedEventArgs e)
        {
            StartPlayback(PlaybackMode.LiveGameInput, _config.Settings.CountdownMs);
        }

        private void BtnAudioPreview_Click(object sender, RoutedEventArgs e)
        {
            StartPlayback(PlaybackMode.AudioPreview, 0);
        }

        private void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            if (_engine.State == PlaybackState.Playing)
            {
                _engine.Pause();
            }
            else if (_engine.State == PlaybackState.Paused)
            {
                StartPlayback(_engine.Mode, _engine.Mode == PlaybackMode.LiveGameInput ? 500 : 0);
            }
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _engine.Stop();
        }

        // ==================== GLOBAL HOTKEY HANDLERS ====================

        private void Hotkey_PlayPause()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_engine.State == PlaybackState.Playing)
                {
                    _engine.Pause();
                    TxtPlaybackBanner.Text = string.Format("✓ 已响应快捷键 {0}：暂停演奏", _config.KeyBindings.PlayPauseHotkey);
                }
                else
                {
                    // Triggered inside game via hotkey -> start almost immediately (120ms settle)
                    TxtPlaybackBanner.Text = string.Format("✓ 已响应快捷键 {0}：开始实战演奏", _config.KeyBindings.PlayPauseHotkey);
                    StartPlayback(PlaybackMode.LiveGameInput, 120);
                }
            }));
        }

        private void Hotkey_Stop()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                _engine.Stop();
                TxtPlaybackBanner.Text = string.Format("✓ 已响应快捷键 {0}：已停止并重置", _config.KeyBindings.StopHotkey);
            }));
        }

        private void Hotkey_EscEmergencyStop()
        {
            if (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.Paused)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _engine.Stop();
                    TxtPlaybackBanner.Text = "检测到 ESC 退出乐器，已安全停止并释放全部键鼠";
                }));
            }
        }

        private void Hotkey_PrevSong()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                SwitchSongByOffset(-1);
            }));
        }

        private void Hotkey_NextSong()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                SwitchSongByOffset(1);
            }));
        }

        private void Hotkey_ToggleHud()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                bool nextShow = !(_hudWindow != null && _hudWindow.IsVisible);
                _isLoadingUi = true;
                ChkFloatingHud.IsChecked = nextShow;
                _config.Settings.ShowFloatingHud = nextShow;
                _isLoadingUi = false;
                ShowOrHideHud(nextShow);
                ConfigStore.Save(_config);
                TxtPlaybackBanner.Text = nextShow
                    ? string.Format("✓ 已显示悬浮条（按 {0} 一键隐藏）", _config.KeyBindings.ToggleHudHotkey)
                    : string.Format("✓ 已隐藏悬浮条（可放心录屏，按 {0} 重新呼出）", _config.KeyBindings.ToggleHudHotkey);
            }));
        }

        private void BtnStartSuonaCalibration_Click(object sender, RoutedEventArgs e)
        {
            if (_suonaCalibStep > 0)
            {
                _suonaCalibStep = 0;
                _hotkeys.IsCalibratingSuona = false;
                BtnStartSuonaCalib.Content = "🎯 开始2点校准 (进游戏按 F4)";
                BtnQuickCalibSuona.Content = "🎯 校准滑条";
                TxtSuonaCalibStatus.Text = "已取消校准。";
                return;
            }

            _engine.Stop();
            _suonaCalibStep = 1;
            _hotkeys.IsCalibratingSuona = true;
            BtnStartSuonaCalib.Content = "取消校准";
            BtnQuickCalibSuona.Content = "校准中(按F4)...";
            string msg = "【第 1/2 步】请切回游戏打开唢呐滑条，将鼠标指到最上方长刻度【高音 1】，然后按 F4！";
            TxtSuonaCalibStatus.Text = msg;
            TxtSuonaCalibStatus.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            TxtPlaybackBanner.Text = msg;
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            if (_hudWindow != null && _hudWindow.IsVisible)
            {
                PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
                snap.SongName = "唢呐校准 1/2：指高音1按F4";
                snap.CurrentNoteDisplay = "高音1";
                _hudWindow.UpdateSnapshot(snap);
            }
        }

        private void Hotkey_SuonaCalibrationPoint()
        {
            int cx, cy;
            if (!Win32Input.GetCursorPosition(out cx, out cy)) return;

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_suonaCalibStep == 1)
                {
                    _config.Settings.SuonaTopX = cx;
                    _config.Settings.SuonaTopY = cy;
                    _isLoadingUi = true;
                    TxtSuonaTopX.Text = cx.ToString();
                    TxtSuonaTopY.Text = cy.ToString();
                    _isLoadingUi = false;
                    _suonaCalibStep = 2;

                    string msg = string.Format("✓ 已记录高音1 ({0}, {1})！【第 2/2 步】请将鼠标移到最下方长刻度【低音 1】，再按 F4！", cx, cy);
                    TxtSuonaCalibStatus.Text = msg;
                    TxtPlaybackBanner.Text = msg;
                    if (_hudWindow != null && _hudWindow.IsVisible)
                    {
                        PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
                        snap.SongName = "唢呐校准 2/2：指低音1按F4";
                        snap.CurrentNoteDisplay = "低音1";
                        _hudWindow.UpdateSnapshot(snap);
                    }
                    try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                }
                else if (_suonaCalibStep == 2)
                {
                    _config.Settings.SuonaBottomX = cx;
                    _config.Settings.SuonaBottomY = cy;
                    // If user accidentally picked bottom first and top second, auto-swap so TopY < BottomY!
                    if (_config.Settings.SuonaTopY > _config.Settings.SuonaBottomY)
                    {
                        int tx = _config.Settings.SuonaTopX; int ty = _config.Settings.SuonaTopY;
                        _config.Settings.SuonaTopX = _config.Settings.SuonaBottomX;
                        _config.Settings.SuonaTopY = _config.Settings.SuonaBottomY;
                        _config.Settings.SuonaBottomX = tx;
                        _config.Settings.SuonaBottomY = ty;
                    }

                    _isLoadingUi = true;
                    TxtSuonaTopX.Text = _config.Settings.SuonaTopX.ToString();
                    TxtSuonaTopY.Text = _config.Settings.SuonaTopY.ToString();
                    TxtSuonaBottomX.Text = _config.Settings.SuonaBottomX.ToString();
                    TxtSuonaBottomY.Text = _config.Settings.SuonaBottomY.ToString();
                    _isLoadingUi = false;

                    _suonaCalibStep = 0;
                    _hotkeys.IsCalibratingSuona = false;
                    BtnStartSuonaCalib.Content = "🎯 开始2点校准 (进游戏按 F4)";
                    BtnQuickCalibSuona.Content = "🎯 校准滑条";
                    ConfigStore.Save(_config);

                    int spanPx = Math.Abs(_config.Settings.SuonaBottomY - _config.Settings.SuonaTopY);
                    string doneMsg = string.Format(
                        "✓ 唢呐滑条校准完成！高音1({0},{1}) → 低音1({2},{3})，总长 {4}px，现在按 {5} 即可吹奏！",
                        _config.Settings.SuonaTopX, _config.Settings.SuonaTopY,
                        _config.Settings.SuonaBottomX, _config.Settings.SuonaBottomY,
                        spanPx, _config.KeyBindings.PlayPauseHotkey);
                    TxtSuonaCalibStatus.Text = doneMsg;
                    TxtSuonaCalibStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                    TxtPlaybackBanner.Text = doneMsg;
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                    if (_hudWindow != null && _hudWindow.IsVisible)
                    {
                        PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
                        snap.SongName = _selectedSong != null ? _selectedSong.Name : "校准完成";
                        snap.CurrentNoteDisplay = "校准完成";
                        _hudWindow.UpdateSnapshot(snap);
                    }
                    try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
                }
            }));
        }

        private void CmbInstrumentMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            _engine.Stop();
            _config.Settings.InstrumentMode = Math.Max(0, CmbInstrumentMode.SelectedIndex);
            bool isSuona = (_config.Settings.InstrumentMode == (int)InstrumentPlayMode.SuonaMouseSlider);
            BtnQuickCalibSuona.Visibility = isSuona ? Visibility.Visible : Visibility.Collapsed;
            ConfigStore.Save(_config);

            TxtPlaybackBanner.Text = isSuona
                ? "已切换【唢呐 · 鼠标滑条模式】首次使用请先点「🎯 校准滑条」记录高/低音1坐标"
                : "已切换【笛子 · 键鼠按键模式】";
            TxtPlaybackBanner.Foreground = new SolidColorBrush(isSuona ? Color.FromRgb(251, 191, 36) : Color.FromRgb(56, 189, 248));
        }

        private void SuonaSettingsText_Changed(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            int iv;
            if (int.TryParse(TxtSuonaTopX.Text.Trim(), out iv)) _config.Settings.SuonaTopX = iv;
            if (int.TryParse(TxtSuonaTopY.Text.Trim(), out iv)) _config.Settings.SuonaTopY = iv;
            if (int.TryParse(TxtSuonaBottomX.Text.Trim(), out iv)) _config.Settings.SuonaBottomX = iv;
            if (int.TryParse(TxtSuonaBottomY.Text.Trim(), out iv)) _config.Settings.SuonaBottomY = iv;
            if (int.TryParse(TxtSuonaSlideSteps.Text.Trim(), out iv) && iv >= 1 && iv <= 20) _config.Settings.SuonaSlideSteps = iv;
            if (int.TryParse(TxtSuonaRelPx.Text.Trim(), out iv) && iv >= 4 && iv <= 100) _config.Settings.SuonaRelativePxPerSemitone = iv;
            if (int.TryParse(TxtSuonaTranspose.Text.Trim(), out iv) && iv >= -24 && iv <= 24) _config.Settings.SuonaTransposeSemitones = iv;
            ConfigStore.Save(_config);
        }

        private void SwitchSongByOffset(int delta)
        {
            if (_config.Songs.Count == 0) return;
            SaveCurrentSongEdits();
            _engine.Stop();
            int curIdx = 0;
            for (int i = 0; i < _config.Songs.Count; i++)
            {
                if (_selectedSong != null && _config.Songs[i].Id == _selectedSong.Id)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + delta + _config.Songs.Count) % _config.Songs.Count;
            SongEntry nextSong = _config.Songs[nextIdx];
            RefreshSongList(nextSong.Id);
            ConfigStore.Save(_config);

            TxtPlaybackBanner.Text = string.Format(
                "✓ 已切换曲谱 [{0}/{1}]：{2} (按 {3} 开始演奏)",
                nextIdx + 1, _config.Songs.Count, nextSong.Name, _config.KeyBindings.PlayPauseHotkey);
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));

            if (_hudWindow != null && _hudWindow.IsVisible)
            {
                _hudWindow.SyncSongs(_config.Songs, nextSong.Id);
                PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
                snap.SongName = nextSong.Name;
                snap.State = PlaybackState.Stopped;
                snap.CurrentNoteDisplay = "已切歌";
                _hudWindow.UpdateSnapshot(snap);
            }
        }

        private void SelectSongByIdFromHud(string songId)
        {
            if (string.IsNullOrEmpty(songId) || _config == null) return;
            if (_selectedSong != null && _selectedSong.Id == songId) return;

            SaveCurrentSongEdits();
            _engine.Stop();
            RefreshSongList(songId);
            ConfigStore.Save(_config);

            if (_selectedSong != null)
            {
                TxtPlaybackBanner.Text = string.Format(
                    "✓ 悬浮条已选歌：{0} (按 {1} 开始演奏)",
                    _selectedSong.Name, _config.KeyBindings.PlayPauseHotkey);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            }
        }

        private void Engine_StatusChanged(PlaybackStatusSnapshot snap)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                DeckProgress.Value = snap.ProgressRatio;
                TxtDeckCurrentNote.Text = "当前: " + (string.IsNullOrEmpty(snap.CurrentNoteDisplay) ? "-" : snap.CurrentNoteDisplay);
                TxtDeckUpcoming.Text = string.IsNullOrEmpty(snap.UpcomingNotesDisplay) ? "" : "下接: " + snap.UpcomingNotesDisplay;

                if (snap.State == PlaybackState.Playing)
                {
                    string modeLabel = snap.Mode == PlaybackMode.LiveGameInput ? "实战演奏中 (发送键鼠)" : "本地笛声试听中";
                    TxtPlaybackBanner.Text = string.Format("● {0} · {1}/{2} ({3} BPM)", modeLabel, snap.CurrentEventIndex + 1, snap.TotalEvents, snap.EffectiveBpm);
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                    BtnPause.Content = "⏸ 暂停";
                    UpdateVirtualDeckVisuals(snap.LeftMouseDown, snap.MiddleMouseDown, snap.RightMouseDown, snap.ActiveKeySlots);
                }
                else if (snap.State == PlaybackState.Paused)
                {
                    TxtPlaybackBanner.Text = string.Format("❚❚ 已暂停 ({0}/{1}) · 按 {2} 继续", snap.CurrentEventIndex, snap.TotalEvents, _config.KeyBindings.PlayPauseHotkey);
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                    BtnPause.Content = "▶ 继续";
                    UpdateVirtualDeckVisuals(false, false, false, new List<int>());
                }
                else
                {
                    TxtPlaybackBanner.Text = string.Format("待命 · 游戏内按 {0} 开始/暂停，{1} 停止", _config.KeyBindings.PlayPauseHotkey, _config.KeyBindings.StopHotkey);
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                    BtnPause.Content = "⏸ 暂停";
                    UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
                }

                if (_hudWindow != null && _hudWindow.IsVisible)
                {
                    _hudWindow.UpdateSnapshot(snap);
                }
            }));
        }

        // ==================== QUICK NOTE COMPOSER ====================

        private void BtnQuickNote_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string deg = btn.Tag.ToString();

            string token = deg;
            if (deg != "0")
            {
                string octPrefix = "";
                if (CmbInsertOctave.SelectedIndex == 0) octPrefix = "-";
                else if (CmbInsertOctave.SelectedIndex == 2) octPrefix = "+";
                else if (CmbInsertOctave.SelectedIndex == 3) octPrefix = "++";

                string sharp = (ChkInsertSharp.IsChecked == true) ? "#" : "";
                token = octPrefix + sharp + deg;

                NotePitch previewPitch;
                string warn;
                if (ScoreParser.TryParseSingleNotePitch(token, out previewPitch, out warn))
                {
                    _engine.PlaySinglePreviewNote(previewPitch, _config.Settings.PreviewInstrument);
                }
            }

            string beatSuffix = "";
            if (CmbInsertBeat.SelectedIndex == 0) beatSuffix = "//";
            else if (CmbInsertBeat.SelectedIndex == 1) beatSuffix = "/";
            else if (CmbInsertBeat.SelectedIndex == 3) beatSuffix = "=";
            else if (CmbInsertBeat.SelectedIndex == 4) beatSuffix = "-";

            InsertTextAtCaret(token + beatSuffix + " ");
        }

        private void BtnQuickSymbol_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string tag = btn.Tag.ToString();
            if (tag == "BRACKET")
            {
                int caret = TxtScoreEditor.CaretIndex;
                TxtScoreEditor.Text = TxtScoreEditor.Text.Insert(caret, "[ ] ");
                TxtScoreEditor.CaretIndex = caret + 1;
                TxtScoreEditor.Focus();
            }
            else
            {
                InsertTextAtCaret(tag + " ");
            }
        }

        private void InsertTextAtCaret(string text)
        {
            int caret = TxtScoreEditor.CaretIndex;
            TxtScoreEditor.Text = TxtScoreEditor.Text.Insert(caret, text);
            TxtScoreEditor.CaretIndex = caret + text.Length;
            TxtScoreEditor.Focus();
        }

        // ==================== SONG LIBRARY ACTIONS ====================

        private void TxtSearchSong_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi) return;
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
        }

        private void LstSongs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingUi) return;
            SaveCurrentSongEdits();
            SongEntry chosen = LstSongs.SelectedItem as SongEntry;
            if (chosen != null)
            {
                _engine.Stop();
                LoadSongIntoEditor(chosen);
                SyncHudSongSelection();
                ConfigStore.Save(_config);
            }
        }

        private void BtnNewSong_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentSongEdits();
            SongEntry song = new SongEntry();
            song.Name = "新建曲谱 " + (_config.Songs.Count + 1);
            song.Category = "自定义";
            song.Bpm = 88;
            song.Notes = "自定义曲谱";
            song.ScoreText = "// 在此处编写你的简谱\n@bpm 88\n\n1 2 3 5 6 +1 -\n";
            _config.Songs.Insert(0, song);
            ConfigStore.Save(_config);
            RefreshSongList(song.Id);
            TxtSongName.Focus();
            TxtSongName.SelectAll();
        }

        private void BtnImportMidi_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "选择标准 MIDI (.mid) 曲谱文件";
            dlg.Filter = "MIDI 文件 (*.mid;*.midi)|*.mid;*.midi|所有文件 (*.*)|*.*";
            if (dlg.ShowDialog() != true) return;

            try
            {
                MidiImportResult res = MidiImporter.ImportMidiFile(dlg.FileName);
                SongEntry song = new SongEntry();
                song.Name = res.SuggestedTitle + " (MIDI导入)";
                song.Category = "MIDI导入";
                song.Bpm = res.Bpm;
                song.Notes = string.Format("从 MIDI 导入：共 {0} 个旋律音符，自动移调 {1} 半音适配游戏音域。", res.NoteCount, res.TransposeSemitones);
                song.ScoreText = res.ScoreText;

                _config.Songs.Insert(0, song);
                ConfigStore.Save(_config);
                RefreshSongList(song.Id);

                MessageBox.Show(
                    string.Format("MIDI 导入成功！\n提取主旋律 {0} 个音符，速度 {1} BPM。\n建议先点击「♪ 笛声试听」检查效果。", res.NoteCount, res.Bpm),
                    "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("MIDI 导入失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnImportFile_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "导入自定义曲谱 (JSON 或 TXT 简谱)";
            dlg.Filter = "曲谱文件 (*.json;*.txt)|*.json;*.txt|所有文件 (*.*)|*.*";
            if (dlg.ShowDialog() != true) return;

            try
            {
                SongEntry song;
                if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    song = ConfigStore.ImportSongJson(dlg.FileName);
                }
                else
                {
                    song = new SongEntry();
                    song.Name = Path.GetFileNameWithoutExtension(dlg.FileName);
                    song.Category = "文本导入";
                    song.Bpm = 84;
                    song.ScoreText = File.ReadAllText(dlg.FileName, Encoding.UTF8);
                    ParsedScore ps = ScoreParser.Parse(song.ScoreText, 84);
                    song.Bpm = ps.Bpm;
                }

                _config.Songs.Insert(0, song);
                ConfigStore.Save(_config);
                RefreshSongList(song.Id);
            }
            catch (Exception ex)
            {
                MessageBox.Show("导入失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnExportSong_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSong == null) return;
            SaveCurrentSongEdits();
            SaveFileDialog dlg = new SaveFileDialog();
            dlg.Title = "导出曲谱 JSON";
            dlg.Filter = "曲谱 JSON (*.json)|*.json|纯文本简谱 (*.txt)|*.txt";
            dlg.FileName = SanitizeFileName(_selectedSong.Name);
            if (dlg.ShowDialog() != true) return;

            try
            {
                if (dlg.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(dlg.FileName, _selectedSong.ScoreText ?? "", Encoding.UTF8);
                }
                else
                {
                    ConfigStore.ExportSongJson(_selectedSong, dlg.FileName);
                }
                MessageBox.Show("导出成功！", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("导出失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnDeleteSong_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSong == null) return;
            if (MessageBox.Show("确定要删除曲谱「" + _selectedSong.Name + "」吗？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }
            _engine.Stop();
            _config.Songs.Remove(_selectedSong);
            ConfigStore.Save(_config);
            RefreshSongList("");
        }

        private void BtnRestorePresets_Click(object sender, RoutedEventArgs e)
        {
            List<SongEntry> presets = PresetSongs.GetDefaultSongs();
            int updatedOrAdded = 0;
            for (int i = 0; i < presets.Count; i++)
            {
                SongEntry existing = null;
                for (int j = 0; j < _config.Songs.Count; j++)
                {
                    if (_config.Songs[j].Id == presets[i].Id) { existing = _config.Songs[j]; break; }
                }
                if (existing == null)
                {
                    _config.Songs.Add(presets[i]);
                    updatedOrAdded++;
                }
                else
                {
                    existing.Name = presets[i].Name;
                    existing.Category = presets[i].Category;
                    existing.Bpm = presets[i].Bpm;
                    existing.Notes = presets[i].Notes;
                    existing.ScoreText = presets[i].ScoreText;
                    updatedOrAdded++;
                }
            }
            ConfigStore.Save(_config);
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
            MessageBox.Show(string.Format("已重置并恢复全部 {0} 首内置曲谱（你新建/导入的自定义曲谱不受影响）。", updatedOrAdded), "恢复完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnSaveSong_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentSongEdits();
            ConfigStore.Save(_config);
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
            TxtPlaybackBanner.Text = "✓ 曲谱已保存至本地数据目录";
        }

        // ==================== EDITOR & SETTINGS CHANGE HANDLERS ====================

        private void SongMeta_Changed(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi) return;
            SaveCurrentSongEdits();
            ReparseEditorScore();
        }

        private void TxtScoreEditor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi) return;
            SaveCurrentSongEdits();
            ReparseEditorScore();
        }

        private void SldSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoadingUi || _config == null) return;
            _config.Settings.SpeedMultiplier = Math.Round(SldSpeed.Value, 2);
            TxtSpeedLabel.Text = string.Format(CultureInfo.InvariantCulture, "倍速 {0:0.00}x", _config.Settings.SpeedMultiplier);
            ReparseEditorScore();
            ConfigStore.Save(_config);
        }

        private void SettingsControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;

            _config.Settings.LoopPlayback = (ChkLoop.IsChecked == true);
            _config.Settings.KeepMouseModifierHeld = (ChkKeepMouseHeld.IsChecked == true);
            _config.Settings.MouseMode = Math.Max(0, CmbMouseMode.SelectedIndex);
            _config.Settings.HighOneMode = Math.Max(0, CmbHighOneMode.SelectedIndex);
            _config.Settings.PressStyle = Math.Max(0, CmbPressStyle.SelectedIndex);
            _config.Settings.SuonaUseRelativeDrag = (CmbSuonaDragMode.SelectedIndex == 1);
            _config.Settings.SuonaHoldAcrossNotes = (ChkSuonaHoldAcross.IsChecked == true);
            _config.Settings.SuonaAutoFitOctave = (ChkSuonaAutoFit.IsChecked == true);

            ComboBoxItem instItem = CmbPreviewInstrument.SelectedItem as ComboBoxItem;
            if (instItem != null && instItem.Tag != null)
            {
                int prog;
                if (int.TryParse(instItem.Tag.ToString(), out prog))
                {
                    _config.Settings.PreviewInstrument = prog;
                }
            }

            if (CmbPlayPauseHotkey.SelectedItem != null) _config.KeyBindings.PlayPauseHotkey = CmbPlayPauseHotkey.SelectedItem.ToString();
            if (CmbStopHotkey.SelectedItem != null) _config.KeyBindings.StopHotkey = CmbStopHotkey.SelectedItem.ToString();
            if (CmbPrevHotkey.SelectedItem != null) _config.KeyBindings.PrevSongHotkey = CmbPrevHotkey.SelectedItem.ToString();
            if (CmbNextHotkey.SelectedItem != null) _config.KeyBindings.NextSongHotkey = CmbNextHotkey.SelectedItem.ToString();
            if (CmbToggleHudHotkey.SelectedItem != null) _config.KeyBindings.ToggleHudHotkey = CmbToggleHudHotkey.SelectedItem.ToString();
            _config.KeyBindings.EscEmergencyStop = (ChkEscStop.IsChecked == true);

            ApplyHotkeysToManager();
            UpdateHotkeyHeaderText();
            ConfigStore.Save(_config);
        }

        private void NoteKeyText_Changed(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            for (int i = 0; i < 8; i++)
            {
                string val = (_keyBindingBoxes[i].Text ?? "").Trim().ToUpperInvariant();
                if (!string.IsNullOrEmpty(val))
                {
                    _config.KeyBindings.NoteKeys[i] = val;
                }
            }
            UpdateVirtualDeckVisuals(_manualPreviewLeft, _manualPreviewMiddle, _manualPreviewRight, new List<int>());
            ConfigStore.Save(_config);
        }

        private void TimingText_Changed(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            int iv;
            double dv;

            if (int.TryParse(TxtModifierLeadMs.Text.Trim(), out iv) && iv >= 0 && iv <= 200) _config.Settings.ModifierLeadMs = iv;
            if (int.TryParse(TxtModifierTailMs.Text.Trim(), out iv) && iv >= 0 && iv <= 200) _config.Settings.ModifierTailMs = iv;
            if (int.TryParse(TxtMinGapMs.Text.Trim(), out iv) && iv >= 5 && iv <= 200) _config.Settings.MinReleaseGapMs = iv;
            if (int.TryParse(TxtTapHoldMs.Text.Trim(), out iv) && iv >= 15 && iv <= 400) _config.Settings.TapHoldMs = iv;
            if (int.TryParse(TxtCountdownMs.Text.Trim(), out iv) && iv >= 0 && iv <= 10000) _config.Settings.CountdownMs = iv;
            if (double.TryParse(TxtSustainRatio.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out dv) && dv >= 0.25 && dv <= 0.96)
            {
                _config.Settings.SustainRatio = dv;
            }
            ConfigStore.Save(_config);
        }

        private void BtnResetKeys_Click(object sender, RoutedEventArgs e)
        {
            _config.KeyBindings.NoteKeys = new string[] { "Z", "X", "C", "V", "B", "N", "M", "," };
            ApplyConfigToUi();
            ConfigStore.Save(_config);
        }

        private void ChkFloatingHud_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            bool show = (ChkFloatingHud.IsChecked == true);
            _config.Settings.ShowFloatingHud = show;
            ShowOrHideHud(show);
            ConfigStore.Save(_config);
        }

        private void ChkObsDwmHide_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            bool hide = (ChkObsDwmHide.IsChecked == true);
            _config.Settings.ObsDwmHideHud = hide;
            if (_hudWindow != null)
            {
                _hudWindow.SetObsDwmHide(hide);
            }
            ConfigStore.Save(_config);
        }

        private void ChkAlwaysOnTop_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            bool top = (ChkAlwaysOnTop.IsChecked == true);
            _config.Settings.AlwaysOnTop = top;
            Topmost = top;
            ConfigStore.Save(_config);
        }

        private void ShowOrHideHud(bool show)
        {
            if (show)
            {
                if (_hudWindow == null)
                {
                    _hudWindow = new FloatingHudWindow();
                    _hudWindow.ClosedByUser += delegate
                    {
                        _isLoadingUi = true;
                        ChkFloatingHud.IsChecked = false;
                        _config.Settings.ShowFloatingHud = false;
                        _isLoadingUi = false;
                        ConfigStore.Save(_config);
                    };
                    _hudWindow.SongSelected += delegate (string songId)
                    {
                        SelectSongByIdFromHud(songId);
                    };
                    _hudWindow.PrevSongRequested += delegate
                    {
                        SwitchSongByOffset(-1);
                    };
                    _hudWindow.NextSongRequested += delegate
                    {
                        SwitchSongByOffset(1);
                    };
                    _hudWindow.PlayPauseRequested += delegate
                    {
                        if (_engine.State == PlaybackState.Playing)
                        {
                            _engine.Pause();
                        }
                        else
                        {
                            StartPlayback(PlaybackMode.LiveGameInput, _config.Settings.CountdownMs);
                        }
                    };
                    _hudWindow.StopRequested += delegate
                    {
                        _engine.Stop();
                    };
                }
                _hudWindow.SetObsDwmHide(_config.Settings.ObsDwmHideHud);
                _hudWindow.UpdateHotkeyHint(
                    _config.KeyBindings.PlayPauseHotkey,
                    _config.KeyBindings.StopHotkey,
                    _config.KeyBindings.PrevSongHotkey,
                    _config.KeyBindings.NextSongHotkey,
                    _config.KeyBindings.ToggleHudHotkey);
                _hudWindow.SyncSongs(_config.Songs, _selectedSong != null ? _selectedSong.Id : "");
                PlaybackStatusSnapshot initSnap = new PlaybackStatusSnapshot();
                initSnap.SongName = _selectedSong != null ? _selectedSong.Name : "";
                initSnap.State = _engine.State;
                _hudWindow.UpdateSnapshot(initSnap);
                _hudWindow.Show();
            }
            else if (_hudWindow != null)
            {
                _hudWindow.Hide();
            }
        }

        private void ApplyHotkeysToManager()
        {
            _hotkeys.UpdateHotkeys(
                _config.KeyBindings.PlayPauseHotkey,
                _config.KeyBindings.StopHotkey,
                _config.KeyBindings.PrevSongHotkey,
                _config.KeyBindings.NextSongHotkey,
                _config.KeyBindings.ToggleHudHotkey,
                _config.KeyBindings.EscEmergencyStop);
        }

        private void UpdateHotkeyHeaderText()
        {
            ChkFloatingHud.Content = string.Format("悬浮条 ({0})", _config.KeyBindings.ToggleHudHotkey);
            TxtHeaderHotkeySummary.Text = string.Format(
                "全局快捷键：{0} 播/停 · {1} 停 · {2}/{3} 切歌 · {4} 悬浮条显隐{5} ｜ 监听：{6}",
                _config.KeyBindings.PlayPauseHotkey,
                _config.KeyBindings.StopHotkey,
                _config.KeyBindings.PrevSongHotkey,
                _config.KeyBindings.NextSongHotkey,
                _config.KeyBindings.ToggleHudHotkey,
                _config.KeyBindings.EscEmergencyStop ? " · ESC 即停" : "",
                _hotkeys.GetEngineStatusSummary());

            if (_hudWindow != null)
            {
                _hudWindow.UpdateHotkeyHint(
                    _config.KeyBindings.PlayPauseHotkey,
                    _config.KeyBindings.StopHotkey,
                    _config.KeyBindings.PrevSongHotkey,
                    _config.KeyBindings.NextSongHotkey,
                    _config.KeyBindings.ToggleHudHotkey);
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "score";
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name);
            for (int i = 0; i < invalid.Length; i++) sb.Replace(invalid[i], '_');
            return sb.ToString();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            SaveCurrentSongEdits();
            ConfigStore.Save(_config);
            _engine.Dispose();
            _hotkeys.Dispose();
            if (_hudWindow != null)
            {
                _hudWindow.Close();
            }
        }
    }
}
