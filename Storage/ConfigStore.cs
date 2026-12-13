using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Storage
{
    public static class ConfigStore
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };

        public static string GetDataDirectory()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string portableDir = Path.Combine(exeDir, "data");
            try
            {
                Directory.CreateDirectory(portableDir);
                return portableDir;
            }
            catch
            {
                string appData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AutoInstrumentPlayer");
                Directory.CreateDirectory(appData);
                return appData;
            }
        }

        public static string GetConfigFilePath()
        {
            return Path.Combine(GetDataDirectory(), "config.json");
        }

        public static AppConfig Load()
        {
            string path = GetConfigFilePath();
            AppConfig config = null;

            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    config = Serializer.Deserialize<AppConfig>(json);
                }
                catch
                {
                    config = null;
                }
            }

            if (config == null)
            {
                config = new AppConfig();
            }

            if (config.KeyBindings == null) config.KeyBindings = new KeyBindingConfig();
            if (string.IsNullOrWhiteSpace(config.KeyBindings.ToggleHudHotkey))
            {
                config.KeyBindings.ToggleHudHotkey = "F6";
            }
            if (config.KeyBindings.NoteKeys == null || config.KeyBindings.NoteKeys.Length != 8)
            {
                config.KeyBindings.NoteKeys = new string[] { "Z", "X", "C", "V", "B", "N", "M", "," };
            }
            if (config.Settings == null) config.Settings = new PlaybackSettings();
            if (config.Settings.SuonaBottomY <= 0 && config.Settings.SuonaTopY <= 0)
            {
                config.Settings.SuonaTopX = 1480;
                config.Settings.SuonaTopY = 240;
                config.Settings.SuonaBottomX = 1480;
                config.Settings.SuonaBottomY = 760;
                config.Settings.SuonaRelativePxPerSemitone = 22;
                config.Settings.SuonaSlideSteps = 6;
                config.Settings.SuonaHoldAcrossNotes = true;
                config.Settings.SuonaAutoFitOctave = true;
            }
            if (config.Settings.SuonaRelativePxPerSemitone <= 0) config.Settings.SuonaRelativePxPerSemitone = 22;
            if (config.Settings.SuonaSlideSteps <= 0) config.Settings.SuonaSlideSteps = 6;
            if (config.Songs == null || config.Songs.Count == 0)
            {
                config.Songs = PresetSongs.GetDefaultSongs();
                config.SelectedSongId = config.Songs[0].Id;
                Save(config);
            }
            else if (string.IsNullOrEmpty(config.SelectedSongId))
            {
                config.SelectedSongId = config.Songs[0].Id;
            }

            // Self-heal & sync any newly added built-in presets into existing user config
            bool healed = RepairCorruptedPresets(config);
            bool synced = EnsureNewBuiltinPresets(config);
            if (healed || synced)
            {
                Save(config);
            }

            return config;
        }

        private static bool EnsureNewBuiltinPresets(AppConfig config)
        {
            List<SongEntry> defaults = PresetSongs.GetDefaultSongs();
            bool added = false;
            int insertPos = 0;

            for (int i = 0; i < defaults.Count; i++)
            {
                SongEntry def = defaults[i];
                if (string.IsNullOrEmpty(def.Id) || !def.Id.StartsWith("preset-")) continue;

                int existingIdx = -1;
                for (int j = 0; j < config.Songs.Count; j++)
                {
                    if (config.Songs[j].Id == def.Id)
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    insertPos = Math.Max(insertPos, existingIdx + 1);
                }
                else
                {
                    int pos = Math.Min(insertPos, config.Songs.Count);
                    config.Songs.Insert(pos, def);
                    insertPos = pos + 1;
                    added = true;
                }
            }
            return added;
        }

        private static bool RepairCorruptedPresets(AppConfig config)
        {
            List<SongEntry> defaults = PresetSongs.GetDefaultSongs();
            string lantingHeader = "// 《兰亭序》副歌";
            bool changed = false;

            for (int i = 0; i < config.Songs.Count; i++)
            {
                SongEntry cur = config.Songs[i];
                if (cur == null || string.IsNullOrEmpty(cur.Id) || cur.Id == "preset-lantingxu") continue;
                if (!cur.Id.StartsWith("preset-")) continue;

                if (cur.ScoreText != null && cur.ScoreText.TrimStart().StartsWith(lantingHeader))
                {
                    for (int j = 0; j < defaults.Count; j++)
                    {
                        if (defaults[j].Id == cur.Id)
                        {
                            cur.ScoreText = defaults[j].ScoreText;
                            cur.Bpm = defaults[j].Bpm;
                            cur.Notes = defaults[j].Notes;
                            changed = true;
                            break;
                        }
                    }
                }
            }
            return changed;
        }

        public static void Save(AppConfig config)
        {
            if (config == null) return;
            try
            {
                string path = GetConfigFilePath();
                string json = Serializer.Serialize(config);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch
            {
                // Non-fatal persistence error
            }
        }

        public static void ExportSongJson(SongEntry song, string filePath)
        {
            string json = Serializer.Serialize(song);
            File.WriteAllText(filePath, json, Encoding.UTF8);
        }

        public static SongEntry ImportSongJson(string filePath)
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            SongEntry song = Serializer.Deserialize<SongEntry>(json);
            if (song == null || string.IsNullOrEmpty(song.ScoreText))
            {
                throw new InvalidDataException("JSON 文件格式无效或曲谱内容为空。");
            }
            song.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(song.Name))
            {
                song.Name = Path.GetFileNameWithoutExtension(filePath);
            }
            if (song.Bpm < 20 || song.Bpm > 360) song.Bpm = 80;
            return song;
        }
    }
}
