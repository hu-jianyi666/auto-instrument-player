using System;
using System.Collections.Generic;
using System.Text;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Engine
{
    public class ScoreConversionResult
    {
        public string ConvertedText;
        public string DetectedFormat;
        public int NoteCount;
        public int ChordCount;
        public int LyricLinesConverted;
        public int WarningCount;
        public string Summary;
    }

    /// <summary>
    /// Converts messy internet / beginner score notations into clean, standard 韵律笛手 Jianpu format:
    /// 1. Compact Jianpu without spaces: "32211517̣1  32215̣3231" -> "3 2 2 1 1 5 1 -7 1  |  3 2 2 1 -5 3 2 3 1"
    /// 2. Full-width digits/symbols, Unicode high/low dots, trailing '/, , inline -7/+1, compact chords (135) & beams [3221]
    /// 3. Chinese lyric lines mixed with notes -> automatically prefixed with "// " for live HUD lyric display
    /// 4. 21-Key Sky/Genshin/Eggy letter sheets (Q-U high, A-J mid, Z-M low)
    /// 5. International pitch names (C4 D4 E4 F#4 G5) & Solfege (Do Re Mi Fa Sol La Si)
    /// </summary>
    public static class ScoreConverter
    {
        public static ScoreConversionResult AutoConvert(string rawText, string mode, int fallbackBpm)
        {
            ScoreConversionResult res = new ScoreConversionResult();
            res.ConvertedText = "";
            res.DetectedFormat = "简谱";
            res.Summary = "内容为空";

            if (string.IsNullOrWhiteSpace(rawText))
            {
                return res;
            }

            string normalized = NormalizeFullWidthChars(rawText.Replace("\r\n", "\n").Replace('\r', '\n'));
            string resolvedMode = string.IsNullOrEmpty(mode) ? "AUTO" : mode.Trim().ToUpperInvariant();
            if (resolvedMode == "AUTO")
            {
                resolvedMode = DetectBestFormat(normalized);
            }

            if (resolvedMode == "KEYS21") res.DetectedFormat = "21键字母谱 (Q-U高/A-J中/Z-M低)";
            else if (resolvedMode == "PITCH") res.DetectedFormat = "音名/唱名谱 (C4/Do Re Mi)";
            else res.DetectedFormat = "紧凑/标准数字简谱";

            string[] lines = normalized.Split('\n');
            StringBuilder sb = new StringBuilder();
            bool hasBpmDirective = false;
            int lyricConverted = 0;

            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li];
                string trimmed = line.Trim();

                if (string.IsNullOrEmpty(trimmed))
                {
                    if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n"))
                    {
                        sb.Append('\n');
                    }
                    continue;
                }

                // Preserve existing comments and @directives
                if (trimmed.StartsWith("//") || trimmed.StartsWith(";"))
                {
                    sb.Append(trimmed);
                    sb.Append('\n');
                    continue;
                }

                if (trimmed.StartsWith("@"))
                {
                    if (trimmed.ToLowerInvariant().StartsWith("@bpm")) hasBpmDirective = true;
                    sb.Append(trimmed);
                    sb.Append('\n');
                    continue;
                }

                // Preserve trailing comment if present
                string codePart = line;
                string commentPart = "";
                int commentIdx = FindTrailingCommentIndex(line);
                if (commentIdx >= 0)
                {
                    codePart = line.Substring(0, commentIdx);
                    commentPart = "  " + line.Substring(commentIdx).Trim();
                }

                string trimmedCode = codePart.Trim();

                // Detect pure Chinese lyric/title line (contains CJK & no recognizable note data)
                if (IsPureLyricOrHeaderLine(trimmedCode, resolvedMode))
                {
                    sb.Append("// ");
                    sb.Append(trimmed);
                    sb.Append('\n');
                    lyricConverted++;
                    continue;
                }

                string convertedLine;
                if (resolvedMode == "KEYS21")
                {
                    convertedLine = Convert21KeyLine(trimmedCode);
                }
                else if (resolvedMode == "PITCH")
                {
                    convertedLine = ConvertPitchOrSolfegeLine(trimmedCode);
                }
                else
                {
                    convertedLine = ConvertCompactJianpuLine(trimmedCode);
                }

                if (string.IsNullOrWhiteSpace(convertedLine))
                {
                    // Fallback: if nothing parsed as notes and line has text, keep as comment so nothing is lost
                    sb.Append("// ");
                    sb.Append(trimmed);
                    sb.Append('\n');
                    lyricConverted++;
                }
                else
                {
                    sb.Append(convertedLine);
                    if (!string.IsNullOrEmpty(commentPart)) sb.Append(commentPart);
                    sb.Append('\n');
                }
            }

            string body = sb.ToString().Trim();
            if (!hasBpmDirective && !string.IsNullOrEmpty(body))
            {
                int safeBpm = (fallbackBpm >= 20 && fallbackBpm <= 360) ? fallbackBpm : 88;
                body = string.Format("@bpm {0}\n\n{1}", safeBpm, body);
            }

            ParsedScore parsed = ScoreParser.Parse(body, fallbackBpm > 0 ? fallbackBpm : 88);
            int notes = 0;
            int chords = 0;
            for (int i = 0; i < parsed.Events.Count; i++)
            {
                if (!parsed.Events[i].IsRest)
                {
                    notes++;
                    if (parsed.Events[i].Notes.Count > 1) chords++;
                }
            }

            res.ConvertedText = body;
            res.NoteCount = notes;
            res.ChordCount = chords;
            res.LyricLinesConverted = lyricConverted;
            res.WarningCount = parsed.Warnings.Count;

            List<string> details = new List<string>();
            details.Add("识别为「" + res.DetectedFormat + "」");
            details.Add(string.Format("共转换 {0} 个音符", notes));
            if (chords > 0) details.Add(string.Format("含 {0} 处和音", chords));
            if (lyricConverted > 0) details.Add(string.Format("自动整理 {0} 行歌词/标题注释", lyricConverted));
            res.Summary = string.Join(" · ", details.ToArray());
            return res;
        }

        private static string DetectBestFormat(string text)
        {
            int jianpuDigits = 0;
            int keys21Letters = 0;
            int pitchNameHits = 0;
            int solfegeHits = 0;

            string[] lines = text.Split('\n');
            for (int li = 0; li < lines.Length; li++)
            {
                string t = lines[li].Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith("//") || t.StartsWith("@") || t.StartsWith(";")) continue;

                // Check solfege words (do, re, mi, fa, sol, la, si)
                string[] words = t.Split(new char[] { ' ', '\t', ',', '|', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries);
                for (int w = 0; w < words.Length; w++)
                {
                    string lw = words[w].ToLowerInvariant().TrimEnd('/', '-', '=', '.');
                    if (lw == "do" || lw == "re" || lw == "mi" || lw == "fa" || lw == "sol" || lw == "so" || lw == "la" || lw == "si" || lw == "ti")
                    {
                        solfegeHits++;
                    }
                    else if (IsPitchNameToken(words[w]))
                    {
                        pitchNameHits++;
                    }
                }

                for (int i = 0; i < t.Length; i++)
                {
                    char c = t[i];
                    if (c >= '1' && c <= '7') jianpuDigits++;
                    else if (Is21KeyChar(char.ToUpperInvariant(c))) keys21Letters++;
                }
            }

            if (solfegeHits >= 4 && solfegeHits >= jianpuDigits) return "PITCH";
            if (pitchNameHits >= 4 && pitchNameHits * 2 >= jianpuDigits) return "PITCH";
            if (keys21Letters >= 6 && jianpuDigits == 0) return "KEYS21";
            if (keys21Letters >= 12 && keys21Letters > jianpuDigits * 3) return "KEYS21";
            return "JIANPU";
        }

        private static bool IsPureLyricOrHeaderLine(string line, string mode)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;

            int cjkCount = 0;
            int noteSignal = 0;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c >= 0x4E00 && c <= 0x9FFF) cjkCount++;
                else if (mode == "JIANPU" && c >= '1' && c <= '7') noteSignal++;
                else if (mode == "KEYS21" && Is21KeyChar(char.ToUpperInvariant(c))) noteSignal++;
            }

            if (mode == "PITCH")
            {
                string[] parts = line.Split(new char[] { ' ', '\t', '|', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries);
                for (int p = 0; p < parts.Length; p++)
                {
                    string dummy;
                    if (TryConvertPitchOrSolfegeToken(parts[p], out dummy)) noteSignal++;
                }
            }

            // Pure English song title like "Call of Silence" in Jianpu mode
            if (mode == "JIANPU" && noteSignal == 0)
            {
                return true;
            }

            if (cjkCount >= 2 && noteSignal == 0)
            {
                return true;
            }

            return false;
        }

        private static string ConvertCompactJianpuLine(string line)
        {
            StringBuilder outSb = new StringBuilder();
            int i = 0;
            int len = line.Length;

            while (i < len)
            {
                char c = line[i];

                // Multiple spaces (3+) in compact internet sheets usually indicate a phrase break -> insert clean barline
                if (c == ' ' || c == '\t')
                {
                    int spaceCount = 0;
                    while (i < len && (line[i] == ' ' || line[i] == '\t'))
                    {
                        spaceCount += (line[i] == '\t') ? 4 : 1;
                        i++;
                    }
                    if (spaceCount >= 3 && outSb.Length > 0 && !outSb.ToString().TrimEnd().EndsWith("|"))
                    {
                        EnsureSpace(outSb);
                        outSb.Append("| ");
                    }
                    else
                    {
                        EnsureSpace(outSb);
                    }
                    continue;
                }

                if (c == '|')
                {
                    EnsureSpace(outSb);
                    outSb.Append("| ");
                    i++;
                    continue;
                }

                if (c == '[' || c == ']')
                {
                    if (c == '[') EnsureSpace(outSb);
                    outSb.Append(c);
                    if (c == ']') outSb.Append(' ');
                    i++;
                    continue;
                }

                // Chord (...)
                if (c == '(')
                {
                    int closeIdx = line.IndexOf(')', i + 1);
                    if (closeIdx > i)
                    {
                        string inner = line.Substring(i + 1, closeIdx - i - 1);
                        i = closeIdx + 1;
                        string dur = ReadDurationSuffix(line, ref i);

                        List<string> rawTokens = ScoreParser.TokenizeChordNotes(inner);
                        List<string> cleanTokens = new List<string>();
                        for (int k = 0; k < rawTokens.Count; k++)
                        {
                            NotePitch np;
                            string w;
                            if (ScoreParser.TryParseSingleNotePitch(NormalizeNoteDots(rawTokens[k]), out np, out w) && !np.IsRest)
                            {
                                cleanTokens.Add(np.ToAsciiToken());
                            }
                        }

                        if (cleanTokens.Count == 1)
                        {
                            EnsureSpace(outSb);
                            outSb.Append(cleanTokens[0]);
                            outSb.Append(dur);
                            outSb.Append(' ');
                        }
                        else if (cleanTokens.Count > 1)
                        {
                            EnsureSpace(outSb);
                            outSb.Append('(');
                            outSb.Append(string.Join(" ", cleanTokens.ToArray()));
                            outSb.Append(')');
                            outSb.Append(dur);
                            outSb.Append(' ');
                        }
                        continue;
                    }
                }

                // Standalone beat extend '-' when NOT directly starting a low-octave note like -5 or -#4
                if (c == '-' && !StartsLowNoteHere(line, i))
                {
                    EnsureSpace(outSb);
                    outSb.Append("- ");
                    i++;
                    continue;
                }

                // Note token: optional prefixes (+ - # b) + single digit (0-7 or _) + optional pitch suffixes + optional duration suffixes
                int start = i;
                int octPrefix = 0;
                int accPrefix = 0;
                while (i < len && (line[i] == '+' || line[i] == '-' || line[i] == '#' || line[i] == 'b'))
                {
                    if (line[i] == '+') octPrefix++;
                    else if (line[i] == '-') octPrefix--;
                    else if (line[i] == '#') accPrefix++;
                    else if (line[i] == 'b') accPrefix--;
                    i++;
                }

                if (i < len && ((line[i] >= '0' && line[i] <= '7') || line[i] == '_'))
                {
                    char digitChar = line[i++];
                    int octSuffix = 0;
                    int accSuffix = 0;

                    // Trailing pitch modifiers: ' , combining dots (\u0307 \u0308 \u0323 \u0325 \u030A), degree °, middle dot ·
                    while (i < len)
                    {
                        char s = line[i];
                        if (s == '\'' || s == '\u0307' || s == '\u030A' || s == '°' || s == '·' || s == '•' || s == '˙')
                        {
                            octSuffix++;
                            i++;
                        }
                        else if (s == '\u0308')
                        {
                            octSuffix += 2;
                            i++;
                        }
                        else if (s == '\u0323' || s == '\u0325' || s == '。' || s == '̣' || s == '̥')
                        {
                            octSuffix--;
                            i++;
                        }
                        else if (s == ',')
                        {
                            // In compact Jianpu like "32211517,1", ',' immediately after a digit is low-octave suffix!
                            octSuffix--;
                            i++;
                        }
                        else if (s == '#' || s == 'b')
                        {
                            // If followed directly by another digit 1..7, it's the accidental prefix of the NEXT note!
                            bool nextIsDigit = (i + 1 < len) && (line[i + 1] >= '1' && line[i + 1] <= '7');
                            if (nextIsDigit) break;
                            if (s == '#') accSuffix++;
                            else accSuffix--;
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    // Trailing duration suffixes: / // = . *2, and '-' ONLY if not directly starting next low note like -7
                    StringBuilder durSb = new StringBuilder();
                    while (i < len)
                    {
                        char d = line[i];
                        if (d == '/' || d == '=' || d == '.')
                        {
                            durSb.Append(d);
                            i++;
                        }
                        else if (d == '*')
                        {
                            durSb.Append(d);
                            i++;
                            while (i < len && (char.IsDigit(line[i]) || line[i] == '.'))
                            {
                                durSb.Append(line[i++]);
                            }
                        }
                        else if (d == '-')
                        {
                            if (StartsLowNoteHere(line, i)) break;
                            durSb.Append('-');
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    EnsureSpace(outSb);
                    if (digitChar == '0' || digitChar == '_')
                    {
                        outSb.Append('0');
                        outSb.Append(durSb.ToString());
                        outSb.Append(' ');
                    }
                    else
                    {
                        int totalOct = octPrefix + octSuffix;
                        int totalAcc = accPrefix + accSuffix;
                        int deg = digitChar - '0';
                        int[] majorOffsets = { 0, 0, 2, 4, 5, 7, 9, 11 };
                        int midi = 60 + (totalOct * 12) + majorOffsets[deg] + totalAcc;
                        while (midi < 48) midi += 12;
                        while (midi > 84) midi -= 12;
                        NotePitch np = ScoreParser.FromMidiNote(midi);
                        outSb.Append(np.ToAsciiToken());
                        outSb.Append(durSb.ToString());
                        outSb.Append(' ');
                    }
                    continue;
                }

                // Skip unrecognized stray char (like punctuation or stray symbol)
                if (i == start) i++;
            }

            return outSb.ToString().Trim();
        }

        private static bool StartsLowNoteHere(string line, int dashIdx)
        {
            if (dashIdx + 1 >= line.Length) return false;
            char next = line[dashIdx + 1];
            if (next >= '1' && next <= '7') return true;
            if ((next == '#' || next == 'b') && dashIdx + 2 < line.Length && line[dashIdx + 2] >= '1' && line[dashIdx + 2] <= '7')
            {
                return true;
            }
            return false;
        }

        private static string Convert21KeyLine(string line)
        {
            StringBuilder outSb = new StringBuilder();
            int i = 0;
            int len = line.Length;

            while (i < len)
            {
                char c = line[i];
                if (c == ' ' || c == '\t')
                {
                    int sc = 0;
                    while (i < len && (line[i] == ' ' || line[i] == '\t')) { sc++; i++; }
                    if (sc >= 3 && outSb.Length > 0 && !outSb.ToString().TrimEnd().EndsWith("|"))
                    {
                        EnsureSpace(outSb);
                        outSb.Append("| ");
                    }
                    else
                    {
                        EnsureSpace(outSb);
                    }
                    continue;
                }

                if (c == '(' || c == ')' || c == '[' || c == ']' || c == '|' || c == '-' || c == '/' || c == '=')
                {
                    if (c == '(' || c == '[' || c == '|') EnsureSpace(outSb);
                    outSb.Append(c);
                    if (c == ')' || c == ']' || c == '|') outSb.Append(' ');
                    i++;
                    continue;
                }

                string mapped = Map21KeyToJianpu(char.ToUpperInvariant(c));
                if (mapped != null)
                {
                    EnsureSpace(outSb);
                    outSb.Append(mapped);
                    i++;
                    // Attach immediate duration markers
                    while (i < len && (line[i] == '/' || line[i] == '='))
                    {
                        outSb.Append(line[i++]);
                    }
                    outSb.Append(' ');
                    continue;
                }

                if (c == '0' || c == '_')
                {
                    EnsureSpace(outSb);
                    outSb.Append("0 ");
                    i++;
                    continue;
                }

                i++;
            }

            // Clean up spaces inside chord parentheses like "( +1 +3 )" -> "(+1 +3)"
            return outSb.ToString().Replace("( ", "(").Replace(" )", ")").Replace("[ ", "[").Replace(" ]", "]").Trim();
        }

        private static string ConvertPitchOrSolfegeLine(string line)
        {
            StringBuilder outSb = new StringBuilder();
            string spaced = line.Replace("(", " ( ").Replace(")", " ) ").Replace("[", " [ ").Replace("]", " ] ").Replace("|", " | ");
            string[] parts = spaced.Split(new char[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < parts.Length; i++)
            {
                string tok = parts[i];
                if (tok == "(" || tok == ")" || tok == "[" || tok == "]" || tok == "|" || tok == "-")
                {
                    outSb.Append(tok);
                    outSb.Append(' ');
                    continue;
                }

                string converted;
                if (TryConvertPitchOrSolfegeToken(tok, out converted))
                {
                    outSb.Append(converted);
                    outSb.Append(' ');
                }
            }

            return outSb.ToString().Replace("( ", "(").Replace(" )", ")").Replace("[ ", "[").Replace(" ]", "]").Trim();
        }

        private static bool IsPitchNameToken(string tok)
        {
            string dummy;
            return TryConvertPitchOrSolfegeToken(tok, out dummy) && tok.Length >= 2 && char.IsDigit(tok[tok.Length - 1]);
        }

        private static bool TryConvertPitchOrSolfegeToken(string raw, out string jianpuToken)
        {
            jianpuToken = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            // Split trailing duration suffix (/ = . -)
            int end = raw.Length;
            while (end > 0 && (raw[end - 1] == '/' || raw[end - 1] == '=' || raw[end - 1] == '.' || raw[end - 1] == '-'))
            {
                end--;
            }
            string core = raw.Substring(0, end);
            string dur = raw.Substring(end);
            if (string.IsNullOrEmpty(core)) return false;

            string low = core.ToLowerInvariant();
            if (low == "do") { jianpuToken = "1" + dur; return true; }
            if (low == "re") { jianpuToken = "2" + dur; return true; }
            if (low == "mi") { jianpuToken = "3" + dur; return true; }
            if (low == "fa") { jianpuToken = "4" + dur; return true; }
            if (low == "sol" || low == "so") { jianpuToken = "5" + dur; return true; }
            if (low == "la") { jianpuToken = "6" + dur; return true; }
            if (low == "si" || low == "ti") { jianpuToken = "7" + dur; return true; }

            // International pitch name: C4, C#4, Db4, F#5, G3, C6
            char letter = char.ToUpperInvariant(core[0]);
            int semi = -1;
            switch (letter)
            {
                case 'C': semi = 0; break;
                case 'D': semi = 2; break;
                case 'E': semi = 4; break;
                case 'F': semi = 5; break;
                case 'G': semi = 7; break;
                case 'A': semi = 9; break;
                case 'B': semi = 11; break;
            }
            if (semi < 0) return false;

            int idx = 1;
            int acc = 0;
            if (idx < core.Length && (core[idx] == '#' || core[idx] == 'b'))
            {
                acc = (core[idx] == '#') ? 1 : -1;
                idx++;
            }

            int octaveNum = 4; // Default middle C4
            if (idx < core.Length)
            {
                if (!int.TryParse(core.Substring(idx), out octaveNum) || octaveNum < 1 || octaveNum > 8)
                {
                    return false;
                }
            }

            int midi = (octaveNum + 1) * 12 + semi + acc;
            while (midi < 48) midi += 12;
            while (midi > 84) midi -= 12;
            jianpuToken = ScoreParser.FromMidiNote(midi).ToAsciiToken() + dur;
            return true;
        }

        private static bool Is21KeyChar(char u)
        {
            return Map21KeyToJianpu(u) != null;
        }

        private static string Map21KeyToJianpu(char u)
        {
            switch (u)
            {
                // High octave (Sky/Genshin standard top row)
                case 'Q': return "+1";
                case 'W': return "+2";
                case 'E': return "+3";
                case 'R': return "+4";
                case 'T': return "+5";
                case 'Y': return "+6";
                case 'U': return "+7";
                // Mid octave (middle row)
                case 'A': return "1";
                case 'S': return "2";
                case 'D': return "3";
                case 'F': return "4";
                case 'G': return "5";
                case 'H': return "6";
                case 'J': return "7";
                // Low octave (bottom row)
                case 'Z': return "-1";
                case 'X': return "-2";
                case 'C': return "-3";
                case 'V': return "-4";
                case 'B': return "-5";
                case 'N': return "-6";
                case 'M': return "-7";
                default: return null;
            }
        }

        private static string NormalizeNoteDots(string token)
        {
            if (string.IsNullOrEmpty(token)) return token;
            return token
                .Replace('\u0325', '\u0323')
                .Replace('。', ',')
                .Replace('°', '\'')
                .Replace('·', '\'')
                .Replace('•', '\'')
                .Replace('˙', '\'');
        }

        private static string NormalizeFullWidthChars(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '０' && c <= '９') sb.Append((char)('0' + (c - '０')));
                else if (c == '＋') sb.Append('+');
                else if (c == '－' || c == '—' || c == '–' || c == '﹣') sb.Append('-');
                else if (c == '＃') sb.Append('#');
                else if (c == '（') sb.Append('(');
                else if (c == '）') sb.Append(')');
                else if (c == '［' || c == '【') sb.Append('[');
                else if (c == '］' || c == '】') sb.Append(']');
                else if (c == '／') sb.Append('/');
                else if (c == '｜') sb.Append('|');
                else if (c == '＝') sb.Append('=');
                else if (c == '　') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string ReadDurationSuffix(string line, ref int pos)
        {
            int start = pos;
            while (pos < line.Length)
            {
                char c = line[pos];
                if (c == '/' || c == '=' || c == '.' || c == '*')
                {
                    pos++;
                    if (c == '*')
                    {
                        while (pos < line.Length && (char.IsDigit(line[pos]) || line[pos] == '.')) pos++;
                    }
                }
                else if (c == '-' && !StartsLowNoteHere(line, pos))
                {
                    pos++;
                }
                else
                {
                    break;
                }
            }
            return line.Substring(start, pos - start);
        }

        private static int FindTrailingCommentIndex(string line)
        {
            int searchFrom = 0;
            while (searchFrom < line.Length)
            {
                int idx = line.IndexOf("//", searchFrom, StringComparison.Ordinal);
                if (idx < 0) return -1;
                if (idx == 0 || char.IsWhiteSpace(line[idx - 1])) return idx;
                searchFrom = idx + 2;
            }
            return -1;
        }

        private static void EnsureSpace(StringBuilder sb)
        {
            if (sb.Length == 0) return;
            char last = sb[sb.Length - 1];
            if (last != ' ' && last != '\n' && last != '(' && last != '[')
            {
                sb.Append(' ');
            }
        }
    }
}
