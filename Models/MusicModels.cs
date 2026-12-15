using System;
using System.Collections.Generic;

namespace AutoInstrumentPlayer.Models
{
    public enum MouseModifierMode
    {
        Hold = 0,   // Hold LMB/MMB/RMB while pressing note key (default for game flute)
        Toggle = 1  // Click to toggle modifier state
    }

    public enum HighOneStrategy
    {
        AutoSmart = 0, // Use ',' when standalone/normal context, LMB+Z when inside high-octave run
        PreferComma = 1,
        AlwaysLeftMouseZ = 2
    }

    public enum NotePressStyle
    {
        Sustain = 0, // Hold key for a proportion of note duration (natural for flute/wind instruments)
        Tap = 1      // Fixed crisp tap duration (good for plucked/percussion instruments)
    }

    public enum PlaybackMode
    {
        LiveGameInput = 0, // Sends real Win32 SendInput keyboard + mouse events
        AudioPreview = 1   // Plays Windows GM Flute audio only (no keyboard/mouse input)
    }

    public enum PlaybackState
    {
        Stopped = 0,
        Playing = 1,
        Paused = 2
    }

    public class NotePitch
    {
        public int Degree;      // 1..7 (0 = rest)
        public int Octave;      // -1 (low), 0 (mid), +1 (high), +2 (double-high 1 only)
        public int Accidental;  // 0 (natural), +1 (sharp #)

        public bool IsRest
        {
            get { return Degree == 0; }
        }

        public int ToMidiNote()
        {
            if (IsRest) return -1;
            int[] majorOffsets = { 0, 0, 2, 4, 5, 7, 9, 11 };
            int baseMidi = 60 + (Octave * 12) + majorOffsets[Degree] + Accidental;
            return baseMidi;
        }

        public string ToDisplaySymbol()
        {
            if (IsRest) return "0";
            string acc = Accidental > 0 ? "#" : "";
            string oct = "";
            if (Octave == -1) oct = "̣";
            else if (Octave == 1) oct = "̇";
            else if (Octave >= 2) oct = "̈";
            return acc + Degree.ToString() + oct;
        }

        public string ToAsciiToken()
        {
            if (IsRest) return "0";
            string prefix = "";
            if (Octave == -1) prefix = "-";
            else if (Octave == 1) prefix = "+";
            else if (Octave >= 2) prefix = "++";
            string acc = Accidental > 0 ? "#" : "";
            return prefix + acc + Degree.ToString();
        }
    }

    public class ScoreEvent
    {
        public int Index;
        public List<NotePitch> Notes;
        public double Beats;
        public double StartBeat;
        public string RawToken;
        public int LineNumber;
        public string LyricLine;

        public ScoreEvent()
        {
            Notes = new List<NotePitch>();
            Beats = 1.0;
        }

        public bool IsRest
        {
            get { return Notes.Count == 0 || (Notes.Count == 1 && Notes[0].IsRest); }
        }

        public string GetDisplayLabel()
        {
            if (IsRest) return "休止";
            if (Notes.Count == 1) return Notes[0].ToDisplaySymbol();
            List<string> parts = new List<string>();
            for (int i = 0; i < Notes.Count; i++)
            {
                parts.Add(Notes[i].ToDisplaySymbol());
            }
            return "(" + string.Join(" ", parts.ToArray()) + ")";
        }
    }

    public class KeyActionPlan
    {
        public int KeySlotIndex; // 0..7 => Z, X, C, V, B, N, M, Comma
        public ushort VirtualKey;
        public string KeyLabel;
        public bool NeedLeftMouse;   // 升调
        public bool NeedMiddleMouse; // 半音
        public bool NeedRightMouse;  // 降调
        public NotePitch Pitch;
    }

    public class ParsedScore
    {
        public string Title;
        public int Bpm;
        public List<ScoreEvent> Events;
        public List<string> Warnings;
        public double TotalBeats;

        public ParsedScore()
        {
            Title = "";
            Bpm = 80;
            Events = new List<ScoreEvent>();
            Warnings = new List<string>();
        }
    }

    public class SongEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Category { get; set; }
        public int Bpm { get; set; }
        public string ScoreText { get; set; }
        public string Notes { get; set; }
        public bool IsFavorite { get; set; }
        public string Folder { get; set; }

        public string StarGlyph
        {
            get { return IsFavorite ? "★" : "☆"; }
        }

        public string BadgeText
        {
            get { return !string.IsNullOrEmpty(Folder) ? ("📁 " + Folder) : (Category ?? "自定义"); }
        }

        public SongEntry()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = "未命名曲谱";
            Category = "自定义";
            Bpm = 80;
            ScoreText = "";
            Notes = "";
            Folder = "";
        }
    }

    public class KeyBindingConfig
    {
        // Default matches the exact game UI: Z X C V B N M ,
        public string[] NoteKeys { get; set; }
        public string PlayPauseHotkey { get; set; }
        public string StopHotkey { get; set; }
        public string PrevSongHotkey { get; set; }
        public string NextSongHotkey { get; set; }
        public string ToggleHudHotkey { get; set; }
        public string SpeedDownHotkey { get; set; }
        public string SpeedUpHotkey { get; set; }
        public bool EscEmergencyStop { get; set; }

        public KeyBindingConfig()
        {
            NoteKeys = new string[] { "Z", "X", "C", "V", "B", "N", "M", "," };
            PlayPauseHotkey = "F9";
            StopHotkey = "F10";
            PrevSongHotkey = "F7";
            NextSongHotkey = "F8";
            ToggleHudHotkey = "F6";
            SpeedDownHotkey = "F11";
            SpeedUpHotkey = "F12";
            EscEmergencyStop = true;
        }
    }

    public class PlaybackSettings
    {
        public double SpeedMultiplier { get; set; }
        public int CountdownMs { get; set; }
        public int ModifierLeadMs { get; set; }
        public int ModifierTailMs { get; set; }
        public int TapHoldMs { get; set; }
        public int ChordRollMs { get; set; }
        public double SustainRatio { get; set; }
        public int MinReleaseGapMs { get; set; }
        public bool KeepMouseModifierHeld { get; set; }
        public bool MidiImportKeepChords { get; set; }
        public bool HumanizePlayback { get; set; }
        public bool LightweightHotkeyMode { get; set; }
        public bool LoopPlayback { get; set; }
        public int MouseMode { get; set; }        // MouseModifierMode
        public int PressStyle { get; set; }       // NotePressStyle
        public int HighOneMode { get; set; }      // HighOneStrategy
        public int PreviewInstrument { get; set; } // General MIDI program: 73 = Flute
        public bool ShowFloatingHud { get; set; }
        public bool ObsDwmHideHud { get; set; }    // Opt-in WDA_EXCLUDEFROMCAPTURE (OBS/Screenshot only; conflicts with NVIDIA ShadowPlay DRM check)
        public bool AlwaysOnTop { get; set; }
        public bool MinimizeToTrayOnClose { get; set; }
        public bool AutoCheckUpdates { get; set; }
        public bool AutoPauseOnFocusChange { get; set; }
        public bool HudClickThrough { get; set; }
        public double HudOpacity { get; set; }
        public double HudLeft { get; set; }
        public double HudTop { get; set; }

        public PlaybackSettings()
        {
            SpeedMultiplier = 1.0;
            CountdownMs = 600;
            ModifierLeadMs = 18;
            ModifierTailMs = 15;
            TapHoldMs = 45;
            ChordRollMs = 28;
            SustainRatio = 0.82;
            MinReleaseGapMs = 24;
            KeepMouseModifierHeld = true;
            MidiImportKeepChords = true;
            HumanizePlayback = false;
            LightweightHotkeyMode = false;
            LoopPlayback = false;
            MouseMode = (int)MouseModifierMode.Hold;
            PressStyle = (int)NotePressStyle.Sustain;
            HighOneMode = (int)HighOneStrategy.AutoSmart;
            PreviewInstrument = 73; // GM Flute
            ShowFloatingHud = false;
            ObsDwmHideHud = false;
            AlwaysOnTop = false;
            MinimizeToTrayOnClose = true;
            AutoCheckUpdates = true;
            AutoPauseOnFocusChange = false;
            HudClickThrough = false;
            HudOpacity = 0.94;
            HudLeft = -1;
            HudTop = 24;
        }
    }

    public class AppConfig
    {
        public KeyBindingConfig KeyBindings { get; set; }
        public PlaybackSettings Settings { get; set; }
        public List<SongEntry> Songs { get; set; }
        public List<string> Folders { get; set; }
        public List<string> DeletedPresetIds { get; set; }
        public string SelectedSongId { get; set; }

        public AppConfig()
        {
            KeyBindings = new KeyBindingConfig();
            Settings = new PlaybackSettings();
            Songs = new List<SongEntry>();
            Folders = new List<string>();
            DeletedPresetIds = new List<string>();
            SelectedSongId = "";
        }
    }

    public class PlaybackStatusSnapshot
    {
        public PlaybackState State;
        public PlaybackMode Mode;
        public string SongName;
        public int CurrentEventIndex;
        public int TotalEvents;
        public double ProgressRatio;
        public string CurrentNoteDisplay;
        public string UpcomingNotesDisplay;
        public string CurrentLyric;
        public bool LeftMouseDown;
        public bool MiddleMouseDown;
        public bool RightMouseDown;
        public List<int> ActiveKeySlots;
        public int CountdownRemainingMs;
        public int EffectiveBpm;

        public PlaybackStatusSnapshot()
        {
            SongName = "";
            CurrentNoteDisplay = "-";
            UpcomingNotesDisplay = "";
            CurrentLyric = "";
            ActiveKeySlots = new List<int>();
        }
    }

    public class SongPackBundle
    {
        public string PackName { get; set; }
        public string Version { get; set; }
        public List<SongEntry> Songs { get; set; }

        public SongPackBundle()
        {
            PackName = "韵律笛手歌单包";
            Version = "2.0.0";
            Songs = new List<SongEntry>();
        }
    }
}
