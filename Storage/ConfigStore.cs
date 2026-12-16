using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Storage
{
    public static class ConfigStore
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = 20 * 1024 * 1024 };
        private static readonly object FileLock = new object();
        public static string LastSaveError { get; private set; }

        /// <summary>
        /// Always store user config & imported songs in %AppData%\AutoInstrumentPlayer so data NEVER gets lost
        /// when running from a ZIP/Temp folder, moving the .exe between Desktop/Downloads, upgrading versions,
        /// or switching between normal and Administrator mode.
        /// </summary>
        public static string GetDataDirectory()
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AutoInstrumentPlayer");
            try
            {
                Directory.CreateDirectory(appData);
                return appData;
            }
            catch
            {
                string localData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AutoInstrumentPlayer");
                Directory.CreateDirectory(localData);
                return localData;
            }
        }

        public static string GetConfigFilePath()
        {
            return Path.Combine(GetDataDirectory(), "config.json");
        }

        public static string GetBackupFilePath()
        {
            return Path.Combine(GetDataDirectory(), "config.backup.json");
        }

        private static string GetLocalFallbackConfigPath()
        {
            try
            {
                string localData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AutoInstrumentPlayer");
                return Path.Combine(localData, "config.json");
            }
            catch
            {
                return null;
            }
        }

        private static string GetLegacyPortableConfigPath()
        {
            try
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                return Path.Combine(Path.Combine(exeDir, "data"), "config.json");
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPortableMirrorSafeDir(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string low = path.ToLowerInvariant();
            if (low.Contains("\\temp\\") || low.Contains("\\tmp\\") || low.Contains("\\inetcache\\") ||
                low.Contains("\\program files") || low.Contains("\\windows\\"))
            {
                return false;
            }
            return true;
        }

        private static AppConfig TryReadConfigFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return Serializer.Deserialize<AppConfig>(json);
            }
            catch
            {
                return null;
            }
        }

        public static AppConfig Load()
        {
            lock (FileLock)
            {
                string primaryPath = GetConfigFilePath();
                string tmpPath = primaryPath + ".tmp";
                string backupPath = GetBackupFilePath();
                string localFallbackPath = GetLocalFallbackConfigPath();
                string legacyPath = GetLegacyPortableConfigPath();

                AppConfig config = TryReadConfigFile(primaryPath);
                bool recoveredOrMigrated = false;

                // 1. If primary config is missing or corrupted (e.g. AV lock or abrupt power loss),
                //    recover from whichever of .tmp / .backup / LocalAppData is valid!
                if (config == null)
                {
                    config = TryReadConfigFile(tmpPath);
                    if (config != null) recoveredOrMigrated = true;
                }
                if (config == null)
                {
                    config = TryReadConfigFile(backupPath);
                    if (config != null) recoveredOrMigrated = true;
                }
                if (config == null && !string.Equals(localFallbackPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                {
                    config = TryReadConfigFile(localFallbackPath);
                    if (config != null) recoveredOrMigrated = true;
                }

                // 2. Also merge custom songs from LocalAppData mirror or portable exeDir\data\config.json
                //    (protects users who switch between Normal User and separate Administrator Windows accounts!)
                if (!string.Equals(localFallbackPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                {
                    AppConfig localMirror = TryReadConfigFile(localFallbackPath);
                    if (config != null && localMirror != null && localMirror.Songs != null)
                    {
                        if (MergeCustomSongs(config, localMirror)) recoveredOrMigrated = true;
                    }
                }

                AppConfig legacyConfig = TryReadConfigFile(legacyPath);
                if (config == null && legacyConfig != null)
                {
                    config = legacyConfig;
                    recoveredOrMigrated = true;
                }
                else if (config != null && legacyConfig != null && legacyConfig.Songs != null)
                {
                    if (MergeCustomSongs(config, legacyConfig))
                    {
                        recoveredOrMigrated = true;
                    }
                }

                if (config == null)
                {
                    config = new AppConfig();
                    recoveredOrMigrated = true;
                }

                if (config.KeyBindings == null) config.KeyBindings = new KeyBindingConfig();
                if (string.IsNullOrWhiteSpace(config.KeyBindings.ToggleHudHotkey))
                {
                    config.KeyBindings.ToggleHudHotkey = "F6";
                }
                if (string.IsNullOrWhiteSpace(config.KeyBindings.SpeedDownHotkey))
                {
                    config.KeyBindings.SpeedDownHotkey = "F11";
                }
                if (string.IsNullOrWhiteSpace(config.KeyBindings.SpeedUpHotkey))
                {
                    config.KeyBindings.SpeedUpHotkey = "F12";
                }
                if (config.KeyBindings.NoteKeys == null || config.KeyBindings.NoteKeys.Length != 8)
                {
                    config.KeyBindings.NoteKeys = new string[] { "Z", "X", "C", "V", "B", "N", "M", "," };
                }
                if (config.Settings == null) config.Settings = new PlaybackSettings();
                // Never start trapped in click-through mode across restarts
                config.Settings.HudClickThrough = false;
                if (config.Settings.ChordRollMs < 10 || config.Settings.ChordRollMs > 120)
                {
                    config.Settings.ChordRollMs = 28;
                }
                if (config.Settings.HudOpacity < 0.35 || config.Settings.HudOpacity > 1.0)
                {
                    config.Settings.HudOpacity = 0.94;
                }
                config.Settings.ActiveSpeedCurve = SpeedCurveHelper.NormalizeCurve(config.Settings.ActiveSpeedCurve);
                if (config.DeletedPresetIds == null) config.DeletedPresetIds = new List<string>();
                if (config.Songs == null) config.Songs = new List<SongEntry>();

                if (config.Songs.Count == 0 && config.DeletedPresetIds.Count == 0)
                {
                    config.Songs = PresetSongs.GetDefaultSongs();
                    config.SelectedSongId = config.Songs[0].Id;
                    recoveredOrMigrated = true;
                }
                else if (string.IsNullOrEmpty(config.SelectedSongId) && config.Songs.Count > 0)
                {
                    config.SelectedSongId = config.Songs[0].Id;
                }

                if (config.Folders == null) config.Folders = new List<string>();
                for (int i = 0; i < config.Songs.Count; i++)
                {
                    config.Songs[i].SpeedCurve = SpeedCurveHelper.NormalizeCurve(config.Songs[i].SpeedCurve);
                    string f = config.Songs[i].Folder;
                    if (!string.IsNullOrWhiteSpace(f) && !config.Folders.Contains(f))
                    {
                        config.Folders.Add(f);
                    }
                }

                bool healed = RepairCorruptedPresets(config);
                bool synced = EnsureNewBuiltinPresets(config);
                bool deduped = DeduplicateSongs(config);
                if (recoveredOrMigrated || healed || synced || deduped || !File.Exists(primaryPath))
                {
                    Save(config);
                }

                return config;
            }
        }

        public static string NormalizeTitleForDedup(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string s = name.Trim().ToLowerInvariant();
            s = s.Replace("（", "(").Replace("）", ")").Replace("《", "").Replace("》", "");
            if (s.EndsWith("-韵律笛手")) s = s.Substring(0, s.Length - 5);

            // Only strip known safe parenthetical qualifiers like "(副歌)", "(MIDI导入)", "(串烧)", "(黑人抬棺)";
            // NEVER strip numeric suffixes like "(1)", "(2)" so distinct batch-imported files aren't merged!
            int openParen = s.IndexOf('(');
            int closeParen = openParen > 0 ? s.IndexOf(')', openParen + 1) : -1;
            if (openParen > 0 && closeParen > openParen)
            {
                string inside = s.Substring(openParen + 1, closeParen - openParen - 1).Trim();
                string before = s.Substring(0, openParen).Trim();
                bool isKnownQualifier = inside.Contains("副歌") || inside.Contains("midi") || inside.Contains("参考图") ||
                                        inside.Contains("完整") || inside.Contains("原版") || inside.Contains("串烧") ||
                                        inside.Contains("黑人抬棺") || inside.Contains("笛子") || inside.Contains("钢琴") ||
                                        inside.Contains("高潮") || inside.Contains("精选");
                if (isKnownQualifier && before.Length >= 2)
                {
                    s = before;
                }
            }

            // Remove spaces and punctuation separators for robust fuzzy match ("一眼万年×我还想他" == "一眼万年 x 我还想他")
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || c == '-' || c == '_' || c == '·' || c == '、' || c == '—') continue;
                if (c == '×' || c == 'X') c = 'x';
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static string NormalizeScoreForDedup(string scoreText)
        {
            if (string.IsNullOrWhiteSpace(scoreText)) return "";
            string[] lines = scoreText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("//") || line.StartsWith(";") || line.StartsWith("@")) continue;
                for (int c = 0; c < line.Length; c++)
                {
                    char ch = line[c];
                    if (!char.IsWhiteSpace(ch) && ch != '|') sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        public static bool IsDuplicateSong(SongEntry a, SongEntry b)
        {
            if (a == null || b == null) return false;
            if (!string.IsNullOrEmpty(a.Id) && a.Id == b.Id) return true;

            string titleA = NormalizeTitleForDedup(a.Name);
            string titleB = NormalizeTitleForDedup(b.Name);
            if (!string.IsNullOrEmpty(titleA) && titleA == titleB) return true;

            string bodyA = NormalizeScoreForDedup(a.ScoreText);
            string bodyB = NormalizeScoreForDedup(b.ScoreText);
            if (bodyA.Length >= 16 && bodyA == bodyB) return true;

            return false;
        }

        /// <summary>
        /// Consolidates duplicate songs (e.g., when a user previously imported a song manually
        /// and a newer app version also adds it as a built-in preset), preserving favorite stars.
        /// </summary>
        public static bool DeduplicateSongs(AppConfig config)
        {
            if (config == null || config.Songs == null || config.Songs.Count <= 1) return false;

            List<SongEntry> unique = new List<SongEntry>();
            bool changed = false;

            for (int i = 0; i < config.Songs.Count; i++)
            {
                SongEntry cur = config.Songs[i];
                if (cur == null) { changed = true; continue; }

                int dupIdx = -1;
                for (int j = 0; j < unique.Count; j++)
                {
                    if (IsDuplicateSong(unique[j], cur))
                    {
                        dupIdx = j;
                        break;
                    }
                }

                if (dupIdx < 0)
                {
                    unique.Add(cur);
                }
                else
                {
                    changed = true;
                    SongEntry kept = unique[dupIdx];
                    bool keptIsPreset = !string.IsNullOrEmpty(kept.Id) && kept.Id.StartsWith("preset-");
                    bool curIsPreset = !string.IsNullOrEmpty(cur.Id) && cur.Id.StartsWith("preset-");

                    // Prefer built-in preset record over an older manual duplicate so future preset updates stay synced,
                    // while preserving favorite star & selection!
                    if (!keptIsPreset && curIsPreset)
                    {
                        cur.IsFavorite = cur.IsFavorite || kept.IsFavorite;
                        if (config.SelectedSongId == kept.Id) config.SelectedSongId = cur.Id;
                        unique[dupIdx] = cur;
                    }
                    else
                    {
                        kept.IsFavorite = kept.IsFavorite || cur.IsFavorite;
                        if (config.SelectedSongId == cur.Id) config.SelectedSongId = kept.Id;
                    }
                }
            }

            if (changed)
            {
                config.Songs = unique;
            }
            return changed;
        }

        private static bool MergeCustomSongs(AppConfig target, AppConfig source)
        {
            if (target == null || source == null || source.Songs == null) return false;
            if (target.Songs == null) target.Songs = new List<SongEntry>();

            bool added = false;
            for (int i = 0; i < source.Songs.Count; i++)
            {
                SongEntry s = source.Songs[i];
                if (s == null || string.IsNullOrEmpty(s.Id)) continue;
                if (s.Id.StartsWith("preset-")) continue;

                bool exists = false;
                for (int j = 0; j < target.Songs.Count; j++)
                {
                    if (IsDuplicateSong(target.Songs[j], s))
                    {
                        target.Songs[j].IsFavorite = target.Songs[j].IsFavorite || s.IsFavorite;
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    target.Songs.Insert(0, s);
                    added = true;
                }
            }
            return added;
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

                // Respect built-in songs explicitly deleted by the user (only restored when clicking "恢复内置曲")
                if (config.DeletedPresetIds != null && config.DeletedPresetIds.Contains(def.Id)) continue;

                int existingIdx = -1;
                for (int j = 0; j < config.Songs.Count; j++)
                {
                    if (IsDuplicateSong(config.Songs[j], def))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    // If user had manually imported this exact song earlier, upgrade it in-place to the built-in preset ID without creating a duplicate!
                    SongEntry existing = config.Songs[existingIdx];
                    if (existing.Id != def.Id)
                    {
                        def.IsFavorite = existing.IsFavorite;
                        if (config.SelectedSongId == existing.Id) config.SelectedSongId = def.Id;
                        config.Songs[existingIdx] = def;
                        added = true;
                    }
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

        /// <summary>
        /// Bulletproof crash-safe save:
        /// 1. Writes with WriteThrough + retries File.Replace (handles 360/Huorong/Defender brief AV scan locks).
        /// 2. NEVER deletes config.json before move succeeds; falls back to direct WriteThrough overwrite if File.Replace is blocked.
        /// 3. Falls back to %LocalAppData% if %AppData% is blocked, AND syncs a quiet portable mirror in exeDir\data\config.json
        ///    (when not in Temp/Program Files) so switching between Normal User and a separate Admin account preserves songs!
        /// </summary>
        public static bool Save(AppConfig config)
        {
            if (config == null) return false;
            lock (FileLock)
            {
                LastSaveError = "";
                byte[] bytes;
                try
                {
                    string json = Serializer.Serialize(config);
                    bytes = Encoding.UTF8.GetBytes(json);
                }
                catch (Exception ex)
                {
                    LastSaveError = "序列化曲谱失败: " + ex.Message;
                    return false;
                }

                bool savedPrimary = false;
                string primaryErr = "";
                try
                {
                    string dir = GetDataDirectory();
                    string path = Path.Combine(dir, "config.json");
                    savedPrimary = WriteBytesSafely(path, bytes, out primaryErr);
                }
                catch (Exception ex)
                {
                    primaryErr = ex.Message;
                }

                // Secondary fallback if Roaming AppData was blocked by AV / permissions
                bool savedFallback = false;
                string fallbackErr = "";
                if (!savedPrimary)
                {
                    string localPath = GetLocalFallbackConfigPath();
                    if (!string.IsNullOrEmpty(localPath))
                    {
                        savedFallback = WriteBytesSafely(localPath, bytes, out fallbackErr);
                    }
                }

                // Quiet cross-account mirror in exeDir\data\config.json when running from a normal user folder (e.g. Desktop / D:\)
                bool savedMirror = false;
                string mirrorErr = "";
                string portablePath = GetLegacyPortableConfigPath();
                if (IsPortableMirrorSafeDir(portablePath))
                {
                    savedMirror = WriteBytesSafely(portablePath, bytes, out mirrorErr);
                }

                if (savedPrimary || savedFallback || savedMirror)
                {
                    return true;
                }

                LastSaveError = string.Format("无法写入曲谱配置（可能被杀毒软件/文件夹权限拦截）：{0}",
                    !string.IsNullOrEmpty(primaryErr) ? primaryErr : fallbackErr);
                return false;
            }
        }

        private static bool WriteBytesSafely(string targetPath, byte[] bytes, out string error)
        {
            error = "";
            try
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string tmpPath = targetPath + ".tmp";
                string backupPath = Path.Combine(dir, "config.backup.json");

                using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }

                // Retry atomic replace up to 4 times (antivirus scanners often hold a 20-120ms lock on freshly created .tmp files)
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        if (File.Exists(targetPath))
                        {
                            File.Replace(tmpPath, targetPath, backupPath, true);
                        }
                        else
                        {
                            File.Move(tmpPath, targetPath);
                            try { File.Copy(targetPath, backupPath, true); } catch { }
                        }
                        return true;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(65);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Thread.Sleep(65);
                    }
                }

                // Safe fallback: NEVER delete targetPath first! Back up existing file, then overwrite in-place with WriteThrough.
                if (File.Exists(targetPath))
                {
                    try { File.Copy(targetPath, backupPath, true); } catch { }
                }
                using (FileStream fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static void ExportSongJson(SongEntry song, string filePath)
        {
            string json = Serializer.Serialize(song);
            File.WriteAllText(filePath, json, Encoding.UTF8);
        }

        public static void ExportSongPackJson(List<SongEntry> songs, string packName, string filePath)
        {
            SongPackBundle pack = new SongPackBundle();
            pack.PackName = string.IsNullOrWhiteSpace(packName) ? "韵律笛手歌单包" : packName;
            pack.Version = AutoInstrumentPlayer.Engine.UpdateChecker.CurrentVersion;
            pack.Songs = songs ?? new List<SongEntry>();
            string json = Serializer.Serialize(pack);
            File.WriteAllText(filePath, json, Encoding.UTF8);
        }

        public static List<SongEntry> ImportSongsFromJson(string filePath)
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            List<SongEntry> results = new List<SongEntry>();

            // First try SongPackBundle (multi-song playlist pack)
            try
            {
                SongPackBundle pack = Serializer.Deserialize<SongPackBundle>(json);
                if (pack != null && pack.Songs != null && pack.Songs.Count > 0)
                {
                    for (int i = 0; i < pack.Songs.Count; i++)
                    {
                        SongEntry s = pack.Songs[i];
                        if (s == null || string.IsNullOrWhiteSpace(s.ScoreText)) continue;
                        s.Id = Guid.NewGuid().ToString("N");
                        if (string.IsNullOrWhiteSpace(s.Name)) s.Name = "导入曲谱 " + (i + 1);
                        if (string.IsNullOrWhiteSpace(s.Category)) s.Category = "歌单导入";
                        if (s.Bpm < 20 || s.Bpm > 360) s.Bpm = 80;
                        results.Add(s);
                    }
                    if (results.Count > 0) return results;
                }
            }
            catch { }

            // Fallback: single SongEntry JSON
            SongEntry single = Serializer.Deserialize<SongEntry>(json);
            if (single == null || string.IsNullOrEmpty(single.ScoreText))
            {
                throw new InvalidDataException("JSON 文件格式无效或曲谱内容为空。");
            }
            single.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(single.Name))
            {
                single.Name = Path.GetFileNameWithoutExtension(filePath);
            }
            if (single.Bpm < 20 || single.Bpm > 360) single.Bpm = 80;
            results.Add(single);
            return results;
        }

        /// <summary>
        /// Encodes a SongEntry into a compact, chat-friendly share code:
        /// 【韵律笛手曲谱】《兰亭序》#YD1:<gzip-base64>#
        /// </summary>
        public static string EncodeShareCode(SongEntry song)
        {
            if (song == null) return "";
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["n"] = song.Name ?? "未命名曲谱";
            payload["b"] = song.Bpm;
            payload["s"] = song.ScoreText ?? "";
            if (!string.IsNullOrEmpty(song.Folder)) payload["f"] = song.Folder;

            string json = Serializer.Serialize(payload);
            byte[] raw = Encoding.UTF8.GetBytes(json);
            byte[] compressed;
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionMode.Compress, true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                compressed = ms.ToArray();
            }
            string b64 = Convert.ToBase64String(compressed);
            return string.Format("【韵律笛手曲谱】《{0}》#YD1:{1}#", song.Name ?? "未命名曲谱", b64);
        }

        /// <summary>
        /// Decodes a #YD1:...# share code (even when pasted inside surrounding chat text).
        /// </summary>
        public static bool TryDecodeShareCode(string text, out SongEntry song, out string error)
        {
            song = null;
            error = "";
            if (string.IsNullOrWhiteSpace(text))
            {
                error = "剪贴板为空。";
                return false;
            }

            int start = text.IndexOf("#YD1:", StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                error = "未检测到「#YD1:...#」韵律笛手曲谱口令。";
                return false;
            }
            int payloadStart = start + 5;
            int end = text.IndexOf('#', payloadStart);
            string b64 = (end > payloadStart)
                ? text.Substring(payloadStart, end - payloadStart)
                : text.Substring(payloadStart);
            b64 = b64.Replace(" ", "").Replace("\r", "").Replace("\n", "").Replace("\t", "");

            try
            {
                byte[] compressed = Convert.FromBase64String(b64);
                string json;
                using (MemoryStream inMs = new MemoryStream(compressed))
                using (GZipStream gz = new GZipStream(inMs, CompressionMode.Decompress))
                using (StreamReader sr = new StreamReader(gz, Encoding.UTF8))
                {
                    json = sr.ReadToEnd();
                }

                Dictionary<string, object> dict = Serializer.Deserialize<Dictionary<string, object>>(json);
                if (dict == null || !dict.ContainsKey("s"))
                {
                    error = "口令内容不完整或已损坏。";
                    return false;
                }

                SongEntry s = new SongEntry();
                s.Name = dict.ContainsKey("n") && dict["n"] != null ? dict["n"].ToString().Trim() : "口令导入曲谱";
                s.ScoreText = dict["s"] != null ? dict["s"].ToString() : "";
                s.Category = "口令导入";
                if (dict.ContainsKey("f") && dict["f"] != null) s.Folder = dict["f"].ToString().Trim();
                int bpm = 88;
                if (dict.ContainsKey("b") && dict["b"] != null) int.TryParse(dict["b"].ToString(), out bpm);
                s.Bpm = (bpm >= 20 && bpm <= 360) ? bpm : 88;
                s.Notes = "通过韵律笛手曲谱口令一键导入";

                if (string.IsNullOrWhiteSpace(s.ScoreText))
                {
                    error = "口令内曲谱内容为空。";
                    return false;
                }
                song = s;
                return true;
            }
            catch (Exception ex)
            {
                error = "口令解码失败（请确认复制完整，包含 #YD1: 和结尾 #）：" + ex.Message;
                return false;
            }
        }
    }
}
