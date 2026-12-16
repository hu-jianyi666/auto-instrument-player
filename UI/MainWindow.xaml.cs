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
        private System.Windows.Forms.NotifyIcon _trayIcon;
        private bool _isRealExit = false;
        private bool _trayHintShown = false;
        private ReleaseUpdateInfo _latestUpdateInfo;

        private bool _isLoadingUi = true;
        private bool _isSeekingDeck = false;
        private static SolidColorBrush FreezeDeckBrush(byte r, byte g, byte b)
        {
            SolidColorBrush br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private static readonly SolidColorBrush DeckWhite = FreezeDeckBrush(255, 255, 255);
        private static readonly SolidColorBrush DeckTextMid = FreezeDeckBrush(241, 245, 249);
        private static readonly SolidColorBrush DeckTextHigh = FreezeDeckBrush(251, 191, 36);
        private static readonly SolidColorBrush DeckTextLow = FreezeDeckBrush(56, 189, 248);
        private static readonly SolidColorBrush DeckActiveHighBg = FreezeDeckBrush(217, 119, 6);
        private static readonly SolidColorBrush DeckActiveLowBg = FreezeDeckBrush(2, 132, 199);
        private static readonly SolidColorBrush DeckActiveMidBg = FreezeDeckBrush(5, 150, 105);
        private static readonly SolidColorBrush DeckIdleBg = FreezeDeckBrush(27, 35, 49);
        private static readonly SolidColorBrush DeckIdleBorder = FreezeDeckBrush(46, 60, 82);
        private static readonly SolidColorBrush DeckMouseLBg = FreezeDeckBrush(180, 83, 9);
        private static readonly SolidColorBrush DeckMouseLBorder = FreezeDeckBrush(251, 191, 36);
        private static readonly SolidColorBrush DeckMouseMBg = FreezeDeckBrush(109, 40, 217);
        private static readonly SolidColorBrush DeckMouseMBorder = FreezeDeckBrush(167, 139, 250);
        private static readonly SolidColorBrush DeckMouseRBg = FreezeDeckBrush(3, 105, 161);
        private static readonly SolidColorBrush DeckMouseRBorder = FreezeDeckBrush(56, 189, 248);

        private string _activeFilter = "ALL";
        private readonly List<NotePitch> _studioChordBuffer = new List<NotePitch>();
        private readonly List<string> _studioChordTokens = new List<string>();
        private List<SongEntry> _displayedSongs = new List<SongEntry>();
        private bool _manualPreviewLeft = false;
        private bool _manualPreviewMiddle = false;
        private bool _manualPreviewRight = false;

        private readonly Border[] _deckKeyBorders = new Border[8];
        private readonly TextBlock[] _deckNoteLabels = new TextBlock[8];
        private readonly TextBlock[] _deckKeyLabels = new TextBlock[8];
        private TextBox[] _keyBindingBoxes;
        private int _draggingCurveNodeIdx = -1;
        private System.Windows.Shapes.Line _curvePlayheadLine;
        private double _lastCurveProgress = -1.0;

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
            _engine.FocusAutoPaused += Engine_FocusAutoPaused;

            _hotkeys.PlayPausePressed += Hotkey_PlayPause;
            _hotkeys.StopPressed += Hotkey_Stop;
            _hotkeys.PrevSongPressed += Hotkey_PrevSong;
            _hotkeys.NextSongPressed += Hotkey_NextSong;
            _hotkeys.ToggleHudPressed += Hotkey_ToggleHud;
            _hotkeys.SpeedDownPressed += Hotkey_SpeedDown;
            _hotkeys.SpeedUpPressed += Hotkey_SpeedUp;
            _hotkeys.EscPressed += Hotkey_EscEmergencyStop;
            ApplyHotkeysToManager();
            _hotkeys.Install();

            InitializeSystemTray();
            App.WakeRequested += App_WakeRequested;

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

            if (Application.Current != null)
            {
                Application.Current.SessionEnding += delegate
                {
                    try
                    {
                        _isRealExit = true;
                        _engine.Stop();
                        SaveCurrentSongEdits();
                        ConfigStore.Save(_config);
                        DisposeSystemTray();
                    }
                    catch { }
                };
            }

            if (_config.Settings.AutoCheckUpdates)
            {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    System.Threading.Thread.Sleep(1500);
                    CheckUpdatesInternal(false);
                });
            }
        }

        private void App_WakeRequested()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                RestoreFromTray();
            }));
        }

        private void InitializeSystemTray()
        {
            try
            {
                _trayIcon = new System.Windows.Forms.NotifyIcon();
                _trayIcon.Text = "韵律笛手 v" + UpdateChecker.CurrentVersion + " (游戏内 F9 播/停 · F6 悬浮条)";
                try
                {
                    System.Windows.Resources.StreamResourceInfo sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app-icon.ico"));
                    if (sri != null && sri.Stream != null)
                    {
                        _trayIcon.Icon = new System.Drawing.Icon(sri.Stream);
                    }
                    else
                    {
                        _trayIcon.Icon = System.Drawing.SystemIcons.Application;
                    }
                }
                catch
                {
                    _trayIcon.Icon = System.Drawing.SystemIcons.Application;
                }

                System.Windows.Forms.ContextMenuStrip menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("打开主界面", null, delegate { Dispatcher.BeginInvoke(new Action(RestoreFromTray)); });
                menu.Items.Add("显示 / 隐藏悬浮条", null, delegate { Hotkey_ToggleHud(); });
                menu.Items.Add("解除悬浮条鼠标穿透", null, delegate { Dispatcher.BeginInvoke(new Action(UnlockHudClickThrough)); });
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("开始 / 暂停演奏", null, delegate { Hotkey_PlayPause(); });
                menu.Items.Add("停止演奏", null, delegate { Hotkey_Stop(); });
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("检查 GitHub 更新", null, delegate { Dispatcher.BeginInvoke(new Action(delegate { CheckUpdatesInternal(true); })); });
                menu.Items.Add("完全退出韵律笛手", null, delegate { Dispatcher.BeginInvoke(new Action(ExitApplicationCompletely)); });

                _trayIcon.ContextMenuStrip = menu;
                _trayIcon.DoubleClick += delegate { Dispatcher.BeginInvoke(new Action(RestoreFromTray)); };
                _trayIcon.Visible = true;
            }
            catch { }
        }

        private void DisposeSystemTray()
        {
            if (_trayIcon != null)
            {
                try
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
                catch { }
                _trayIcon = null;
            }
        }

        private void RestoreFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Topmost = true;
            Topmost = _config != null && _config.Settings.AlwaysOnTop;
            Focus();
        }

        private void ExitApplicationCompletely()
        {
            _isRealExit = true;
            Close();
        }

        private void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_latestUpdateInfo != null && _latestUpdateInfo.HasUpdate)
            {
                ShowUpdatePrompt(_latestUpdateInfo);
                return;
            }
            BtnCheckUpdate.Content = "检查中...";
            BtnCheckUpdate.IsEnabled = false;
            CheckUpdatesInternal(true);
        }

        private void CheckUpdatesInternal(bool userInitiated)
        {
            UpdateChecker.CheckForUpdatesAsync(delegate (ReleaseUpdateInfo info)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    BtnCheckUpdate.IsEnabled = true;

                    if (info == null || !string.IsNullOrEmpty(info.ErrorMessage))
                    {
                        BtnCheckUpdate.Content = "☁ v" + UpdateChecker.CurrentVersion;
                        if (userInitiated)
                        {
                            MessageBox.Show(
                                "无法连接到 GitHub 检查更新，请检查网络或代理设置后重试。\n\n你也可以手动打开：\n" + UpdateChecker.ReleasesPageUrl,
                                "检查更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                        return;
                    }

                    _latestUpdateInfo = info;
                    if (info.HasUpdate)
                    {
                        BtnCheckUpdate.Content = "⬇ 新版 v" + info.LatestVersion;
                        BtnCheckUpdate.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
                        BtnCheckUpdate.BorderBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                        BtnCheckUpdate.Foreground = new SolidColorBrush(Colors.White);
                        BtnCheckUpdate.ToolTip = "检测到 GitHub 新版本 v" + info.LatestVersion + "，点击查看更新说明并下载";
                        TxtPlaybackBanner.Text = "✨ 发现新版本 v" + info.LatestVersion + "，点击右上角「⬇ 新版」即可前往下载";
                        if (userInitiated)
                        {
                            ShowUpdatePrompt(info);
                        }
                    }
                    else
                    {
                        BtnCheckUpdate.Content = "☁ v" + UpdateChecker.CurrentVersion;
                        if (userInitiated)
                        {
                            MessageBox.Show(
                                string.Format("当前已是最新版本 v{0}，无需更新！", UpdateChecker.CurrentVersion),
                                "已是最新", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                    }
                }));
            });
        }

        private void ShowUpdatePrompt(ReleaseUpdateInfo info)
        {
            string notesPreview = info.ReleaseNotes ?? "";
            if (notesPreview.Length > 360) notesPreview = notesPreview.Substring(0, 360) + "...";
            string msg = string.Format(
                "检测到 GitHub 新版本：v{0}（当前版本 v{1}）\n\n更新摘要：\n{2}\n\n是否立即打开浏览器下载新版？\n（你的自建/导入曲谱保存在系统 AppData，更新后自动保留不会丢失）",
                info.LatestVersion, UpdateChecker.CurrentVersion, notesPreview);

            if (MessageBox.Show(msg, "发现新版本 v" + info.LatestVersion, MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                try
                {
                    string targetUrl = !string.IsNullOrEmpty(info.DirectExeUrl) ? info.DirectExeUrl : info.ReleaseUrl;
                    System.Diagnostics.Process.Start(targetUrl);
                }
                catch { }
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

            ComboBox[] combos = new ComboBox[] { CmbPlayPauseHotkey, CmbStopHotkey, CmbPrevHotkey, CmbNextHotkey, CmbToggleHudHotkey, CmbSpeedDownHotkey, CmbSpeedUpHotkey };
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
            SolidColorBrush octaveBrush = DeckTextMid;
            if (left)
            {
                labels = highNotes;
                octaveBrush = DeckTextHigh;
            }
            else if (right)
            {
                labels = lowNotes;
                octaveBrush = DeckTextLow;
            }

            string sharpPrefix = middle ? "#" : "";
            SolidColorBrush activeKeyBg = left ? DeckActiveHighBg : (right ? DeckActiveLowBg : DeckActiveMidBg);

            for (int i = 0; i < 8; i++)
            {
                bool isActive = (activeSlots != null && activeSlots.Contains(i));
                _deckNoteLabels[i].Text = sharpPrefix + labels[i];
                _deckNoteLabels[i].Foreground = isActive ? DeckWhite : octaveBrush;

                string keyLabel = (_config != null && _config.KeyBindings != null && i < _config.KeyBindings.NoteKeys.Length)
                    ? _config.KeyBindings.NoteKeys[i]
                    : "";
                _deckKeyLabels[i].Text = keyLabel;

                if (isActive)
                {
                    _deckKeyBorders[i].Background = activeKeyBg;
                    _deckKeyBorders[i].BorderBrush = DeckWhite;
                }
                else
                {
                    _deckKeyBorders[i].Background = DeckIdleBg;
                    _deckKeyBorders[i].BorderBrush = DeckIdleBorder;
                }
            }

            CardMouseLeft.Background = left ? DeckMouseLBg : DeckIdleBg;
            CardMouseLeft.BorderBrush = left ? DeckMouseLBorder : DeckIdleBorder;

            CardMouseMiddle.Background = middle ? DeckMouseMBg : DeckIdleBg;
            CardMouseMiddle.BorderBrush = middle ? DeckMouseMBorder : DeckIdleBorder;

            CardMouseRight.Background = right ? DeckMouseRBg : DeckIdleBg;
            CardMouseRight.BorderBrush = right ? DeckMouseRBorder : DeckIdleBorder;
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
                if (CmbSpeedMode != null)
                {
                    CmbSpeedMode.SelectedIndex = Math.Max(0, Math.Min(2, s.SpeedMode));
                }
                if (CurveEditorBorder != null)
                {
                    CurveEditorBorder.Visibility = (s.SpeedMode == (int)SpeedControlMode.Curve) ? Visibility.Visible : Visibility.Collapsed;
                }
                UpdateCurveToggleButtonVisual();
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
                CmbSpeedDownHotkey.SelectedItem = k.SpeedDownHotkey;
                CmbSpeedUpHotkey.SelectedItem = k.SpeedUpHotkey;
                ChkEscStop.IsChecked = k.EscEmergencyStop;
                ChkAutoPauseFocus.IsChecked = s.AutoPauseOnFocusChange;
                ChkMinimizeToTray.IsChecked = s.MinimizeToTrayOnClose;
                ChkAutoCheckUpdate.IsChecked = s.AutoCheckUpdates;
                ChkLightweightHotkeys.IsChecked = s.LightweightHotkeyMode;
                SldHudOpacity.Value = Math.Max(0.40, Math.Min(1.0, s.HudOpacity));
                TxtHudOpacityLabel.Text = string.Format("悬浮条透明度 {0}%", (int)Math.Round(SldHudOpacity.Value * 100));
                ChkHudClickThrough.IsChecked = s.HudClickThrough;
                UpdateTopUnlockButtonVisibility();
                BtnCheckUpdate.Content = "☁ v" + UpdateChecker.CurrentVersion;

                for (int i = 0; i < 8; i++)
                {
                    _keyBindingBoxes[i].Text = k.NoteKeys[i];
                }

                CmbMouseMode.SelectedIndex = Math.Max(0, Math.Min(1, s.MouseMode));
                CmbHighOneMode.SelectedIndex = Math.Max(0, Math.Min(2, s.HighOneMode));
                CmbPressStyle.SelectedIndex = Math.Max(0, Math.Min(1, s.PressStyle));
                ChkKeepMouseHeld.IsChecked = s.KeepMouseModifierHeld;
                ChkMidiKeepChords.IsChecked = s.MidiImportKeepChords;
                ChkHumanizePlayback.IsChecked = s.HumanizePlayback;

                SelectInstrumentByTag(s.PreviewInstrument);

                TxtModifierLeadMs.Text = s.ModifierLeadMs.ToString();
                TxtModifierTailMs.Text = s.ModifierTailMs.ToString();
                TxtMinGapMs.Text = s.MinReleaseGapMs.ToString();
                TxtSustainRatio.Text = s.SustainRatio.ToString("0.00", CultureInfo.InvariantCulture);
                TxtTapHoldMs.Text = s.TapHoldMs.ToString();
                TxtCountdownMs.Text = s.CountdownMs.ToString();
                TxtChordRollMs.Text = s.ChordRollMs.ToString();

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
                if (TxtDragDropHint != null)
                {
                    TxtDragDropHint.Text = "📋 管理员模式：复制文件后 Ctrl+V 或点下方导入";
                    TxtDragDropHint.ToolTip = "Windows 系统安全机制禁止普通资源管理器向管理员窗口拖拽文件；你可以直接选中曲谱文件 Ctrl+C，再切回本窗口按 Ctrl+V 一键导入，或点击下方「批量导入曲谱」";
                }
            }
            else
            {
                BtnAdminStatus.Content = "⚠ 普通权限 · 以管理员重启";
                BtnAdminStatus.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
                BtnAdminStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                BtnAdminStatus.ToolTip = "若游戏以管理员身份运行，普通权限可能无法发送键鼠信号；点击此按钮一键提权重启";
                if (TxtDragDropHint != null)
                {
                    TxtDragDropHint.Text = "📥 支持拖入 / Ctrl+V 粘贴文件 · 右键新建文件夹";
                    TxtDragDropHint.ToolTip = "支持直接拖入 .txt/.json/.mid 曲谱，或复制文件后按 Ctrl+V 批量导入";
                }
            }
        }

        private void BtnAdminStatus_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentSongEdits();
            ConfigStore.Save(_config);
            App.ReleaseSingleInstanceLock();
            DisposeSystemTray();
            if (Win32Input.RestartAsAdministrator())
            {
                _isRealExit = true;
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
                if (_activeFilter == "FAV" && !song.IsFavorite) continue;
                if (_activeFilter == "CUSTOM" && song.Id != null && song.Id.StartsWith("preset-")) continue;
                if (_activeFilter != null && _activeFilter.StartsWith("FOLDER:"))
                {
                    string targetFolder = _activeFilter.Substring(7);
                    if (!string.Equals(song.Folder ?? "", targetFolder, StringComparison.Ordinal)) continue;
                }

                if (string.IsNullOrEmpty(query) ||
                    (song.Name != null && song.Name.ToLowerInvariant().Contains(query)) ||
                    (song.Category != null && song.Category.ToLowerInvariant().Contains(query)) ||
                    (song.Folder != null && song.Folder.ToLowerInvariant().Contains(query)))
                {
                    filtered.Add(song);
                }
            }

            // Sort favorites first when viewing ALL
            if (_activeFilter == "ALL")
            {
                List<SongEntry> favs = new List<SongEntry>();
                List<SongEntry> rest = new List<SongEntry>();
                for (int i = 0; i < filtered.Count; i++)
                {
                    if (filtered[i].IsFavorite) favs.Add(filtered[i]);
                    else rest.Add(filtered[i]);
                }
                filtered.Clear();
                filtered.AddRange(favs);
                filtered.AddRange(rest);
            }

            _displayedSongs = filtered;

            _isLoadingUi = true;
            try
            {
                LstSongs.ItemsSource = null;
                LstSongs.ItemsSource = _displayedSongs;
                TxtSongCount.Text = string.Format("{0} 首", _displayedSongs.Count);

                SongEntry toSelect = null;
                if (!string.IsNullOrEmpty(selectSongId))
                {
                    for (int i = 0; i < _displayedSongs.Count; i++)
                    {
                        if (_displayedSongs[i].Id == selectSongId) { toSelect = _displayedSongs[i]; break; }
                    }
                }
                if (toSelect == null && _displayedSongs.Count > 0) toSelect = _displayedSongs[0];
                LstSongs.SelectedItem = toSelect;
                LoadSongIntoEditor(toSelect);
                SyncHudSongSelection();
                RefreshFolderChips();
                RefreshStudioFolderCombo();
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
                _hudWindow.SyncSongs(_displayedSongs, _selectedSong != null ? _selectedSong.Id : "");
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

                song.SpeedCurve = SpeedCurveHelper.NormalizeCurve(song.SpeedCurve);
                int songMode = Math.Max(0, Math.Min(2, song.SpeedMode));
                _config.Settings.SpeedMode = songMode;
                _config.Settings.ActiveSpeedCurve = song.SpeedCurve;
                if (CmbSpeedMode != null)
                {
                    CmbSpeedMode.SelectedIndex = songMode;
                }
                if (CurveEditorBorder != null)
                {
                    CurveEditorBorder.Visibility = (songMode == (int)SpeedControlMode.Curve) ? Visibility.Visible : Visibility.Collapsed;
                }
                UpdateCurveToggleButtonVisual();
                ReparseEditorScore();
                RenderSpeedCurveCanvas();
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

            PlaybackSettings curSettings = _config != null ? _config.Settings : null;
            double totalSeconds = PlaybackEngine.EstimateTotalSeconds(_parsedScore, curSettings);
            int noteEvents = 0;
            int chordEvents = 0;
            for (int i = 0; i < _parsedScore.Events.Count; i++)
            {
                if (!_parsedScore.Events[i].IsRest)
                {
                    noteEvents++;
                    if (_parsedScore.Events[i].Notes.Count > 1) chordEvents++;
                }
            }

            int modeVal = curSettings != null ? curSettings.SpeedMode : (int)SpeedControlMode.Constant;
            string modeTag = (modeVal == (int)SpeedControlMode.Curve) ? "曲线变速" :
                             (modeVal == (int)SpeedControlMode.SectionBpm) ? "分段@bpm" : "匀速";
            string chordPart = chordEvents > 0 ? string.Format(" (含 {0} 处和音)", chordEvents) : "";
            TxtParseSummary.Text = string.Format(
                "已解析 {0} 个音符{1} · 共 {2:0.#} 拍 · 预计时长 {3:0.0} 秒 · {4} (基准 BPM: {5})",
                noteEvents, chordPart, _parsedScore.TotalBeats, totalSeconds, modeTag, _parsedScore.Bpm);

            if (_parsedScore.Warnings.Count > 0)
            {
                TxtParseWarnings.Text = string.Format("提示({0}): {1}", _parsedScore.Warnings.Count, _parsedScore.Warnings[0]);
            }
            else if (_parsedScore.HasSectionTempoChanges && modeVal != (int)SpeedControlMode.SectionBpm)
            {
                TxtParseWarnings.Text = "检测到谱内 @bpm/@speed 变速指令，切到「分段@bpm」模式即可分段生效";
            }
            else
            {
                TxtParseWarnings.Text = "";
            }

            UpdateCurveInfoText();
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
            // If user selected an excerpt inside the score editor, audition ONLY the selected bars!
            if (TxtScoreEditor != null && TxtScoreEditor.SelectionLength > 0)
            {
                string sel = (TxtScoreEditor.SelectedText ?? "").Trim();
                int bpm = 80;
                int.TryParse((TxtBpm.Text ?? "").Trim(), out bpm);
                if (bpm < 20 || bpm > 360) bpm = 80;
                ParsedScore excerpt = ScoreParser.Parse(sel, bpm);
                int noteCnt = 0;
                for (int i = 0; i < excerpt.Events.Count; i++) { if (!excerpt.Events[i].IsRest) noteCnt++; }
                if (noteCnt > 0)
                {
                    string title = ((_selectedSong != null) ? _selectedSong.Name : "当前曲谱") + " [选段]";
                    _engine.StartOrTogglePause(title, excerpt, _config.KeyBindings, _config.Settings, PlaybackMode.AudioPreview, 0);
                    TxtPlaybackBanner.Text = string.Format("♪ 局部试听选中段落（共 {0} 音符，取消选中即试听整首）", noteCnt);
                    TxtPlaybackBanner.Foreground = DeckTextLow;
                    return;
                }
            }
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

        private void Hotkey_SpeedDown()
        {
            Dispatcher.BeginInvoke(new Action(delegate { AdjustSpeedByDelta(-0.05); }));
        }

        private void Hotkey_SpeedUp()
        {
            Dispatcher.BeginInvoke(new Action(delegate { AdjustSpeedByDelta(0.05); }));
        }

        private void AdjustSpeedByDelta(double delta)
        {
            if (_config == null) return;
            double next = Math.Round(Math.Max(0.5, Math.Min(2.0, _config.Settings.SpeedMultiplier + delta)), 2);
            _isLoadingUi = true;
            SldSpeed.Value = next;
            _config.Settings.SpeedMultiplier = next;
            TxtSpeedLabel.Text = string.Format(CultureInfo.InvariantCulture, "倍速 {0:0.00}x", next);
            _isLoadingUi = false;
            ReparseEditorScore();
            if (CurveEditorBorder != null && CurveEditorBorder.Visibility == Visibility.Visible)
            {
                RenderSpeedCurveCanvas();
            }
            ConfigStore.Save(_config);
            TxtPlaybackBanner.Text = string.Format(CultureInfo.InvariantCulture, "⚡ 实时倍速已调至 {0:0.00}x", next);
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        }

        private void Engine_FocusAutoPaused(string message)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                TxtPlaybackBanner.Text = "🛡 " + message;
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            }));
        }

        private void UpdateTopUnlockButtonVisibility()
        {
            if (BtnUnlockHudTop != null && _config != null)
            {
                BtnUnlockHudTop.Visibility = _config.Settings.HudClickThrough ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void BtnUnlockHudTop_Click(object sender, RoutedEventArgs e)
        {
            UnlockHudClickThrough();
        }

        private void UnlockHudClickThrough()
        {
            if (_config == null) return;
            _isLoadingUi = true;
            _config.Settings.HudClickThrough = false;
            ChkHudClickThrough.IsChecked = false;
            _isLoadingUi = false;
            UpdateTopUnlockButtonVisibility();
            if (_hudWindow != null) _hudWindow.SetClickThrough(false);
            ConfigStore.Save(_config);
            TxtPlaybackBanner.Text = "✓ 已解除悬浮条鼠标穿透锁定（悬浮条已恢复可点击、可拖动、可关闭）";
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private void SwitchSongByOffset(int delta)
        {
            List<SongEntry> activeList = (_displayedSongs != null && _displayedSongs.Count > 0) ? _displayedSongs : _config.Songs;
            if (activeList == null || activeList.Count == 0) return;

            SaveCurrentSongEdits();
            _engine.Stop();
            int curIdx = 0;
            for (int i = 0; i < activeList.Count; i++)
            {
                if (_selectedSong != null && activeList[i].Id == _selectedSong.Id)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + delta + activeList.Count) % activeList.Count;
            SongEntry nextSong = activeList[nextIdx];
            RefreshSongList(nextSong.Id);
            ConfigStore.Save(_config);

            TxtPlaybackBanner.Text = string.Format(
                "✓ 已切换曲谱 [{0}/{1}]：{2} (按 {3} 开始演奏)",
                nextIdx + 1, activeList.Count, nextSong.Name, _config.KeyBindings.PlayPauseHotkey);
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));

            if (_hudWindow != null && _hudWindow.IsVisible)
            {
                _hudWindow.SyncSongs(activeList, nextSong.Id);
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
                if (!_isSeekingDeck)
                {
                    SldDeckSeek.Value = snap.ProgressRatio;
                }
                TxtDeckCurrentNote.Text = "当前: " + (string.IsNullOrEmpty(snap.CurrentNoteDisplay) ? "-" : snap.CurrentNoteDisplay);
                if (!string.IsNullOrEmpty(snap.CurrentLyric))
                {
                    TxtDeckUpcoming.Text = "♪ " + snap.CurrentLyric + (string.IsNullOrEmpty(snap.UpcomingNotesDisplay) ? "" : "   |   下接: " + snap.UpcomingNotesDisplay);
                }
                else
                {
                    TxtDeckUpcoming.Text = string.IsNullOrEmpty(snap.UpcomingNotesDisplay) ? "" : "下接: " + snap.UpcomingNotesDisplay;
                }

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
                UpdateSpeedCurvePlayhead(snap.State == PlaybackState.Stopped ? -1.0 : snap.ProgressRatio);
            }));
        }

        // ==================== QUICK NOTE COMPOSER ====================

        private static string BuildTokenWithSharp(string rawTag, bool sharpOn)
        {
            if (string.IsNullOrEmpty(rawTag) || rawTag == "0") return "0";
            if (!sharpOn || rawTag.StartsWith("++")) return rawTag;

            // Insert '#' right before the final digit: "+1" -> "+#1", "-5" -> "-#5", "4" -> "#4"
            int lastIdx = rawTag.Length - 1;
            return rawTag.Substring(0, lastIdx) + "#" + rawTag.Substring(lastIdx);
        }

        private static string GetBeatSuffixByIndex(int selectedIndex)
        {
            if (selectedIndex == 0) return "//";
            if (selectedIndex == 1) return "/";
            if (selectedIndex == 3) return "=";
            if (selectedIndex == 4) return "-";
            return "";
        }

        private static void DeletePreviousTokenAtCaret(TextBox box)
        {
            if (box == null) return;
            string txt = box.Text ?? "";
            int caret = Math.Min(box.CaretIndex, txt.Length);
            if (caret <= 0) return;

            int end = caret;
            while (end > 0 && (txt[end - 1] == ' ' || txt[end - 1] == '\t')) end--;
            if (end <= 0)
            {
                box.Text = txt.Remove(0, caret);
                box.CaretIndex = 0;
                box.Focus();
                return;
            }

            int start = end;
            while (start > 0 && !char.IsWhiteSpace(txt[start - 1])) start--;
            box.Text = txt.Remove(start, caret - start);
            box.CaretIndex = start;
            box.Focus();
        }

        private void BtnQuickNote_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string rawTag = btn.Tag.ToString();

            string token = BuildTokenWithSharp(rawTag, ChkInsertSharp.IsChecked == true);
            if (token != "0")
            {
                NotePitch previewPitch;
                string warn;
                if (ScoreParser.TryParseSingleNotePitch(token, out previewPitch, out warn))
                {
                    _engine.PlaySinglePreviewNote(previewPitch, _config.Settings.PreviewInstrument);
                }
            }

            bool insideChord = IsCaretInsideChord(TxtScoreEditor.Text ?? "", TxtScoreEditor.CaretIndex);
            string beatSuffix = insideChord ? "" : GetBeatSuffixByIndex(CmbInsertBeat.SelectedIndex);
            InsertTextAtCaret(token + beatSuffix + " ");
        }

        private static void ReplaceTextPreservingUndo(TextBox box, string newText)
        {
            if (box == null) return;
            box.Focus();
            box.SelectAll();
            box.SelectedText = newText ?? "";
            box.SelectionLength = 0;
            box.CaretIndex = 0;
        }

        private void BtnQuickAutoConvert_Click(object sender, RoutedEventArgs e)
        {
            string raw = TxtScoreEditor.Text ?? "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                MessageBox.Show("曲谱编辑区为空，请先粘贴或录入原始曲谱后再点击自动转格式。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int bpm = 88;
            int.TryParse((TxtBpm.Text ?? "").Trim(), out bpm);
            if (bpm < 20 || bpm > 360) bpm = 88;

            ScoreConversionResult conv = ScoreConverter.AutoConvert(raw, "AUTO", bpm);
            if (string.IsNullOrWhiteSpace(conv.ConvertedText))
            {
                MessageBox.Show("未能从当前文本中识别出有效音符，请检查内容是否为简谱、21键字母谱或音名谱。", "转换提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ReplaceTextPreservingUndo(TxtScoreEditor, conv.ConvertedText);
            SaveCurrentSongEdits();
            ReparseEditorScore();
            ConfigStore.Save(_config);

            TxtPlaybackBanner.Text = "⚡ 已自动转格式（支持 Ctrl+Z 撤销）：" + conv.Summary;
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private static bool IsCaretInsideChord(string text, int caret)
        {
            if (string.IsNullOrEmpty(text) || caret <= 0) return false;
            int pos = Math.Min(caret, text.Length) - 1;
            while (pos >= 0)
            {
                char c = text[pos];
                if (c == '(' || c == '（') return true;
                if (c == ')' || c == '）' || c == '\n' || c == '\r') return false;
                pos--;
            }
            return false;
        }

        private void BtnQuickSymbol_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string tag = btn.Tag.ToString();
            if (tag == "BRACKET")
            {
                if (TxtScoreEditor.SelectionLength > 0)
                {
                    int start = TxtScoreEditor.SelectionStart;
                    string sel = (TxtScoreEditor.SelectedText ?? "").Trim();
                    string wrapped = "[" + sel + "] ";
                    TxtScoreEditor.Text = TxtScoreEditor.Text.Remove(start, TxtScoreEditor.SelectionLength).Insert(start, wrapped);
                    TxtScoreEditor.CaretIndex = start + wrapped.Length;
                    TxtScoreEditor.Focus();
                }
                else
                {
                    int caret = TxtScoreEditor.CaretIndex;
                    TxtScoreEditor.Text = TxtScoreEditor.Text.Insert(caret, "[ ] ");
                    TxtScoreEditor.CaretIndex = caret + 1;
                    TxtScoreEditor.Focus();
                }
            }
            else if (tag == "CHORD")
            {
                if (TxtScoreEditor.SelectionLength > 0)
                {
                    int start = TxtScoreEditor.SelectionStart;
                    string sel = (TxtScoreEditor.SelectedText ?? "").Trim();
                    sel = sel.Trim('(', ')', '（', '）').Trim();

                    List<string> chordTokens = ScoreParser.TokenizeChordNotes(sel);
                    List<NotePitch> previewNotes = new List<NotePitch>();
                    for (int i = 0; i < chordTokens.Count; i++)
                    {
                        NotePitch np;
                        string w;
                        if (ScoreParser.TryParseSingleNotePitch(chordTokens[i], out np, out w) && !np.IsRest)
                        {
                            previewNotes.Add(np);
                        }
                    }

                    string normalizedInner = chordTokens.Count > 0 ? string.Join(" ", chordTokens.ToArray()) : sel;
                    string wrapped = "(" + normalizedInner + ") ";
                    TxtScoreEditor.Text = TxtScoreEditor.Text.Remove(start, TxtScoreEditor.SelectionLength).Insert(start, wrapped);
                    TxtScoreEditor.CaretIndex = start + wrapped.Length - 1;
                    TxtScoreEditor.Focus();

                    if (previewNotes.Count > 0 && _config != null)
                    {
                        _engine.PlayChordPreviewNotes(previewNotes, _config.Settings.PreviewInstrument);
                        TxtPlaybackBanner.Text = string.Format("✓ 已生成和音 ({0}) 并实时试听（括号后可加 / 或 - 调整拍长）", normalizedInner);
                        TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    }
                }
                else
                {
                    int caret = TxtScoreEditor.CaretIndex;
                    TxtScoreEditor.Text = TxtScoreEditor.Text.Insert(caret, "( ) ");
                    TxtScoreEditor.CaretIndex = caret + 1;
                    TxtScoreEditor.Focus();
                }
            }
            else if (tag == "BPM_CHANGE")
            {
                int curBpm = 100;
                if (TxtBpm != null) int.TryParse(TxtBpm.Text.Trim(), out curBpm);
                if (curBpm < 20 || curBpm > 360) curBpm = 100;
                int suggested = Math.Min(360, curBpm + 20);
                string input = ShowDarkInputDialog(
                    "插入分段变速指令 (@bpm)",
                    "请输入从光标处开始的新段落 BPM（范围 20-360，例如越往后越快可逐段加高）：",
                    suggested.ToString());
                if (string.IsNullOrWhiteSpace(input)) return;
                int newBpm;
                if (!int.TryParse(input.Trim(), out newBpm) || newBpm < 20 || newBpm > 360)
                {
                    MessageBox.Show("请输入 20 到 360 之间的整数 BPM。", "格式提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string insertBlock = "\r\n@bpm " + newBpm.ToString() + "\r\n";
                InsertTextAtCaret(insertBlock);

                if (_config != null)
                {
                    _config.Settings.SpeedMode = (int)SpeedControlMode.SectionBpm;
                    if (_selectedSong != null) _selectedSong.SpeedMode = (int)SpeedControlMode.SectionBpm;
                    _isLoadingUi = true;
                    if (CmbSpeedMode != null) CmbSpeedMode.SelectedIndex = (int)SpeedControlMode.SectionBpm;
                    if (CurveEditorBorder != null) CurveEditorBorder.Visibility = Visibility.Collapsed;
                    _isLoadingUi = false;
                    UpdateCurveToggleButtonVisual();
                }

                SaveCurrentSongEdits();
                ReparseEditorScore();
                if (_config != null) ConfigStore.Save(_config);

                TxtPlaybackBanner.Text = string.Format("✓ 已插入分段变速 @bpm {0} 并自动切换为「分段@bpm」模式", newBpm);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            }
            else if (tag == "BACKSPACE")
            {
                DeletePreviousTokenAtCaret(TxtScoreEditor);
            }
            else
            {
                InsertTextAtCaret(tag + " ");
            }
        }

        private void BtnTranspose_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            int delta;
            if (!int.TryParse(btn.Tag.ToString(), out delta) || delta == 0) return;

            string original = TxtScoreEditor.Text ?? "";
            if (string.IsNullOrWhiteSpace(original)) return;

            string transposed = ScoreParser.TransposeScoreText(original, delta);
            ReplaceTextPreservingUndo(TxtScoreEditor, transposed);
            SaveCurrentSongEdits();
            ReparseEditorScore();
            ConfigStore.Save(_config);

            string label = (delta == -12) ? "整体降 1 个八度" :
                           (delta == 12) ? "整体升 1 个八度" :
                           (delta > 0 ? string.Format("升 {0} 半音", delta) : string.Format("降 {0} 半音", -delta));
            TxtPlaybackBanner.Text = "✓ 已完成移调：" + label + "（支持 Ctrl+Z 撤销，可点「♪ 笛声试听」检查）";
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private void SldDeckSeek_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            _isSeekingDeck = true;
        }

        private void SldDeckSeek_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            _isSeekingDeck = false;
            PerformSeekByRatio(SldDeckSeek.Value);
        }

        private void PerformSeekByRatio(double ratio)
        {
            SaveCurrentSongEdits();
            ReparseEditorScore();
            if (_parsedScore == null || _parsedScore.Events.Count == 0) return;
            string title = (_selectedSong != null) ? _selectedSong.Name : "当前曲谱";
            _engine.SeekToRatio(title, _parsedScore, _config.KeyBindings, _config.Settings, ratio);
        }

        private void BtnFilter_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            _activeFilter = btn.Tag.ToString();
            UpdateMainFilterPillStyles();
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
        }

        private void UpdateMainFilterPillStyles()
        {
            Style primary = (Style)FindResource("PrimaryButtonStyle");
            Style normal = (Style)FindResource("ModernButtonStyle");
            BtnFilterAll.Style = (_activeFilter == "ALL") ? primary : normal;
            BtnFilterFav.Style = (_activeFilter == "FAV") ? primary : normal;
            BtnFilterCustom.Style = (_activeFilter == "CUSTOM") ? primary : normal;
        }

        // ==================== CUSTOM FOLDERS & RIGHT-CLICK MENU ====================

        private void RefreshFolderChips()
        {
            if (FolderChipsPanel == null || _config == null) return;
            FolderChipsPanel.Children.Clear();

            if (_config.Folders == null || _config.Folders.Count == 0)
            {
                FolderChipsPanel.Visibility = Visibility.Collapsed;
                return;
            }

            FolderChipsPanel.Visibility = Visibility.Visible;
            Style primary = (Style)FindResource("PrimaryButtonStyle");
            Style normal = (Style)FindResource("ModernButtonStyle");

            for (int i = 0; i < _config.Folders.Count; i++)
            {
                string folderName = _config.Folders[i];
                int count = 0;
                for (int s = 0; s < _config.Songs.Count; s++)
                {
                    if (string.Equals(_config.Songs[s].Folder ?? "", folderName, StringComparison.Ordinal)) count++;
                }

                Button chip = new Button();
                chip.Content = string.Format("📁 {0} ({1})", folderName, count);
                chip.Tag = folderName;
                chip.FontSize = 10.5;
                chip.Padding = new Thickness(7, 2.5, 7, 2.5);
                chip.Margin = new Thickness(0, 0, 4, 4);
                chip.Style = (_activeFilter == "FOLDER:" + folderName) ? primary : normal;
                chip.ToolTip = "点击只看该文件夹内的曲谱（悬浮条同步）；右键可重命名或删除文件夹";
                chip.Click += delegate (object sObj, RoutedEventArgs ev)
                {
                    string fn = ((Button)sObj).Tag.ToString();
                    _activeFilter = "FOLDER:" + fn;
                    UpdateMainFilterPillStyles();
                    RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
                };

                ContextMenu chipMenu = new ContextMenu();
                MenuItem miRename = new MenuItem();
                miRename.Header = "✏ 重命名文件夹...";
                miRename.Click += delegate { RenameFolderInteractive(folderName); };
                chipMenu.Items.Add(miRename);

                MenuItem miDel = new MenuItem();
                miDel.Header = "🗑 删除文件夹（保留曲谱）";
                miDel.Click += delegate { DeleteFolderInteractive(folderName); };
                chipMenu.Items.Add(miDel);

                chip.ContextMenu = chipMenu;
                FolderChipsPanel.Children.Add(chip);
            }
        }

        private void RefreshStudioFolderCombo()
        {
            if (CmbStudioFolder == null || _config == null) return;
            string prevSel = CmbStudioFolder.SelectedItem as string;
            CmbStudioFolder.Items.Clear();
            CmbStudioFolder.Items.Add("（默认未分类）");
            if (_config.Folders != null)
            {
                for (int i = 0; i < _config.Folders.Count; i++)
                {
                    CmbStudioFolder.Items.Add(_config.Folders[i]);
                }
            }
            if (!string.IsNullOrEmpty(prevSel) && CmbStudioFolder.Items.Contains(prevSel))
            {
                CmbStudioFolder.SelectedItem = prevSel;
            }
            else if (_activeFilter != null && _activeFilter.StartsWith("FOLDER:") && CmbStudioFolder.Items.Contains(_activeFilter.Substring(7)))
            {
                CmbStudioFolder.SelectedItem = _activeFilter.Substring(7);
            }
            else
            {
                CmbStudioFolder.SelectedIndex = 0;
            }
        }

        private void LstSongs_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is ListBoxItem))
            {
                dep = VisualTreeHelper.GetParent(dep);
            }
            ListBoxItem item = dep as ListBoxItem;
            if (item != null)
            {
                item.IsSelected = true;
            }
        }

        private void LibraryContextMenu_Opening(object sender, ContextMenuEventArgs e)
        {
            if (_config == null || MenuMoveToFolder == null) return;

            MenuMoveToFolder.Items.Clear();
            bool hasSong = (_selectedSong != null);
            MenuMoveToFolder.IsEnabled = hasSong;
            if (MenuCopyShareCode != null) MenuCopyShareCode.IsEnabled = hasSong;
            MenuToggleFav.IsEnabled = hasSong;
            MenuDeleteSong.IsEnabled = hasSong;

            if (hasSong)
            {
                MenuToggleFav.Header = _selectedSong.IsFavorite ? "☆ 取消收藏" : "⭐ 收藏置顶";

                if (_config.Folders != null)
                {
                    for (int i = 0; i < _config.Folders.Count; i++)
                    {
                        string folderName = _config.Folders[i];
                        MenuItem item = new MenuItem();
                        bool isCur = string.Equals(_selectedSong.Folder ?? "", folderName, StringComparison.Ordinal);
                        item.Header = (isCur ? "✓ 📁 " : "📁 ") + folderName;
                        item.Click += delegate { AssignSongToFolder(_selectedSong, folderName); };
                        MenuMoveToFolder.Items.Add(item);
                    }
                }

                if (!string.IsNullOrEmpty(_selectedSong.Folder))
                {
                    MenuItem removeItem = new MenuItem();
                    removeItem.Header = "↩ 移出文件夹（恢复未分类）";
                    removeItem.Click += delegate { AssignSongToFolder(_selectedSong, ""); };
                    MenuMoveToFolder.Items.Add(removeItem);
                }

                MenuItem createAndMove = new MenuItem();
                createAndMove.Header = "➕ 新建文件夹并移入...";
                createAndMove.Click += delegate
                {
                    string name = CreateNewFolderInteractive();
                    if (!string.IsNullOrEmpty(name) && _selectedSong != null)
                    {
                        AssignSongToFolder(_selectedSong, name);
                    }
                };
                MenuMoveToFolder.Items.Add(createAndMove);
            }

            bool inFolderView = (_activeFilter != null && _activeFilter.StartsWith("FOLDER:"));
            MenuRenameFolder.IsEnabled = inFolderView;
            MenuDeleteFolder.IsEnabled = inFolderView;
        }

        private void MenuNewFolder_Click(object sender, RoutedEventArgs e)
        {
            string created = CreateNewFolderInteractive();
            if (!string.IsNullOrEmpty(created))
            {
                RefreshFolderChips();
                RefreshStudioFolderCombo();
                if (CmbStudioFolder != null && CmbStudioFolder.Items.Contains(created))
                {
                    CmbStudioFolder.SelectedItem = created;
                }
                TxtPlaybackBanner.Text = string.Format("✓ 已新建文件夹「{0}」（右键任意曲谱即可移入该文件夹）", created);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            }
        }

        private string CreateNewFolderInteractive()
        {
            string input = ShowDarkInputDialog("新建自定义文件夹", "请输入文件夹名称（例如：古风精选、自制谱、双人合奏）：", "");
            if (string.IsNullOrWhiteSpace(input)) return null;
            string name = input.Trim();
            if (_config.Folders == null) _config.Folders = new List<string>();
            if (_config.Folders.Contains(name))
            {
                MessageBox.Show(string.Format("文件夹「{0}」已经存在。", name), "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return name;
            }
            _config.Folders.Add(name);
            ConfigStore.Save(_config);
            return name;
        }

        private void AssignSongToFolder(SongEntry song, string folderName)
        {
            if (song == null) return;
            song.Folder = folderName ?? "";
            if (!string.IsNullOrEmpty(song.Folder) && !_config.Folders.Contains(song.Folder))
            {
                _config.Folders.Add(song.Folder);
            }
            ConfigStore.Save(_config);
            RefreshSongList(song.Id);

            TxtPlaybackBanner.Text = string.IsNullOrEmpty(song.Folder)
                ? string.Format("已将《{0}》移出文件夹", song.Name)
                : string.Format("✓ 已将《{0}》归入文件夹「{1}」", song.Name, song.Folder);
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private void MenuRenameFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_activeFilter != null && _activeFilter.StartsWith("FOLDER:"))
            {
                RenameFolderInteractive(_activeFilter.Substring(7));
            }
        }

        private void RenameFolderInteractive(string oldName)
        {
            if (string.IsNullOrEmpty(oldName) || _config.Folders == null) return;
            string newName = ShowDarkInputDialog("重命名文件夹", "请输入新的文件夹名称：", oldName);
            if (string.IsNullOrWhiteSpace(newName)) return;
            newName = newName.Trim();
            if (newName == oldName) return;
            if (_config.Folders.Contains(newName))
            {
                MessageBox.Show(string.Format("已存在同名文件夹「{0}」。", newName), "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int idx = _config.Folders.IndexOf(oldName);
            if (idx >= 0) _config.Folders[idx] = newName;
            for (int i = 0; i < _config.Songs.Count; i++)
            {
                if (string.Equals(_config.Songs[i].Folder ?? "", oldName, StringComparison.Ordinal))
                {
                    _config.Songs[i].Folder = newName;
                }
            }
            if (_activeFilter == "FOLDER:" + oldName) _activeFilter = "FOLDER:" + newName;
            ConfigStore.Save(_config);
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
        }

        private void MenuDeleteFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_activeFilter != null && _activeFilter.StartsWith("FOLDER:"))
            {
                DeleteFolderInteractive(_activeFilter.Substring(7));
            }
        }

        private void DeleteFolderInteractive(string folderName)
        {
            if (string.IsNullOrEmpty(folderName) || _config.Folders == null) return;
            MessageBoxResult r = MessageBox.Show(
                string.Format("确定删除文件夹「{0}」吗？\n\n放心：文件夹内的所有曲谱都会完整保留在曲谱库中，不会被删除。", folderName),
                "确认删除文件夹",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;

            _config.Folders.Remove(folderName);
            for (int i = 0; i < _config.Songs.Count; i++)
            {
                if (string.Equals(_config.Songs[i].Folder ?? "", folderName, StringComparison.Ordinal))
                {
                    _config.Songs[i].Folder = "";
                }
            }
            if (_activeFilter == "FOLDER:" + folderName)
            {
                _activeFilter = "ALL";
                UpdateMainFilterPillStyles();
            }
            ConfigStore.Save(_config);
            RefreshSongList(_selectedSong != null ? _selectedSong.Id : "");
        }

        private void MenuCopyShareCode_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSong == null) return;
            SaveCurrentSongEdits();
            string code = ConfigStore.EncodeShareCode(_selectedSong);
            if (string.IsNullOrEmpty(code)) return;
            try
            {
                Clipboard.SetText(code);
                TxtPlaybackBanner.Text = string.Format("🔗 已复制《{0}》分享口令（{1} 字），直接发 QQ/微信群，别人点「📋 口令导入」秒收！", _selectedSong.Name, code.Length);
                TxtPlaybackBanner.Foreground = DeckTextLow;
            }
            catch (Exception ex)
            {
                MessageBox.Show("复制到剪贴板失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void MenuImportShareCode_Click(object sender, RoutedEventArgs e)
        {
            string clip = "";
            try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { }

            SongEntry decoded;
            string err;
            if (!ConfigStore.TryDecodeShareCode(clip, out decoded, out err))
            {
                string manual = ShowDarkInputDialog("口令导入曲谱", "请粘贴群友分享的曲谱口令（包含 #YD1:...#）：", clip);
                if (string.IsNullOrWhiteSpace(manual)) return;
                if (!ConfigStore.TryDecodeShareCode(manual, out decoded, out err))
                {
                    MessageBox.Show("无法识别该曲谱口令：\n" + err, "口令导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            for (int i = 0; i < _config.Songs.Count; i++)
            {
                if (ConfigStore.IsDuplicateSong(_config.Songs[i], decoded))
                {
                    RefreshSongList(_config.Songs[i].Id);
                    TxtPlaybackBanner.Text = string.Format("✓ 曲库中已有《{0}》，已为你定位到该曲目", _config.Songs[i].Name);
                    TxtPlaybackBanner.Foreground = DeckTextLow;
                    return;
                }
            }

            if (!string.IsNullOrEmpty(decoded.Folder) && !_config.Folders.Contains(decoded.Folder))
            {
                _config.Folders.Add(decoded.Folder);
            }
            _config.Songs.Insert(0, decoded);
            bool savedOk = ConfigStore.Save(_config);
            RefreshSongList(decoded.Id);
            if (MainTabControl != null) MainTabControl.SelectedIndex = 0;

            if (savedOk)
            {
                TxtPlaybackBanner.Text = string.Format("✓ 口令导入成功：《{0}》（{1} BPM），已永久保存！", decoded.Name, decoded.Bpm);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            }
            else
            {
                MessageBox.Show("口令已导入但保存到磁盘失败：" + ConfigStore.LastSaveError, "保存警告", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void MenuToggleFav_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSong == null) return;
            _selectedSong.IsFavorite = !_selectedSong.IsFavorite;
            ConfigStore.Save(_config);
            RefreshSongList(_selectedSong.Id);
        }

        private void MenuDeleteSong_Click(object sender, RoutedEventArgs e)
        {
            BtnDeleteSong_Click(sender, e);
        }

        private string ShowDarkInputDialog(string title, string prompt, string defaultValue)
        {
            Window dlg = new Window();
            dlg.Title = title;
            dlg.Width = 400;
            dlg.Height = 185;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dlg.Owner = this;
            dlg.ResizeMode = ResizeMode.NoResize;
            dlg.Background = new SolidColorBrush(Color.FromRgb(14, 20, 31));
            dlg.Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            dlg.ShowInTaskbar = false;

            Grid root = new Grid();
            root.Margin = new Thickness(18, 14, 18, 14);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            TextBlock lbl = new TextBlock();
            lbl.Text = prompt;
            lbl.Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            lbl.FontFamily = new FontFamily("Microsoft YaHei UI");
            lbl.FontSize = 12.5;
            lbl.TextWrapping = TextWrapping.Wrap;
            lbl.Margin = new Thickness(0, 0, 0, 10);
            Grid.SetRow(lbl, 0);
            root.Children.Add(lbl);

            TextBox tb = new TextBox();
            tb.Style = (Style)FindResource("DarkTextBoxStyle");
            tb.Text = defaultValue ?? "";
            tb.FontSize = 13.5;
            tb.Padding = new Thickness(9, 6, 9, 6);
            tb.SelectAll();
            Grid.SetRow(tb, 1);
            root.Children.Add(tb);

            StackPanel btnRow = new StackPanel();
            btnRow.Orientation = Orientation.Horizontal;
            btnRow.HorizontalAlignment = HorizontalAlignment.Right;
            btnRow.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetRow(btnRow, 2);

            Button btnCancel = new Button();
            btnCancel.Content = "取消";
            btnCancel.Style = (Style)FindResource("ModernButtonStyle");
            btnCancel.Padding = new Thickness(14, 5, 14, 5);
            btnCancel.Margin = new Thickness(0, 0, 8, 0);
            btnCancel.IsCancel = true;
            btnRow.Children.Add(btnCancel);

            Button btnOk = new Button();
            btnOk.Content = "确定";
            btnOk.Style = (Style)FindResource("PrimaryButtonStyle");
            btnOk.Padding = new Thickness(18, 5, 18, 5);
            btnOk.IsDefault = true;
            btnOk.Click += delegate { dlg.DialogResult = true; };
            btnRow.Children.Add(btnOk);

            root.Children.Add(btnRow);
            dlg.Content = root;
            dlg.Loaded += delegate { tb.Focus(); tb.SelectAll(); };

            if (dlg.ShowDialog() == true)
            {
                return tb.Text;
            }
            return null;
        }

        // ==================== TAB 4: DEDICATED SCORE COMPOSER STUDIO ====================

        private void ChkStudioChordMode_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkStudioChordMode == null) return;
            if (ChkStudioChordMode.IsChecked == false && _studioChordTokens.Count > 0)
            {
                FlushStudioChordBuffer();
            }
            else if (ChkStudioChordMode.IsChecked == true)
            {
                _studioChordTokens.Clear();
                _studioChordBuffer.Clear();
                TxtStudioStatus.Text = "🎹 和音录入模式已开启：连续点击高/中/低音键组装和弦，取消勾选即自动写入 (和音)！";
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            }
        }

        private void FlushStudioChordBuffer()
        {
            if (_studioChordTokens.Count == 0) return;
            string beatSuffix = GetBeatSuffixByIndex(CmbStudioBeat.SelectedIndex);
            string chordStr = (_studioChordTokens.Count == 1)
                ? (_studioChordTokens[0] + beatSuffix + " ")
                : ("(" + string.Join(" ", _studioChordTokens.ToArray()) + ")" + beatSuffix + " ");

            InsertTextIntoBox(TxtStudioRaw, chordStr);
            if (_studioChordBuffer.Count > 0 && _config != null)
            {
                _engine.PlayChordPreviewNotes(_studioChordBuffer, _config.Settings.PreviewInstrument);
            }
            TxtStudioStatus.Text = "✓ 已写入和音: " + chordStr.Trim();
            TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            _studioChordTokens.Clear();
            _studioChordBuffer.Clear();
        }

        private static void InsertTextIntoBox(TextBox box, string text)
        {
            if (box == null) return;
            int caret = box.CaretIndex;
            box.Text = (box.Text ?? "").Insert(caret, text);
            box.CaretIndex = caret + text.Length;
            box.Focus();
        }

        private void BtnStudioNote_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string rawTag = btn.Tag.ToString();
            string token = BuildTokenWithSharp(rawTag, ChkStudioSharp.IsChecked == true);

            NotePitch previewPitch = null;
            if (token != "0")
            {
                string warn;
                if (ScoreParser.TryParseSingleNotePitch(token, out previewPitch, out warn) && previewPitch != null)
                {
                    _engine.PlaySinglePreviewNote(previewPitch, _config.Settings.PreviewInstrument);
                }
            }

            if (ChkStudioChordMode.IsChecked == true && token != "0")
            {
                if (!_studioChordTokens.Contains(token))
                {
                    _studioChordTokens.Add(token);
                    if (previewPitch != null) _studioChordBuffer.Add(previewPitch);
                }
                if (_studioChordBuffer.Count > 1 && _config != null)
                {
                    _engine.PlayChordPreviewNotes(_studioChordBuffer, _config.Settings.PreviewInstrument);
                }
                TxtStudioStatus.Text = string.Format("正在组和音：({0}) — 继续点音符，或取消「和音录入模式」确认写入", string.Join(" ", _studioChordTokens.ToArray()));
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(252, 211, 77));
                return;
            }

            bool insideChord = IsCaretInsideChord(TxtStudioRaw.Text ?? "", TxtStudioRaw.CaretIndex);
            string beatSuffix = insideChord ? "" : GetBeatSuffixByIndex(CmbStudioBeat.SelectedIndex);
            InsertTextIntoBox(TxtStudioRaw, token + beatSuffix + " ");
        }

        private void BtnStudioSymbol_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string tag = btn.Tag.ToString();

            if (ChkStudioChordMode.IsChecked == true && _studioChordTokens.Count > 0)
            {
                FlushStudioChordBuffer();
                ChkStudioChordMode.IsChecked = false;
            }

            if (tag == "BRACKET")
            {
                if (TxtStudioRaw.SelectionLength > 0)
                {
                    int start = TxtStudioRaw.SelectionStart;
                    string sel = (TxtStudioRaw.SelectedText ?? "").Trim();
                    string wrapped = "[" + sel + "] ";
                    TxtStudioRaw.Text = TxtStudioRaw.Text.Remove(start, TxtStudioRaw.SelectionLength).Insert(start, wrapped);
                    TxtStudioRaw.CaretIndex = start + wrapped.Length;
                    TxtStudioRaw.Focus();
                }
                else
                {
                    int caret = TxtStudioRaw.CaretIndex;
                    TxtStudioRaw.Text = (TxtStudioRaw.Text ?? "").Insert(caret, "[ ] ");
                    TxtStudioRaw.CaretIndex = caret + 1;
                    TxtStudioRaw.Focus();
                }
            }
            else if (tag == "CHORD")
            {
                if (TxtStudioRaw.SelectionLength > 0)
                {
                    int start = TxtStudioRaw.SelectionStart;
                    string sel = (TxtStudioRaw.SelectedText ?? "").Trim().Trim('(', ')', '（', '）').Trim();
                    List<string> toks = ScoreParser.TokenizeChordNotes(sel);
                    List<NotePitch> prev = new List<NotePitch>();
                    for (int i = 0; i < toks.Count; i++)
                    {
                        NotePitch np; string w;
                        if (ScoreParser.TryParseSingleNotePitch(toks[i], out np, out w) && !np.IsRest) prev.Add(np);
                    }
                    string inner = toks.Count > 0 ? string.Join(" ", toks.ToArray()) : sel;
                    string wrapped = "(" + inner + ") ";
                    TxtStudioRaw.Text = TxtStudioRaw.Text.Remove(start, TxtStudioRaw.SelectionLength).Insert(start, wrapped);
                    TxtStudioRaw.CaretIndex = start + wrapped.Length - 1;
                    TxtStudioRaw.Focus();
                    if (prev.Count > 0) _engine.PlayChordPreviewNotes(prev, _config.Settings.PreviewInstrument);
                }
                else
                {
                    int caret = TxtStudioRaw.CaretIndex;
                    TxtStudioRaw.Text = (TxtStudioRaw.Text ?? "").Insert(caret, "( ) ");
                    TxtStudioRaw.CaretIndex = caret + 1;
                    TxtStudioRaw.Focus();
                }
            }
            else if (tag == "NEWLINE")
            {
                InsertTextIntoBox(TxtStudioRaw, "\n");
            }
            else if (tag == "BACKSPACE")
            {
                DeletePreviousTokenAtCaret(TxtStudioRaw);
            }
            else if (tag == "CLEAR")
            {
                TxtStudioRaw.Text = "";
                TxtStudioStandard.Text = "";
                _studioChordTokens.Clear();
                _studioChordBuffer.Clear();
                TxtStudioStatus.Text = "已清空草稿，可直接粘贴网谱或点击上方高/中/低音键开始写谱";
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            }
            else
            {
                InsertTextIntoBox(TxtStudioRaw, tag + " ");
            }
        }

        private void BtnStudioConvert_Click(object sender, RoutedEventArgs e)
        {
            if (ChkStudioChordMode.IsChecked == true && _studioChordTokens.Count > 0)
            {
                FlushStudioChordBuffer();
                ChkStudioChordMode.IsChecked = false;
            }

            string raw = TxtStudioRaw.Text ?? "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                TxtStudioStatus.Text = "⚠ 左侧原始录谱区为空，请先输入/粘贴曲谱或点上方音符键";
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                return;
            }

            int bpm = 88;
            int.TryParse((TxtStudioBpm.Text ?? "").Trim(), out bpm);
            if (bpm < 20 || bpm > 360) bpm = 88;

            string mode = "AUTO";
            ComboBoxItem modeItem = CmbConvertMode.SelectedItem as ComboBoxItem;
            if (modeItem != null && modeItem.Tag != null) mode = modeItem.Tag.ToString();

            ScoreConversionResult conv = ScoreConverter.AutoConvert(raw, mode, bpm);
            TxtStudioStandard.Text = conv.ConvertedText;

            // Auto-suggest song title from first pure title line if title is still default
            if (string.IsNullOrWhiteSpace(TxtStudioTitle.Text) || TxtStudioTitle.Text.Trim() == "我的新曲谱")
            {
                string[] rawLines = raw.Replace("\r\n", "\n").Split('\n');
                if (rawLines.Length > 1)
                {
                    string firstLine = rawLines[0].Trim().TrimStart('/').Trim('《', '》', ' ');
                    if (firstLine.Length >= 2 && firstLine.Length <= 28 && !firstLine.StartsWith("@"))
                    {
                        bool hasDigit = false;
                        for (int k = 0; k < firstLine.Length; k++) { if (char.IsDigit(firstLine[k])) { hasDigit = true; break; } }
                        if (!hasDigit) TxtStudioTitle.Text = firstLine;
                    }
                }
            }

            TxtStudioStatus.Text = "✓ 转换成功！" + conv.Summary;
            TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private void BtnStudioTranspose_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            int delta;
            if (!int.TryParse(btn.Tag.ToString(), out delta) || delta == 0) return;

            if (string.IsNullOrWhiteSpace(TxtStudioStandard.Text) && !string.IsNullOrWhiteSpace(TxtStudioRaw.Text))
            {
                BtnStudioConvert_Click(sender, e);
            }
            if (string.IsNullOrWhiteSpace(TxtStudioStandard.Text)) return;

            TxtStudioStandard.Text = ScoreParser.TransposeScoreText(TxtStudioStandard.Text, delta);
            TxtStudioStatus.Text = delta > 0 ? "✓ 标准谱已整体升 1 个八度" : "✓ 标准谱已整体降 1 个八度";
            TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        }

        private void TxtStudioStandard_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingUi || TxtStudioStatus == null || TxtStudioStandard == null) return;
            string txt = TxtStudioStandard.Text ?? "";
            if (string.IsNullOrWhiteSpace(txt)) return;

            int bpm = 88;
            int.TryParse((TxtStudioBpm != null ? TxtStudioBpm.Text : "88").Trim(), out bpm);
            if (bpm < 20 || bpm > 360) bpm = 88;

            ParsedScore ps = ScoreParser.Parse(txt, bpm);
            int notes = 0, chords = 0;
            for (int i = 0; i < ps.Events.Count; i++)
            {
                if (!ps.Events[i].IsRest)
                {
                    notes++;
                    if (ps.Events[i].Notes.Count > 1) chords++;
                }
            }
            double secs = ps.TotalBeats * 60.0 / Math.Max(20, ps.Bpm);
            string chordHint = chords > 0 ? string.Format(" (含 {0} 处和音)", chords) : "";
            if (ps.Warnings.Count > 0)
            {
                TxtStudioStatus.Text = string.Format("已解析 {0} 音符{1} · 提示: {2}", notes, chordHint, ps.Warnings[0]);
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            }
            else
            {
                TxtStudioStatus.Text = string.Format("✓ 标准谱就绪 · {0} 音符{1} · {2:0.#} 拍 · 约 {3:0.0} 秒 (BPM {4})", notes, chordHint, ps.TotalBeats, secs, ps.Bpm);
                TxtStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            }
        }

        private void BtnStudioPreview_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(TxtStudioStandard.Text) && !string.IsNullOrWhiteSpace(TxtStudioRaw.Text))
            {
                BtnStudioConvert_Click(sender, e);
            }
            string scoreTxt = TxtStudioStandard.Text ?? "";
            if (string.IsNullOrWhiteSpace(scoreTxt))
            {
                MessageBox.Show("请先录入或转换曲谱后再试听。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int bpm = 88;
            int.TryParse((TxtStudioBpm.Text ?? "").Trim(), out bpm);
            if (bpm < 20 || bpm > 360) bpm = 88;

            ParsedScore parsed = ScoreParser.Parse(scoreTxt, bpm);
            if (parsed.Events.Count == 0)
            {
                MessageBox.Show("未解析到可试听的音符，请检查右侧标准谱内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string title = string.IsNullOrWhiteSpace(TxtStudioTitle.Text) ? "写谱草稿" : TxtStudioTitle.Text.Trim();
            _engine.StartOrTogglePause(title, parsed, _config.KeyBindings, _config.Settings, PlaybackMode.AudioPreview, 0);
        }

        private void BtnStudioSaveToLibrary_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(TxtStudioStandard.Text) && !string.IsNullOrWhiteSpace(TxtStudioRaw.Text))
            {
                BtnStudioConvert_Click(sender, e);
            }

            string scoreTxt = (TxtStudioStandard.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(scoreTxt))
            {
                MessageBox.Show("标准谱为空，请先录入或点「⚡ 一键自动转成韵律笛手格式」。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int bpm = 88;
            int.TryParse((TxtStudioBpm.Text ?? "").Trim(), out bpm);
            if (bpm < 20 || bpm > 360) bpm = 88;

            ParsedScore parsed = ScoreParser.Parse(scoreTxt, bpm);
            int noteCnt = 0;
            for (int i = 0; i < parsed.Events.Count; i++) { if (!parsed.Events[i].IsRest) noteCnt++; }
            if (noteCnt == 0)
            {
                MessageBox.Show("右侧标准谱中未检测到有效音符，请先转换或检查语法。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string targetFolder = "";
            if (CmbStudioFolder.SelectedIndex > 0 && CmbStudioFolder.SelectedItem != null)
            {
                targetFolder = CmbStudioFolder.SelectedItem.ToString();
            }

            SongEntry song = new SongEntry();
            song.Name = string.IsNullOrWhiteSpace(TxtStudioTitle.Text) ? "我的自制曲谱" : TxtStudioTitle.Text.Trim();
            song.Category = "写谱工坊";
            song.Folder = targetFolder;
            song.Bpm = parsed.Bpm;
            song.ScoreText = scoreTxt;
            song.Notes = "由写谱工坊录入/自动转格式生成";

            _config.Songs.Insert(0, song);
            if (!string.IsNullOrEmpty(targetFolder))
            {
                _activeFilter = "FOLDER:" + targetFolder;
                UpdateMainFilterPillStyles();
            }
            else if (_activeFilter != "ALL" && _activeFilter != "CUSTOM")
            {
                _activeFilter = "ALL";
                UpdateMainFilterPillStyles();
            }

            bool savedOk = ConfigStore.Save(_config);
            RefreshSongList(song.Id);

            if (MainTabControl != null) MainTabControl.SelectedIndex = 0;
            if (savedOk)
            {
                TxtPlaybackBanner.Text = string.Format("✓ 已将《{0}》保存到曲谱库{1}，可直接试听或进游戏按 F9 演奏！",
                    song.Name, string.IsNullOrEmpty(targetFolder) ? "" : ("（📁 " + targetFolder + "）"));
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            }
            else
            {
                MessageBox.Show("保存曲谱到磁盘失败：" + ConfigStore.LastSaveError, "保存警告", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnToggleFavoriteItem_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string id = btn.Tag.ToString();
            for (int i = 0; i < _config.Songs.Count; i++)
            {
                if (_config.Songs[i].Id == id)
                {
                    _config.Songs[i].IsFavorite = !_config.Songs[i].IsFavorite;
                    ConfigStore.Save(_config);
                    RefreshSongList(_selectedSong != null ? _selectedSong.Id : id);
                    break;
                }
            }
        }

        public static bool IsSupportedImportExtension(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext == ".txt" || ext == ".json" || ext == ".mid" || ext == ".midi";
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Support Ctrl+V pasting copied .txt/.json/.mid files directly from Explorer (works in BOTH Normal and Admin modes!)
            if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                try
                {
                    if (Clipboard.ContainsFileDropList())
                    {
                        System.Collections.Specialized.StringCollection sc = Clipboard.GetFileDropList();
                        if (sc != null && sc.Count > 0)
                        {
                            string[] files = new string[sc.Count];
                            sc.CopyTo(files, 0);
                            e.Handled = true;
                            ImportFilesBatch(files);
                            return;
                        }
                    }
                }
                catch { }
            }
        }

        private void Window_PreviewDragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }

            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            int validCount = 0;
            int rejectedCount = 0;
            if (files != null)
            {
                for (int i = 0; i < files.Length; i++)
                {
                    if (File.Exists(files[i]) && IsSupportedImportExtension(files[i])) validCount++;
                    else rejectedCount++;
                }
            }

            DropOverlay.Visibility = Visibility.Visible;
            if (validCount > 0)
            {
                e.Effects = DragDropEffects.Copy;
                DropOverlayCard.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                TxtDropIcon.Text = "📥";
                TxtDropTitle.Text = string.Format("松开鼠标导入 {0} 个曲谱文件", validCount);
                TxtDropTitle.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                TxtDropSub.Text = rejectedCount > 0
                    ? string.Format("自动识别 TXT / JSON / MIDI（其余 {0} 个非曲谱文件将被自动拒绝）", rejectedCount)
                    : "自动识别 TXT 简谱 / JSON 单曲与歌单包 / MIDI (.mid) 文件";
            }
            else
            {
                e.Effects = DragDropEffects.None;
                DropOverlayCard.BorderBrush = new SolidColorBrush(Color.FromRgb(244, 63, 94));
                TxtDropIcon.Text = "🚫";
                TxtDropTitle.Text = "不支持的文件格式，已自动拒绝";
                TxtDropTitle.Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133));
                TxtDropSub.Text = "仅支持拖入 .txt 简谱、.json 曲谱/歌单包 或 .mid MIDI 文件";
            }

            e.Handled = true;
        }

        private void Window_PreviewDragLeave(object sender, DragEventArgs e)
        {
            Point pt = e.GetPosition(this);
            if (pt.X <= 2 || pt.Y <= 2 || pt.X >= ActualWidth - 2 || pt.Y >= ActualHeight - 2)
            {
                DropOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void Window_PreviewDrop(object sender, DragEventArgs e)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            ImportFilesBatch(files);
        }

        private void ImportFilesBatch(string[] filePaths)
        {
            if (filePaths == null || filePaths.Length == 0) return;
            SaveCurrentSongEdits();

            int imported = 0;
            int skippedDup = 0;
            int rejectedUnsupported = 0;
            int failed = 0;
            string firstNewId = "";
            List<string> rejectedNames = new List<string>();
            StringBuilder errLog = new StringBuilder();

            for (int i = 0; i < filePaths.Length; i++)
            {
                string fp = filePaths[i];
                if (string.IsNullOrEmpty(fp)) continue;

                if (Directory.Exists(fp) || !File.Exists(fp) || !IsSupportedImportExtension(fp))
                {
                    rejectedUnsupported++;
                    if (rejectedNames.Count < 5) rejectedNames.Add(Path.GetFileName(fp));
                    continue;
                }

                string ext = Path.GetExtension(fp).ToLowerInvariant();
                try
                {
                    List<SongEntry> candidates = new List<SongEntry>();

                    // Auto-detect format by magic bytes / content as well as extension
                    byte[] headBytes = ReadFileHeaderBytes(fp, 4);
                    bool isMidiMagic = (headBytes.Length >= 4 && headBytes[0] == 0x4D && headBytes[1] == 0x54 && headBytes[2] == 0x68 && headBytes[3] == 0x64);

                    if (ext == ".mid" || ext == ".midi" || isMidiMagic)
                    {
                        bool keepChords = (_config == null || _config.Settings == null) ? true : _config.Settings.MidiImportKeepChords;
                        MidiImportResult res = MidiImporter.ImportMidiFile(fp, keepChords);
                        SongEntry song = new SongEntry();
                        song.Name = res.SuggestedTitle + " (MIDI导入)";
                        song.Category = "MIDI导入";
                        song.Bpm = res.Bpm;
                        song.Notes = res.ChordCount > 0
                            ? string.Format("从 MIDI 导入：共 {0} 拍事件（含 {1} 处和音），自动移调 {2} 半音。", res.NoteCount, res.ChordCount, res.TransposeSemitones)
                            : string.Format("从 MIDI 导入：共 {0} 个旋律音符，自动移调 {1} 半音。", res.NoteCount, res.TransposeSemitones);
                        song.ScoreText = res.ScoreText;
                        candidates.Add(song);
                    }
                    else if (ext == ".json")
                    {
                        candidates.AddRange(ConfigStore.ImportSongsFromJson(fp));
                    }
                    else
                    {
                        // .txt: auto-detect if user accidentally renamed a JSON file to .txt
                        string rawText = File.ReadAllText(fp, Encoding.UTF8);
                        string trimmed = (rawText ?? "").TrimStart();
                        if (trimmed.StartsWith("{") && (trimmed.Contains("\"ScoreText\"") || trimmed.Contains("\"Songs\"")))
                        {
                            candidates.AddRange(ConfigStore.ImportSongsFromJson(fp));
                        }
                        else
                        {
                            ParsedScore ps = ScoreParser.Parse(rawText, 88);
                            int validNotes = 0;
                            for (int eIdx = 0; eIdx < ps.Events.Count; eIdx++)
                            {
                                if (!ps.Events[eIdx].IsRest) validNotes++;
                            }
                            if (validNotes == 0)
                            {
                                throw new InvalidDataException("未解析到有效简谱音符，已拒绝导入。");
                            }
                            SongEntry song = new SongEntry();
                            song.Name = Path.GetFileNameWithoutExtension(fp).Replace("-韵律笛手", "");
                            song.Category = "文本导入";
                            song.ScoreText = rawText;
                            song.Bpm = ps.Bpm;
                            candidates.Add(song);
                        }
                    }

                    for (int s = candidates.Count - 1; s >= 0; s--)
                    {
                        SongEntry cand = candidates[s];
                        bool isDup = false;
                        for (int k = 0; k < _config.Songs.Count; k++)
                        {
                            if (ConfigStore.IsDuplicateSong(_config.Songs[k], cand))
                            {
                                isDup = true;
                                if (string.IsNullOrEmpty(firstNewId)) firstNewId = _config.Songs[k].Id;
                                break;
                            }
                        }
                        if (isDup)
                        {
                            skippedDup++;
                        }
                        else
                        {
                            _config.Songs.Insert(0, cand);
                            if (string.IsNullOrEmpty(firstNewId)) firstNewId = cand.Id;
                            imported++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    if (errLog.Length < 220) errLog.AppendFormat("\n• {0}: {1}", Path.GetFileName(fp), ex.Message);
                }
            }

            if (imported > 0 || skippedDup > 0)
            {
                bool savedOk = ConfigStore.Save(_config);
                RefreshSongList(firstNewId);
                string dupText = skippedDup > 0 ? string.Format("，去重跳过 {0} 首", skippedDup) : "";
                string rejText = rejectedUnsupported > 0 ? string.Format("，已拒绝 {0} 个不支持格式", rejectedUnsupported) : "";
                if (savedOk)
                {
                    TxtPlaybackBanner.Text = string.Format("✓ 导入并保存完成：新增 {0} 首{1}{2}", imported, dupText, rejText);
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                }
                else
                {
                    TxtPlaybackBanner.Text = "⚠ 导入成功但写入磁盘被拦截！请检查杀毒软件/文件夹权限";
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133));
                    MessageBox.Show(
                        string.Format("曲谱已导入到当前列表，但保存到磁盘失败（退出后会丢失）：\n{0}\n\n建议：将程序加入 360/火绒/Windows Defender 白名单，或右键以管理员运行。",
                            ConfigStore.LastSaveError),
                        "保存被系统/杀毒拦截", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else if (rejectedUnsupported > 0 && failed == 0)
            {
                TxtPlaybackBanner.Text = string.Format("🚫 已自动拒绝 {0} 个不支持的文件（仅支持 .txt / .json / .mid）", rejectedUnsupported);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133));
                MessageBox.Show(
                    string.Format("以下 {0} 个文件不是受支持的曲谱格式，已自动拒绝：\n• {1}\n\n仅支持导入：.txt 简谱、.json 曲谱/歌单包、.mid MIDI 文件。",
                        rejectedUnsupported, string.Join("\n• ", rejectedNames.ToArray())),
                    "格式不支持", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            if (failed > 0)
            {
                string extraRej = rejectedUnsupported > 0 ? string.Format("，拒绝 {0} 个非曲谱格式", rejectedUnsupported) : "";
                MessageBox.Show(string.Format("新增 {0} 首，去重跳过 {1} 首{2}，{3} 个解析失败：{4}", imported, skippedDup, extraRej, failed, errLog.ToString()), "批量导入结果", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static byte[] ReadFileHeaderBytes(string filePath, int count)
        {
            try
            {
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] buf = new byte[count];
                    int read = fs.Read(buf, 0, count);
                    if (read < count)
                    {
                        byte[] trimmed = new byte[read];
                        Array.Copy(buf, trimmed, read);
                        return trimmed;
                    }
                    return buf;
                }
            }
            catch
            {
                return new byte[0];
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
            dlg.Title = "批量选择标准 MIDI (.mid) 曲谱文件";
            dlg.Filter = "MIDI 文件 (*.mid;*.midi)|*.mid;*.midi|所有文件 (*.*)|*.*";
            dlg.Multiselect = true;
            if (dlg.ShowDialog() != true) return;
            ImportFilesBatch(dlg.FileNames);
        }

        private void BtnImportFile_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "批量导入曲谱 (支持多选 TXT / 单曲 JSON / 歌单包 JSON / MIDI)";
            dlg.Filter = "曲谱文件 (*.txt;*.json;*.mid;*.midi)|*.txt;*.json;*.mid;*.midi|所有文件 (*.*)|*.*";
            dlg.Multiselect = true;
            if (dlg.ShowDialog() != true) return;
            ImportFilesBatch(dlg.FileNames);
        }

        private void BtnExportSong_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentSongEdits();

            MessageBoxResult choice = MessageBox.Show(
                "请选择导出方式：\n\n• 点击【是】：打包导出全部「自定义 + 收藏」曲谱为一个分享歌单包 (.json)\n• 点击【否】：仅导出当前选中的单首曲谱 (.json / .txt)\n• 点击【取消】：返回",
                "导出曲谱 / 分享歌单包",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel) return;

            if (choice == MessageBoxResult.Yes)
            {
                List<SongEntry> packSongs = new List<SongEntry>();
                for (int i = 0; i < _config.Songs.Count; i++)
                {
                    SongEntry s = _config.Songs[i];
                    if (s.IsFavorite || s.Id == null || !s.Id.StartsWith("preset-"))
                    {
                        packSongs.Add(s);
                    }
                }
                if (packSongs.Count == 0)
                {
                    packSongs.AddRange(_config.Songs);
                }

                SaveFileDialog packDlg = new SaveFileDialog();
                packDlg.Title = "保存分享歌单包 JSON";
                packDlg.Filter = "韵律笛手歌单包 (*.json)|*.json";
                packDlg.FileName = string.Format("韵律笛手歌单包_{0}首", packSongs.Count);
                if (packDlg.ShowDialog() != true) return;

                try
                {
                    ConfigStore.ExportSongPackJson(packSongs, "韵律笛手分享歌单", packDlg.FileName);
                    MessageBox.Show(string.Format("歌单包导出成功！共打包 {0} 首曲谱，群友直接把此文件拖进软件窗口即可一键全部导入！", packSongs.Count), "打包成功", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("导出失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }

            if (_selectedSong == null) return;
            SaveFileDialog dlg = new SaveFileDialog();
            dlg.Title = "导出当前单曲";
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
            if (!string.IsNullOrEmpty(_selectedSong.Id) && _selectedSong.Id.StartsWith("preset-"))
            {
                if (_config.DeletedPresetIds == null) _config.DeletedPresetIds = new List<string>();
                if (!_config.DeletedPresetIds.Contains(_selectedSong.Id))
                {
                    _config.DeletedPresetIds.Add(_selectedSong.Id);
                }
            }
            _config.Songs.Remove(_selectedSong);
            ConfigStore.Save(_config);
            RefreshSongList("");
        }

        private void BtnRestorePresets_Click(object sender, RoutedEventArgs e)
        {
            if (_config.DeletedPresetIds != null)
            {
                _config.DeletedPresetIds.Clear();
            }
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
            TxtPlaybackBanner.Text = "✓ 曲谱已永久保存（已写入系统 AppData + 自动备份）";
        }

        private void BtnOpenDataDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = ConfigStore.GetDataDirectory();
                System.Diagnostics.Process.Start("explorer.exe", dir);
            }
            catch { }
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
            if (CurveEditorBorder != null && CurveEditorBorder.Visibility == Visibility.Visible)
            {
                RenderSpeedCurveCanvas();
            }
            ConfigStore.Save(_config);
        }

        // ==================== 3-MODE DYNAMIC SPEED & INTERACTIVE CURVE EDITOR ====================

        private const double CurvePadLeft = 36.0;
        private const double CurvePadRight = 14.0;
        private const double CurvePadTop = 12.0;
        private const double CurvePadBottom = 18.0;

        private List<SpeedCurvePoint> GetActiveEditableCurve()
        {
            if (_selectedSong != null)
            {
                if (_selectedSong.SpeedCurve == null || _selectedSong.SpeedCurve.Count < 2)
                {
                    _selectedSong.SpeedCurve = SpeedCurveHelper.GetPresetCurve("FLAT");
                }
                if (_config != null)
                {
                    _config.Settings.ActiveSpeedCurve = _selectedSong.SpeedCurve;
                }
                return _selectedSong.SpeedCurve;
            }
            if (_config != null)
            {
                if (_config.Settings.ActiveSpeedCurve == null || _config.Settings.ActiveSpeedCurve.Count < 2)
                {
                    _config.Settings.ActiveSpeedCurve = SpeedCurveHelper.GetPresetCurve("FLAT");
                }
                return _config.Settings.ActiveSpeedCurve;
            }
            return SpeedCurveHelper.GetPresetCurve("FLAT");
        }

        private void CmbSpeedMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingUi || _config == null || CmbSpeedMode == null) return;
            int mode = Math.Max(0, Math.Min(2, CmbSpeedMode.SelectedIndex));
            _config.Settings.SpeedMode = mode;
            if (_selectedSong != null)
            {
                _selectedSong.SpeedMode = mode;
                _config.Settings.ActiveSpeedCurve = GetActiveEditableCurve();
            }

            if (CurveEditorBorder != null)
            {
                CurveEditorBorder.Visibility = (mode == (int)SpeedControlMode.Curve) ? Visibility.Visible : Visibility.Collapsed;
            }

            UpdateCurveToggleButtonVisual();
            ReparseEditorScore();
            if (mode == (int)SpeedControlMode.Curve)
            {
                RenderSpeedCurveCanvas();
            }
            ConfigStore.Save(_config);

            if (mode == (int)SpeedControlMode.Constant)
            {
                TxtPlaybackBanner.Text = string.Format(CultureInfo.InvariantCulture, "✓ 已切换为「匀速模式」：全曲恒定 {0:0.00}x 倍速（游戏内 F11/F12 可随时加减）", _config.Settings.SpeedMultiplier);
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            }
            else if (mode == (int)SpeedControlMode.Curve)
            {
                TxtPlaybackBanner.Text = "📈 已切换为「曲线模式」：拖动控制点自定义渐快/渐慢曲线，每首歌自动独立保存";
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            }
            else
            {
                TxtPlaybackBanner.Text = "⚡ 已切换为「分段@bpm 模式」：在曲谱中插入 @bpm 120 即可按段落精准变速";
                TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            }
        }

        private void BtnToggleCurvePanel_Click(object sender, RoutedEventArgs e)
        {
            if (CurveEditorBorder == null || _config == null) return;
            bool willShow = (CurveEditorBorder.Visibility != Visibility.Visible);
            CurveEditorBorder.Visibility = willShow ? Visibility.Visible : Visibility.Collapsed;

            if (willShow && _config.Settings.SpeedMode != (int)SpeedControlMode.Curve)
            {
                _isLoadingUi = true;
                _config.Settings.SpeedMode = (int)SpeedControlMode.Curve;
                if (_selectedSong != null)
                {
                    _selectedSong.SpeedMode = (int)SpeedControlMode.Curve;
                    _config.Settings.ActiveSpeedCurve = GetActiveEditableCurve();
                }
                if (CmbSpeedMode != null) CmbSpeedMode.SelectedIndex = (int)SpeedControlMode.Curve;
                _isLoadingUi = false;
                ReparseEditorScore();
                ConfigStore.Save(_config);
            }

            UpdateCurveToggleButtonVisual();
            if (willShow)
            {
                RenderSpeedCurveCanvas();
            }
        }

        private void UpdateCurveToggleButtonVisual()
        {
            if (BtnToggleCurvePanel == null || CurveEditorBorder == null) return;
            bool open = (CurveEditorBorder.Visibility == Visibility.Visible);
            BtnToggleCurvePanel.Content = open ? "📈 收起曲线" : "📈 调曲线";
        }

        private void BtnCurvePreset_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null || btn.Tag == null || _config == null) return;
            string presetKey = btn.Tag.ToString();

            List<SpeedCurvePoint> preset = SpeedCurveHelper.GetPresetCurve(presetKey);
            if (_selectedSong != null)
            {
                _selectedSong.SpeedCurve = preset;
                _selectedSong.SpeedMode = (int)SpeedControlMode.Curve;
            }
            _config.Settings.ActiveSpeedCurve = preset;
            _config.Settings.SpeedMode = (int)SpeedControlMode.Curve;

            _isLoadingUi = true;
            if (CmbSpeedMode != null) CmbSpeedMode.SelectedIndex = (int)SpeedControlMode.Curve;
            if (CurveEditorBorder != null) CurveEditorBorder.Visibility = Visibility.Visible;
            _isLoadingUi = false;

            UpdateCurveToggleButtonVisual();
            ReparseEditorScore();
            RenderSpeedCurveCanvas();
            ConfigStore.Save(_config);

            string label = btn.Content != null ? btn.Content.ToString() : presetKey;
            TxtPlaybackBanner.Text = string.Format("📈 已应用速度曲线预设「{0}」（可直接拖动圆点微调）", label);
            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }

        private void SpeedCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderSpeedCurveCanvas();
        }

        private double CurvePosToX(double pos, double width)
        {
            double innerW = Math.Max(40.0, width - CurvePadLeft - CurvePadRight);
            return CurvePadLeft + Math.Max(0.0, Math.Min(1.0, pos)) * innerW;
        }

        private double CurveMultToY(double mult, double height)
        {
            double innerH = Math.Max(24.0, height - CurvePadTop - CurvePadBottom);
            double norm = (Math.Max(0.50, Math.Min(2.00, mult)) - 0.50) / 1.50;
            return CurvePadTop + (1.0 - norm) * innerH;
        }

        private double XToCurvePos(double x, double width)
        {
            double innerW = Math.Max(40.0, width - CurvePadLeft - CurvePadRight);
            return Math.Max(0.0, Math.Min(1.0, (x - CurvePadLeft) / innerW));
        }

        private double YToCurveMult(double y, double height)
        {
            double innerH = Math.Max(24.0, height - CurvePadTop - CurvePadBottom);
            double norm = 1.0 - Math.Max(0.0, Math.Min(1.0, (y - CurvePadTop) / innerH));
            return Math.Round(0.50 + norm * 1.50, 2);
        }

        private void UpdateCurveInfoText()
        {
            if (TxtCurveInfo == null) return;
            List<SpeedCurvePoint> pts = GetActiveEditableCurve();
            if (pts == null || pts.Count < 2)
            {
                TxtCurveInfo.Text = "拖动圆点调速 · 双击空白加点 · 右键圆点删点";
                return;
            }
            double minM = 9.0, maxM = 0.0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i].Multiplier < minM) minM = pts[i].Multiplier;
                if (pts[i].Multiplier > maxM) maxM = pts[i].Multiplier;
            }
            double baseBpm = (_parsedScore != null && _parsedScore.Bpm >= 20) ? _parsedScore.Bpm : 80.0;
            double globalMult = (_config != null) ? _config.Settings.SpeedMultiplier : 1.0;
            int minBpm = (int)Math.Round(Math.Max(20.0, Math.Min(480.0, baseBpm * globalMult * minM)));
            int maxBpm = (int)Math.Round(Math.Max(20.0, Math.Min(480.0, baseBpm * globalMult * maxM)));
            TxtCurveInfo.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0} 个控制点 · 曲线 {1:0.00}x~{2:0.00}x ({3}~{4} BPM) · 双击加点 · 右键删点",
                pts.Count, minM, maxM, minBpm, maxBpm);
        }

        private void RenderSpeedCurveCanvas()
        {
            if (SpeedCurveCanvas == null) return;
            double w = SpeedCurveCanvas.ActualWidth;
            double h = SpeedCurveCanvas.ActualHeight;
            if (w < 60 || h < 40) return;

            SpeedCurveCanvas.Children.Clear();
            _curvePlayheadLine = null;

            List<SpeedCurvePoint> pts = GetActiveEditableCurve();
            if (pts == null || pts.Count < 2) return;

            // 1. Horizontal grid lines & Y-axis labels (2.0x, 1.5x, 1.0x, 0.5x)
            double[] yTicks = new double[] { 2.0, 1.5, 1.0, 0.5 };
            for (int i = 0; i < yTicks.Length; i++)
            {
                double mv = yTicks[i];
                double y = CurveMultToY(mv, h);
                bool isBaseline = Math.Abs(mv - 1.0) < 0.01;

                System.Windows.Shapes.Line hLine = new System.Windows.Shapes.Line();
                hLine.X1 = CurvePadLeft;
                hLine.X2 = w - CurvePadRight;
                hLine.Y1 = y;
                hLine.Y2 = y;
                hLine.Stroke = isBaseline
                    ? new SolidColorBrush(Color.FromArgb(145, 56, 189, 248))
                    : new SolidColorBrush(Color.FromArgb(65, 71, 85, 105));
                hLine.StrokeThickness = isBaseline ? 1.1 : 0.8;
                if (isBaseline) hLine.StrokeDashArray = new DoubleCollection(new double[] { 4, 3 });
                hLine.IsHitTestVisible = false;
                SpeedCurveCanvas.Children.Add(hLine);

                TextBlock lbl = new TextBlock();
                lbl.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0}x", mv);
                lbl.FontSize = 9.5;
                lbl.Foreground = isBaseline
                    ? new SolidColorBrush(Color.FromRgb(56, 189, 248))
                    : new SolidColorBrush(Color.FromRgb(100, 116, 139));
                lbl.IsHitTestVisible = false;
                Canvas.SetLeft(lbl, 3);
                Canvas.SetTop(lbl, y - 7);
                SpeedCurveCanvas.Children.Add(lbl);
            }

            // 2. Vertical grid lines & X-axis labels (0%, 25%, 50%, 75%, 100%)
            double[] xTicks = new double[] { 0.0, 0.25, 0.5, 0.75, 1.0 };
            for (int i = 0; i < xTicks.Length; i++)
            {
                double pv = xTicks[i];
                double x = CurvePosToX(pv, w);

                System.Windows.Shapes.Line vLine = new System.Windows.Shapes.Line();
                vLine.X1 = x;
                vLine.X2 = x;
                vLine.Y1 = CurvePadTop;
                vLine.Y2 = h - CurvePadBottom;
                vLine.Stroke = new SolidColorBrush(Color.FromArgb(50, 71, 85, 105));
                vLine.StrokeThickness = 0.8;
                vLine.IsHitTestVisible = false;
                SpeedCurveCanvas.Children.Add(vLine);

                TextBlock lbl = new TextBlock();
                lbl.Text = string.Format("{0}%", (int)Math.Round(pv * 100));
                lbl.FontSize = 9;
                lbl.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                lbl.IsHitTestVisible = false;
                double offset = (i == 0) ? 0 : (i == xTicks.Length - 1 ? -24 : -10);
                Canvas.SetLeft(lbl, x + offset);
                Canvas.SetTop(lbl, h - CurvePadBottom + 2);
                SpeedCurveCanvas.Children.Add(lbl);
            }

            // 3. Smooth filled area + bright cyan curve line (64 samples)
            const int samples = 64;
            PointCollection polyPts = new PointCollection();
            PointCollection fillPts = new PointCollection();
            double bottomY = h - CurvePadBottom;
            fillPts.Add(new Point(CurvePosToX(0.0, w), bottomY));
            for (int s = 0; s <= samples; s++)
            {
                double p = (double)s / samples;
                double m = SpeedCurveHelper.Evaluate(pts, p);
                Point pt = new Point(CurvePosToX(p, w), CurveMultToY(m, h));
                polyPts.Add(pt);
                fillPts.Add(pt);
            }
            fillPts.Add(new Point(CurvePosToX(1.0, w), bottomY));

            System.Windows.Shapes.Polygon area = new System.Windows.Shapes.Polygon();
            area.Points = fillPts;
            area.Fill = new SolidColorBrush(Color.FromArgb(46, 14, 165, 233));
            area.IsHitTestVisible = false;
            SpeedCurveCanvas.Children.Add(area);

            System.Windows.Shapes.Polyline line = new System.Windows.Shapes.Polyline();
            line.Points = polyPts;
            line.Stroke = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            line.StrokeThickness = 2.2;
            line.IsHitTestVisible = false;
            SpeedCurveCanvas.Children.Add(line);

            // 4. Live emerald playback progress playhead line
            _curvePlayheadLine = new System.Windows.Shapes.Line();
            _curvePlayheadLine.Y1 = CurvePadTop;
            _curvePlayheadLine.Y2 = h - CurvePadBottom;
            _curvePlayheadLine.Stroke = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            _curvePlayheadLine.StrokeThickness = 1.6;
            _curvePlayheadLine.IsHitTestVisible = false;
            _curvePlayheadLine.Visibility = Visibility.Collapsed;
            SpeedCurveCanvas.Children.Add(_curvePlayheadLine);
            if (_lastCurveProgress >= 0.0)
            {
                UpdateSpeedCurvePlayhead(_lastCurveProgress);
            }

            // 5. Draggable control point ellipses
            double baseBpm = (_parsedScore != null && _parsedScore.Bpm >= 20) ? _parsedScore.Bpm : 80.0;
            double globalMult = (_config != null) ? _config.Settings.SpeedMultiplier : 1.0;

            for (int i = 0; i < pts.Count; i++)
            {
                int nodeIndex = i;
                SpeedCurvePoint cp = pts[i];
                double cx = CurvePosToX(cp.Position, w);
                double cy = CurveMultToY(cp.Multiplier, h);
                bool isEndpoint = (i == 0 || i == pts.Count - 1);

                System.Windows.Shapes.Ellipse dot = new System.Windows.Shapes.Ellipse();
                dot.Width = 12;
                dot.Height = 12;
                dot.Fill = isEndpoint
                    ? new SolidColorBrush(Color.FromRgb(251, 191, 36))
                    : new SolidColorBrush(Color.FromRgb(56, 189, 248));
                dot.Stroke = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                dot.StrokeThickness = (_draggingCurveNodeIdx == i) ? 2.4 : 1.5;
                dot.Cursor = Cursors.Hand;

                int nodeBpm = (int)Math.Round(Math.Max(20.0, Math.Min(480.0, baseBpm * globalMult * cp.Multiplier)));
                dot.ToolTip = string.Format(
                    CultureInfo.InvariantCulture,
                    "进度 {0}% · 曲线 {1:0.00}x (约 {2} BPM){3}",
                    (int)Math.Round(cp.Position * 100),
                    cp.Multiplier,
                    nodeBpm,
                    isEndpoint ? " · 上下拖动" : " · 拖动调速 / 右键删除");

                dot.MouseLeftButtonDown += delegate (object s, MouseButtonEventArgs ev)
                {
                    _draggingCurveNodeIdx = nodeIndex;
                    SpeedCurveCanvas.CaptureMouse();
                    ev.Handled = true;
                };

                dot.MouseRightButtonDown += delegate (object s, MouseButtonEventArgs ev)
                {
                    if (isEndpoint) return;
                    List<SpeedCurvePoint> cur = GetActiveEditableCurve();
                    if (cur != null && cur.Count > 2 && nodeIndex > 0 && nodeIndex < cur.Count - 1)
                    {
                        cur.RemoveAt(nodeIndex);
                        _draggingCurveNodeIdx = -1;
                        ReparseEditorScore();
                        RenderSpeedCurveCanvas();
                        if (_config != null) ConfigStore.Save(_config);
                    }
                    ev.Handled = true;
                };

                Canvas.SetLeft(dot, cx - 6);
                Canvas.SetTop(dot, cy - 6);
                SpeedCurveCanvas.Children.Add(dot);

                // Compact value label above/below node
                TextBlock tag = new TextBlock();
                tag.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.00}x", cp.Multiplier);
                tag.FontSize = 9;
                tag.FontWeight = FontWeights.SemiBold;
                tag.Foreground = isEndpoint
                    ? new SolidColorBrush(Color.FromRgb(253, 230, 138))
                    : new SolidColorBrush(Color.FromRgb(186, 230, 253));
                tag.IsHitTestVisible = false;
                double labelX = Math.Max(CurvePadLeft, Math.Min(w - CurvePadRight - 28, cx - 13));
                double labelY = (cy > CurvePadTop + 16) ? (cy - 18) : (cy + 8);
                Canvas.SetLeft(tag, labelX);
                Canvas.SetTop(tag, labelY);
                SpeedCurveCanvas.Children.Add(tag);
            }

            UpdateCurveInfoText();
        }

        private void UpdateSpeedCurvePlayhead(double progress)
        {
            _lastCurveProgress = progress;
            if (_curvePlayheadLine == null || SpeedCurveCanvas == null) return;
            if (progress < 0.0 || CurveEditorBorder == null || CurveEditorBorder.Visibility != Visibility.Visible)
            {
                _curvePlayheadLine.Visibility = Visibility.Collapsed;
                return;
            }
            double w = SpeedCurveCanvas.ActualWidth;
            double h = SpeedCurveCanvas.ActualHeight;
            if (w < 60 || h < 40) return;

            double x = CurvePosToX(progress, w);
            _curvePlayheadLine.X1 = x;
            _curvePlayheadLine.X2 = x;
            _curvePlayheadLine.Y1 = CurvePadTop;
            _curvePlayheadLine.Y2 = h - CurvePadBottom;
            _curvePlayheadLine.Visibility = Visibility.Visible;
        }

        private void SpeedCurveCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (SpeedCurveCanvas == null || _config == null) return;
            if (e.ClickCount >= 2)
            {
                Point p = e.GetPosition(SpeedCurveCanvas);
                double pos = Math.Round(XToCurvePos(p.X, SpeedCurveCanvas.ActualWidth), 3);
                double mult = YToCurveMult(p.Y, SpeedCurveCanvas.ActualHeight);
                if (pos < 0.03) pos = 0.03;
                if (pos > 0.97) pos = 0.97;

                List<SpeedCurvePoint> pts = GetActiveEditableCurve();
                if (pts.Count >= 16)
                {
                    TxtPlaybackBanner.Text = "提示：最多支持 16 个曲线控制点（可右键多余圆点删除）";
                    TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                    return;
                }

                pts.Add(new SpeedCurvePoint(pos, mult));
                pts.Sort(delegate (SpeedCurvePoint a, SpeedCurvePoint b) { return a.Position.CompareTo(b.Position); });

                if (_selectedSong != null) _selectedSong.SpeedCurve = pts;
                _config.Settings.ActiveSpeedCurve = pts;

                ReparseEditorScore();
                RenderSpeedCurveCanvas();
                ConfigStore.Save(_config);
            }
        }

        private void SpeedCurveCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_draggingCurveNodeIdx < 0 || SpeedCurveCanvas == null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _draggingCurveNodeIdx = -1;
                SpeedCurveCanvas.ReleaseMouseCapture();
                return;
            }

            List<SpeedCurvePoint> pts = GetActiveEditableCurve();
            if (pts == null || _draggingCurveNodeIdx >= pts.Count)
            {
                _draggingCurveNodeIdx = -1;
                SpeedCurveCanvas.ReleaseMouseCapture();
                return;
            }

            Point p = e.GetPosition(SpeedCurveCanvas);
            double newMult = YToCurveMult(p.Y, SpeedCurveCanvas.ActualHeight);
            pts[_draggingCurveNodeIdx].Multiplier = newMult;

            if (_draggingCurveNodeIdx > 0 && _draggingCurveNodeIdx < pts.Count - 1)
            {
                double minPos = pts[_draggingCurveNodeIdx - 1].Position + 0.02;
                double maxPos = pts[_draggingCurveNodeIdx + 1].Position - 0.02;
                double rawPos = Math.Round(XToCurvePos(p.X, SpeedCurveCanvas.ActualWidth), 3);
                pts[_draggingCurveNodeIdx].Position = Math.Max(minPos, Math.Min(maxPos, rawPos));
            }

            RenderSpeedCurveCanvas();
            ReparseEditorScore();
        }

        private void SpeedCurveCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_draggingCurveNodeIdx >= 0)
            {
                _draggingCurveNodeIdx = -1;
                if (SpeedCurveCanvas != null) SpeedCurveCanvas.ReleaseMouseCapture();
                RenderSpeedCurveCanvas();
                ReparseEditorScore();
                if (_config != null) ConfigStore.Save(_config);
            }
        }

        private void SettingsControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;

            _config.Settings.LoopPlayback = (ChkLoop.IsChecked == true);
            _config.Settings.KeepMouseModifierHeld = (ChkKeepMouseHeld.IsChecked == true);
            _config.Settings.MidiImportKeepChords = (ChkMidiKeepChords.IsChecked == true);
            _config.Settings.HumanizePlayback = (ChkHumanizePlayback.IsChecked == true);
            _config.Settings.LightweightHotkeyMode = (ChkLightweightHotkeys.IsChecked == true);
            _config.Settings.MouseMode = Math.Max(0, CmbMouseMode.SelectedIndex);
            _config.Settings.HighOneMode = Math.Max(0, CmbHighOneMode.SelectedIndex);
            _config.Settings.PressStyle = Math.Max(0, CmbPressStyle.SelectedIndex);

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
            if (CmbSpeedDownHotkey.SelectedItem != null) _config.KeyBindings.SpeedDownHotkey = CmbSpeedDownHotkey.SelectedItem.ToString();
            if (CmbSpeedUpHotkey.SelectedItem != null) _config.KeyBindings.SpeedUpHotkey = CmbSpeedUpHotkey.SelectedItem.ToString();
            _config.KeyBindings.EscEmergencyStop = (ChkEscStop.IsChecked == true);
            _config.Settings.AutoPauseOnFocusChange = (ChkAutoPauseFocus.IsChecked == true);
            _config.Settings.MinimizeToTrayOnClose = (ChkMinimizeToTray.IsChecked == true);
            _config.Settings.AutoCheckUpdates = (ChkAutoCheckUpdate.IsChecked == true);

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
            if (TxtChordRollMs != null && int.TryParse(TxtChordRollMs.Text.Trim(), out iv) && iv >= 10 && iv <= 120) _config.Settings.ChordRollMs = iv;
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

        private void SldHudOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoadingUi || _config == null) return;
            double op = Math.Round(SldHudOpacity.Value, 2);
            _config.Settings.HudOpacity = op;
            TxtHudOpacityLabel.Text = string.Format("悬浮条透明度 {0}%", (int)Math.Round(op * 100));
            if (_hudWindow != null) _hudWindow.SetHudOpacity(op);
            ConfigStore.Save(_config);
        }

        private void ChkHudClickThrough_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _config == null) return;
            bool ct = (ChkHudClickThrough.IsChecked == true);
            _config.Settings.HudClickThrough = ct;
            UpdateTopUnlockButtonVisibility();
            if (_hudWindow != null) _hudWindow.SetClickThrough(ct);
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
                    _hudWindow.ClickThroughToggled += delegate (bool ct)
                    {
                        _isLoadingUi = true;
                        ChkHudClickThrough.IsChecked = ct;
                        _config.Settings.HudClickThrough = ct;
                        _isLoadingUi = false;
                        UpdateTopUnlockButtonVisibility();
                        ConfigStore.Save(_config);
                        if (ct)
                        {
                            TxtPlaybackBanner.Text = "🔒 悬浮条已开启穿透：按住 Alt 可直接点[透]/拖动/关闭，或点右上角「🔓 解除穿透」";
                            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                        }
                        else
                        {
                            TxtPlaybackBanner.Text = "✓ 已解除悬浮条鼠标穿透锁定";
                            TxtPlaybackBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                        }
                    };
                    _hudWindow.SeekRequested += delegate (double ratio)
                    {
                        PerformSeekByRatio(ratio);
                    };
                    _hudWindow.PositionChanged += delegate (double left, double top)
                    {
                        _config.Settings.HudLeft = left;
                        _config.Settings.HudTop = top;
                        ConfigStore.Save(_config);
                    };
                }
                _hudWindow.RestorePosition(_config.Settings.HudLeft, _config.Settings.HudTop);
                _hudWindow.SetHudOpacity(_config.Settings.HudOpacity);
                _hudWindow.SetClickThrough(_config.Settings.HudClickThrough);
                _hudWindow.SetObsDwmHide(_config.Settings.ObsDwmHideHud);
                _hudWindow.UpdateHotkeyHint(
                    _config.KeyBindings.PlayPauseHotkey,
                    _config.KeyBindings.StopHotkey,
                    _config.KeyBindings.PrevSongHotkey,
                    _config.KeyBindings.NextSongHotkey,
                    _config.KeyBindings.ToggleHudHotkey);
                _hudWindow.SyncSongs(_displayedSongs, _selectedSong != null ? _selectedSong.Id : "");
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
            if (_hotkeys == null || _config == null) return;
            _hotkeys.SetLightweightMode(_config.Settings.LightweightHotkeyMode);
            _hotkeys.UpdateHotkeys(
                _config.KeyBindings.PlayPauseHotkey,
                _config.KeyBindings.StopHotkey,
                _config.KeyBindings.PrevSongHotkey,
                _config.KeyBindings.NextSongHotkey,
                _config.KeyBindings.ToggleHudHotkey,
                _config.KeyBindings.SpeedDownHotkey,
                _config.KeyBindings.SpeedUpHotkey,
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

            if (!_isRealExit && _config != null && _config.Settings.MinimizeToTrayOnClose && _trayIcon != null)
            {
                e.Cancel = true;
                Hide();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    try
                    {
                        _trayIcon.ShowBalloonTip(
                            2200,
                            "韵律笛手已最小化到系统托盘",
                            string.Format("游戏内按 {0} 开始/暂停，{1} 显隐悬浮条；右键托盘图标可完全退出。",
                                _config.KeyBindings.PlayPauseHotkey, _config.KeyBindings.ToggleHudHotkey),
                            System.Windows.Forms.ToolTipIcon.Info);
                    }
                    catch { }
                }
                return;
            }

            App.WakeRequested -= App_WakeRequested;
            DisposeSystemTray();
            _engine.Dispose();
            _hotkeys.Dispose();
            if (_hudWindow != null)
            {
                _hudWindow.Close();
            }
        }
    }
}
