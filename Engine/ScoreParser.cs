using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Engine
{
    public static class ScoreParser
    {
        public static ParsedScore Parse(string scoreText, int fallbackBpm)
        {
            ParsedScore result = new ParsedScore();
            result.Bpm = fallbackBpm > 0 ? fallbackBpm : 80;
            if (string.IsNullOrWhiteSpace(scoreText))
            {
                return result;
            }

            string[] lines = scoreText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            double currentBeat = 0.0;
            int eventIndex = 0;
            string activeLyric = "";
            int activeBpm = result.Bpm;
            double activeSpeedScale = 1.0;
            bool hasAnyNoteEvent = false;

            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                string rawLine = lines[lineIdx];
                string extractedLyric = TryExtractLyricComment(rawLine);
                if (!string.IsNullOrEmpty(extractedLyric))
                {
                    activeLyric = extractedLyric;
                }

                string line = StripComments(rawLine).Trim();
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                // Meta directives: @bpm 76, @bpm 120 (mid-score tempo change!), @speed 1.25, @title 兰亭序
                if (line.StartsWith("@"))
                {
                    ParseDirective(line, result, hasAnyNoteEvent, ref activeBpm, ref activeSpeedScale);
                    continue;
                }

                // Ignore measure bars '|'
                line = line.Replace("|", " ");

                int pos = 0;
                int bracketDepth = 0;

                while (pos < line.Length)
                {
                    char c = line[pos];
                    if (char.IsWhiteSpace(c))
                    {
                        pos++;
                        continue;
                    }

                    if (c == '[')
                    {
                        bracketDepth++;
                        pos++;
                        continue;
                    }

                    if (c == ']')
                    {
                        if (bracketDepth > 0) bracketDepth--;
                        pos++;
                        continue;
                    }

                    // Standalone '-' extends previous event by +1 beat (scaled by bracket depth if needed, standard jianpu '-' = +1 beat)
                    if (c == '-' && (pos + 1 >= line.Length || !IsNoteStartAfterSign(line[pos + 1])))
                    {
                        if (result.Events.Count > 0)
                        {
                            double addBeats = 1.0;
                            result.Events[result.Events.Count - 1].Beats += addBeats;
                            currentBeat += addBeats;
                        }
                        pos++;
                        continue;
                    }

                    // Chord group: (1 3 5) or （1 3 5） or compact (135) with optional trailing duration modifiers
                    if (c == '(' || c == '（')
                    {
                        char expectedClose = (c == '（') ? '）' : ')';
                        int closeIdx = line.IndexOf(expectedClose, pos + 1);
                        if (closeIdx < 0)
                        {
                            // Fallback in case user mixed half-width '(' with full-width '）' or vice versa
                            char altClose = (c == '（') ? ')' : '）';
                            closeIdx = line.IndexOf(altClose, pos + 1);
                        }
                        if (closeIdx > pos)
                        {
                            string inner = line.Substring(pos + 1, closeIdx - pos - 1);
                            pos = closeIdx + 1;
                            string durSuffix = ReadDurationSuffix(line, ref pos);
                            double baseBeat = GetBracketBaseBeat(bracketDepth);
                            double beats = ApplyDurationSuffix(baseBeat, durSuffix);

                            ScoreEvent chordEvt = new ScoreEvent();
                            chordEvt.Index = eventIndex++;
                            chordEvt.StartBeat = currentBeat;
                            chordEvt.Beats = beats;
                            chordEvt.LineNumber = lineIdx + 1;
                            chordEvt.LyricLine = activeLyric;
                            chordEvt.EventBpm = activeBpm;
                            chordEvt.EventSpeedScale = activeSpeedScale;
                            chordEvt.RawToken = "(" + inner + ")" + durSuffix;

                            List<string> chordTokens = TokenizeChordNotes(inner);
                            HashSet<int> seenMidi = new HashSet<int>();
                            for (int ct = 0; ct < chordTokens.Count; ct++)
                            {
                                NotePitch np;
                                string warn;
                                if (TryParseSingleNotePitch(chordTokens[ct], out np, out warn))
                                {
                                    if (!np.IsRest)
                                    {
                                        int midiVal = np.ToMidiNote();
                                        if (!seenMidi.Contains(midiVal))
                                        {
                                            seenMidi.Add(midiVal);
                                            chordEvt.Notes.Add(np);
                                        }
                                    }
                                }
                                else if (!string.IsNullOrEmpty(warn))
                                {
                                    result.Warnings.Add(string.Format("第 {0} 行: {1}", lineIdx + 1, warn));
                                }
                            }

                            result.Events.Add(chordEvt);
                            hasAnyNoteEvent = true;
                            currentBeat += beats;
                            continue;
                        }
                    }

                    // Regular token (note or rest)
                    string token = ReadToken(line, ref pos);
                    if (string.IsNullOrEmpty(token))
                    {
                        pos++;
                        continue;
                    }

                    ScoreEvent evt;
                    string parseWarn;
                    if (TryParseNoteEvent(token, GetBracketBaseBeat(bracketDepth), out evt, out parseWarn))
                    {
                        evt.Index = eventIndex++;
                        evt.StartBeat = currentBeat;
                        evt.LineNumber = lineIdx + 1;
                        evt.LyricLine = activeLyric;
                        evt.EventBpm = activeBpm;
                        evt.EventSpeedScale = activeSpeedScale;
                        result.Events.Add(evt);
                        hasAnyNoteEvent = true;
                        currentBeat += evt.Beats;
                    }
                    else if (!string.IsNullOrEmpty(parseWarn))
                    {
                        result.Warnings.Add(string.Format("第 {0} 行 [{1}]: {2}", lineIdx + 1, token, parseWarn));
                    }
                }
            }

            result.TotalBeats = currentBeat;
            return result;
        }

        private static string TryExtractLyricComment(string rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) return "";
            string trimmed = rawLine.Trim();
            if (!trimmed.StartsWith("//")) return "";
            string text = trimmed.Substring(2).Trim();
            if (string.IsNullOrEmpty(text)) return "";
            if (text.StartsWith("《") || text.StartsWith("说明") || text.StartsWith("由 MIDI") ||
                text.StartsWith("在此处") || text.StartsWith("Part ") || text.StartsWith("1.") ||
                text.StartsWith("2.") || text.StartsWith("3.") || text.StartsWith("4.") ||
                text.StartsWith("中音段") || text.StartsWith("高音段"))
            {
                return "";
            }
            return text;
        }

        /// <summary>
        /// Transposes all notes in a Jianpu score text by the specified semitone delta (e.g. +12, -12, +1, -1)
        /// while preserving comments, @directives, brackets, chords, barlines, and rhythm suffixes!
        /// </summary>
        public static string TransposeScoreText(string scoreText, int semitoneDelta)
        {
            if (string.IsNullOrEmpty(scoreText) || semitoneDelta == 0) return scoreText;
            string[] lines = scoreText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder output = new StringBuilder();

            for (int li = 0; li < lines.Length; li++)
            {
                if (li > 0) output.Append('\n');
                string rawLine = lines[li];
                string trimmed = rawLine.TrimStart();
                if (trimmed.StartsWith("//") || trimmed.StartsWith(";") || trimmed.StartsWith("@"))
                {
                    output.Append(rawLine);
                    continue;
                }

                // Preserve trailing comment if present
                string codePart = rawLine;
                string commentPart = "";
                int searchFrom = 0;
                while (searchFrom < rawLine.Length)
                {
                    int cIdx = rawLine.IndexOf("//", searchFrom, StringComparison.Ordinal);
                    if (cIdx < 0) break;
                    if (cIdx == 0 || char.IsWhiteSpace(rawLine[cIdx - 1]))
                    {
                        codePart = rawLine.Substring(0, cIdx);
                        commentPart = rawLine.Substring(cIdx);
                        break;
                    }
                    searchFrom = cIdx + 2;
                }

                int pos = 0;
                while (pos < codePart.Length)
                {
                    char c = codePart[pos];
                    if (c == '(' || c == '（')
                    {
                        char expectedClose = (c == '（') ? '）' : ')';
                        int closeIdx = codePart.IndexOf(expectedClose, pos + 1);
                        if (closeIdx < 0)
                        {
                            char altClose = (c == '（') ? ')' : '）';
                            closeIdx = codePart.IndexOf(altClose, pos + 1);
                        }
                        if (closeIdx > pos)
                        {
                            string inner = codePart.Substring(pos + 1, closeIdx - pos - 1);
                            List<string> cTokens = TokenizeChordNotes(inner);
                            List<string> shiftedParts = new List<string>();
                            for (int ct = 0; ct < cTokens.Count; ct++)
                            {
                                NotePitch cnp;
                                string cwarn;
                                if (TryParseSingleNotePitch(cTokens[ct], out cnp, out cwarn) && !cnp.IsRest)
                                {
                                    int sm = cnp.ToMidiNote() + semitoneDelta;
                                    while (sm < 48) sm += 12;
                                    while (sm > 84) sm -= 12;
                                    shiftedParts.Add(FromMidiNote(sm).ToAsciiToken());
                                }
                                else
                                {
                                    shiftedParts.Add(cTokens[ct]);
                                }
                            }
                            output.Append('(');
                            output.Append(string.Join(" ", shiftedParts.ToArray()));
                            output.Append(')');
                            pos = closeIdx + 1;
                            continue;
                        }
                    }

                    if (char.IsWhiteSpace(c) || c == '[' || c == ']' || c == '(' || c == ')' || c == '（' || c == '）' || c == '|')
                    {
                        output.Append(c);
                        pos++;
                        continue;
                    }

                    // Standalone extend '-'
                    if (c == '-' && (pos + 1 >= codePart.Length || !IsNoteStartAfterSign(codePart[pos + 1])))
                    {
                        output.Append(c);
                        pos++;
                        continue;
                    }

                    int start = pos;
                    while (pos < codePart.Length)
                    {
                        char ch = codePart[pos];
                        if (char.IsWhiteSpace(ch) || ch == '[' || ch == ']' || ch == '(' || ch == ')' || ch == '（' || ch == '）' || ch == '|') break;
                        pos++;
                    }
                    string tok = codePart.Substring(start, pos - start);
                    int splitIdx = FindDurationSplitIndex(tok);
                    string pitchPart = tok.Substring(0, splitIdx);
                    string durPart = tok.Substring(splitIdx);

                    NotePitch np;
                    string warn;
                    if (TryParseSingleNotePitch(pitchPart, out np, out warn) && !np.IsRest)
                    {
                        int shiftedMidi = np.ToMidiNote() + semitoneDelta;
                        while (shiftedMidi < 48) shiftedMidi += 12;
                        while (shiftedMidi > 84) shiftedMidi -= 12;
                        NotePitch shifted = FromMidiNote(shiftedMidi);
                        output.Append(shifted.ToAsciiToken());
                        output.Append(durPart);
                    }
                    else
                    {
                        output.Append(tok);
                    }
                }

                output.Append(commentPart);
            }

            return output.ToString();
        }

        private static bool IsNoteStartAfterSign(char nextChar)
        {
            return (nextChar >= '1' && nextChar <= '7') || nextChar == '#' || nextChar == 'b' || nextChar == '+' || nextChar == '-';
        }

        private static double GetBracketBaseBeat(int bracketDepth)
        {
            if (bracketDepth <= 0) return 1.0;
            return 1.0 / Math.Pow(2.0, bracketDepth);
        }

        private static string StripComments(string line)
        {
            // Only treat "//" as a comment when at start of line or preceded by whitespace,
            // so note duration suffixes like "5//" (1/4 beat) or "+1///" (1/8 beat) are preserved!
            int searchFrom = 0;
            while (searchFrom < line.Length)
            {
                int idx = line.IndexOf("//", searchFrom, StringComparison.Ordinal);
                if (idx < 0) break;
                if (idx == 0 || char.IsWhiteSpace(line[idx - 1]))
                {
                    line = line.Substring(0, idx);
                    break;
                }
                searchFrom = idx + 2;
            }
            int semiIdx = line.IndexOf(';');
            if (semiIdx >= 0) line = line.Substring(0, semiIdx);
            return line;
        }

        private static void ParseDirective(string line, ParsedScore result, bool hasAnyNoteEvent, ref int activeBpm, ref double activeSpeedScale)
        {
            string[] parts = line.Split(new char[] { ' ', '\t', ':', '=' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return;
            string cmd = parts[0].ToLowerInvariant();
            if (cmd == "@bpm")
            {
                int bpmVal;
                if (int.TryParse(parts[1], out bpmVal) && bpmVal >= 20 && bpmVal <= 360)
                {
                    if (!hasAnyNoteEvent)
                    {
                        result.Bpm = bpmVal;
                    }
                    else if (bpmVal != activeBpm)
                    {
                        result.HasSectionTempoChanges = true;
                    }
                    activeBpm = bpmVal;
                }
            }
            else if (cmd == "@speed")
            {
                double sp;
                if (double.TryParse(parts[1].TrimEnd('x', 'X'), NumberStyles.Float, CultureInfo.InvariantCulture, out sp) && sp >= 0.25 && sp <= 3.0)
                {
                    if (hasAnyNoteEvent && Math.Abs(sp - activeSpeedScale) > 0.001)
                    {
                        result.HasSectionTempoChanges = true;
                    }
                    activeSpeedScale = sp;
                }
            }
            else if (cmd == "@title")
            {
                result.Title = line.Substring(parts[0].Length).Trim(' ', ':', '=');
            }
        }

        /// <summary>
        /// Splits the inside of a chord group (...) or （...） into individual note tokens.
        /// Supports spaced "(1 3 5)", comma/Chinese separators "(1,3,5)" "(1、3、5)",
        /// and compact notation "(135)" "(+1+3+5)" "(-513)" "(1#46)".
        /// </summary>
        public static List<string> TokenizeChordNotes(string inner)
        {
            List<string> tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(inner)) return tokens;

            int i = 0;
            int len = inner.Length;
            while (i < len)
            {
                char c = inner[i];
                if (char.IsWhiteSpace(c) || c == ',' || c == '，' || c == '、' || c == '&' || c == '|')
                {
                    i++;
                    continue;
                }

                int start = i;
                // Consume leading octave/accidental prefixes: + - # b
                while (i < len && (inner[i] == '+' || inner[i] == '-' || inner[i] == '#' || inner[i] == 'b'))
                {
                    i++;
                }

                if (i < len && ((inner[i] >= '0' && inner[i] <= '7') || inner[i] == '_'))
                {
                    i++; // Consume the single pitch digit
                    // Consume trailing pitch suffixes: ' combining dots; '#'/'b'/',' only when not directly starting the next note
                    while (i < len)
                    {
                        char s = inner[i];
                        if (s == '\'' || s == '\u0307' || s == '\u0308' || s == '\u0323')
                        {
                            i++;
                        }
                        else if (s == '#' || s == 'b')
                        {
                            bool followedByDigit = (i + 1 < len) && (inner[i + 1] >= '1' && inner[i + 1] <= '7');
                            if (followedByDigit)
                            {
                                break; // Prefix of next note in compact chord like "(1#46)" -> "1", "#4", "6"
                            }
                            i++; // Trailing accidental suffix like "(1# 4 6)"
                        }
                        else if (s == ',')
                        {
                            bool followedByNote = (i + 1 < len) &&
                                ((inner[i + 1] >= '0' && inner[i + 1] <= '7') ||
                                 inner[i + 1] == '+' || inner[i + 1] == '-' ||
                                 inner[i + 1] == '#' || inner[i + 1] == 'b');
                            if (followedByNote)
                            {
                                break; // Treat as chord separator in "(1,3,5)"
                            }
                            i++; // Treat as low-octave suffix in "(1, 3, 5,)"
                        }
                        else
                        {
                            break;
                        }
                    }
                    tokens.Add(inner.Substring(start, i - start));
                }
                else
                {
                    // Consume unrecognized chunk until separator so parser emits a helpful warning
                    while (i < len && !char.IsWhiteSpace(inner[i]) && inner[i] != ',' && inner[i] != '，' && inner[i] != '、')
                    {
                        i++;
                    }
                    if (i > start)
                    {
                        tokens.Add(inner.Substring(start, i - start));
                    }
                }
            }

            return tokens;
        }

        private static string ReadToken(string line, ref int pos)
        {
            int start = pos;
            while (pos < line.Length)
            {
                char c = line[pos];
                if (char.IsWhiteSpace(c) || c == '[' || c == ']' || c == '(' || c == ')' || c == '（' || c == '）')
                {
                    break;
                }
                pos++;
            }
            return line.Substring(start, pos - start);
        }

        private static string ReadDurationSuffix(string line, ref int pos)
        {
            int start = pos;
            while (pos < line.Length)
            {
                char c = line[pos];
                if (c == '/' || c == '=' || c == '-' || c == '*' || c == '.')
                {
                    pos++;
                    if (c == '*')
                    {
                        while (pos < line.Length && (char.IsDigit(line[pos]) || line[pos] == '.'))
                        {
                            pos++;
                        }
                    }
                }
                else
                {
                    break;
                }
            }
            return line.Substring(start, pos - start);
        }

        private static bool TryParseNoteEvent(string token, double baseBeat, out ScoreEvent evt, out string warning)
        {
            evt = null;
            warning = null;

            // Split pitch part and trailing duration modifiers (/, =, -, *num)
            int splitPos = FindDurationSplitIndex(token);
            string pitchPart = token.Substring(0, splitPos);
            string durPart = token.Substring(splitPos);

            NotePitch pitch;
            if (!TryParseSingleNotePitch(pitchPart, out pitch, out warning))
            {
                return false;
            }

            double beats = ApplyDurationSuffix(baseBeat, durPart);
            if (beats <= 0.01) beats = 0.125;

            evt = new ScoreEvent();
            evt.RawToken = token;
            evt.Beats = beats;
            if (!pitch.IsRest)
            {
                evt.Notes.Add(pitch);
            }
            return true;
        }

        private static int FindDurationSplitIndex(string token)
        {
            // Find the main digit 0..7 first
            int digitIdx = -1;
            for (int i = 0; i < token.Length; i++)
            {
                if (token[i] >= '0' && token[i] <= '7')
                {
                    digitIdx = i;
                    break;
                }
                if (token[i] == '_')
                {
                    digitIdx = i;
                    break;
                }
            }

            if (digitIdx < 0) return token.Length;

            // Skip pitch-related suffixes immediately after the digit: ' , # b combining dots
            int idx = digitIdx + 1;
            while (idx < token.Length)
            {
                char c = token[idx];
                if (c == '\'' || c == ',' || c == '#' || c == 'b' || c == '\u0307' || c == '\u0308' || c == '\u0323')
                {
                    idx++;
                }
                else
                {
                    break;
                }
            }
            return idx;
        }

        private static double ApplyDurationSuffix(double baseBeat, string durPart)
        {
            double beats = baseBeat;
            if (string.IsNullOrEmpty(durPart)) return beats;

            int i = 0;
            while (i < durPart.Length)
            {
                char c = durPart[i];
                if (c == '/')
                {
                    beats *= 0.5;
                    i++;
                }
                else if (c == '=')
                {
                    beats += 0.5;
                    i++;
                }
                else if (c == '.')
                {
                    beats *= 1.5;
                    i++;
                }
                else if (c == '-')
                {
                    beats += 1.0;
                    i++;
                }
                else if (c == '*')
                {
                    int start = i + 1;
                    int end = start;
                    while (end < durPart.Length && (char.IsDigit(durPart[end]) || durPart[end] == '.'))
                    {
                        end++;
                    }
                    double mult;
                    if (end > start && double.TryParse(durPart.Substring(start, end - start), NumberStyles.Float, CultureInfo.InvariantCulture, out mult) && mult > 0)
                    {
                        beats *= mult;
                    }
                    i = end;
                }
                else
                {
                    i++;
                }
            }

            return beats;
        }

        public static bool TryParseSingleNotePitch(string raw, out NotePitch pitch, out string warning)
        {
            pitch = new NotePitch();
            warning = null;

            if (string.IsNullOrEmpty(raw))
            {
                warning = "空音符";
                return false;
            }

            if (raw == "0" || raw == "_")
            {
                pitch.Degree = 0;
                return true;
            }

            int octave = 0;
            int accidental = 0;
            int degree = -1;

            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '+' || c == '\'' || c == '\u0307')
                {
                    octave++;
                }
                else if (c == '\u0308')
                {
                    octave += 2;
                }
                else if (c == '-' || c == ',' || c == '\u0323')
                {
                    octave--;
                }
                else if (c == '#')
                {
                    accidental++;
                }
                else if (c == 'b')
                {
                    accidental--;
                }
                else if (c >= '0' && c <= '7')
                {
                    if (degree >= 0)
                    {
                        warning = "单个音符中包含多个数字，请用空格分隔";
                        return false;
                    }
                    degree = c - '0';
                }
                else
                {
                    warning = string.Format("无法识别的符号 '{0}'", c);
                    return false;
                }
            }

            if (degree < 0)
            {
                warning = "缺少音符数字 (0-7)";
                return false;
            }

            if (degree == 0)
            {
                pitch.Degree = 0;
                return true;
            }

            // Convert to MIDI note so enharmonics (b7 -> #6, #3 -> 4, #7 -> +1) normalize cleanly!
            int[] majorOffsets = { 0, 0, 2, 4, 5, 7, 9, 11 };
            int midi = 60 + (octave * 12) + majorOffsets[degree] + accidental;

            // Clamp to playable instrument range: Low 1 (C3 = 48) to Double-High 1 (C6 = 84)
            if (midi < 48 || midi > 84)
            {
                warning = string.Format("音高 {0} 超出乐器音域(低音1~倍高音1)，已自动折叠到可演奏八度", raw);
                while (midi < 48) midi += 12;
                while (midi > 84) midi -= 12;
            }

            pitch = FromMidiNote(midi);
            return true;
        }

        public static NotePitch FromMidiNote(int midi)
        {
            NotePitch p = new NotePitch();
            if (midi < 48) midi = 48;
            if (midi > 84) midi = 84;

            // Special top note: Double-high 1 (C6 = 84) -> LMB + ','
            if (midi == 84)
            {
                p.Degree = 1;
                p.Octave = 2;
                p.Accidental = 0;
                return p;
            }

            int rel = midi - 60;
            int oct = (int)Math.Floor(rel / 12.0);
            int semitone = ((rel % 12) + 12) % 12;

            // Map 12 semitones to degree (1..7) + sharp (0 or +1)
            int[] degrees =     { 1, 1, 2, 2, 3, 4, 4, 5, 5, 6, 6, 7 };
            int[] accidentals = { 0, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 0 };

            p.Octave = oct;
            p.Degree = degrees[semitone];
            p.Accidental = accidentals[semitone];
            return p;
        }

        /// <summary>
        /// Resolves all notes in a ScoreEvent into KeyActionPlans with chord-aware +1 (High Do) optimization:
        /// - In "(1 5 +1)", chooses comma ',' (no LMB) for +1 so all 3 notes press simultaneously with zero mouse switching.
        /// - In "(+1 +3 +5)", chooses LMB+Z for +1 so all 3 notes share LMB and press simultaneously!
        /// </summary>
        public static List<KeyActionPlan> ResolveEventPlans(
            ScoreEvent evt,
            KeyBindingConfig keyConfig,
            HighOneStrategy highOneStrategy,
            bool currentLeftMouseHeld)
        {
            List<KeyActionPlan> plans = new List<KeyActionPlan>();
            if (evt == null || evt.IsRest || evt.Notes == null || evt.Notes.Count == 0) return plans;

            if (evt.Notes.Count == 1)
            {
                KeyActionPlan single = ResolveKeyAction(evt.Notes[0], keyConfig, highOneStrategy, currentLeftMouseHeld);
                if (single != null) plans.Add(single);
                return plans;
            }

            bool hasOtherHigh = false;
            bool hasOtherMid = false;
            for (int i = 0; i < evt.Notes.Count; i++)
            {
                NotePitch np = evt.Notes[i];
                if (np == null || np.IsRest) continue;
                if (np.Octave == 1 && np.Degree == 1) continue;
                if (np.Octave >= 1) hasOtherHigh = true;
                else if (np.Octave == 0) hasOtherMid = true;
            }

            for (int i = 0; i < evt.Notes.Count; i++)
            {
                NotePitch np = evt.Notes[i];
                if (np == null || np.IsRest) continue;

                bool hintLeftHeld = currentLeftMouseHeld;
                if (highOneStrategy == HighOneStrategy.AutoSmart && np.Octave == 1 && np.Degree == 1)
                {
                    if (hasOtherHigh && !hasOtherMid) hintLeftHeld = true;       // Share LMB with +2..+7
                    else if (hasOtherMid && !hasOtherHigh) hintLeftHeld = false; // Share no-mouse with 1..7 via ','
                }

                KeyActionPlan plan = ResolveKeyAction(np, keyConfig, highOneStrategy, hintLeftHeld);
                if (plan != null) plans.Add(plan);
            }

            return plans;
        }

        public static KeyActionPlan ResolveKeyAction(
            NotePitch pitch,
            KeyBindingConfig keyConfig,
            HighOneStrategy highOneStrategy,
            bool currentLeftMouseHeld)
        {
            if (pitch == null || pitch.IsRest) return null;

            KeyActionPlan plan = new KeyActionPlan();
            plan.Pitch = pitch;
            plan.NeedMiddleMouse = (pitch.Accidental > 0);

            if (pitch.Octave == -1)
            {
                // Low octave: Right Mouse Button + Z..M (0..6)
                plan.NeedRightMouse = true;
                plan.KeySlotIndex = pitch.Degree - 1;
            }
            else if (pitch.Octave == 0)
            {
                // Mid octave: No octave modifier + Z..M (0..6)
                plan.KeySlotIndex = pitch.Degree - 1;
            }
            else if (pitch.Octave == 1)
            {
                if (pitch.Degree == 1)
                {
                    // High 1 can be played via ',' (slot 7, no LMB) OR LMB + Z (slot 0)!
                    bool useComma = false;
                    if (highOneStrategy == HighOneStrategy.PreferComma)
                    {
                        useComma = true;
                    }
                    else if (highOneStrategy == HighOneStrategy.AlwaysLeftMouseZ)
                    {
                        useComma = false;
                    }
                    else
                    {
                        // AutoSmart: if LMB is already held from previous high note, stay on LMB+Z; otherwise use ','!
                        useComma = !currentLeftMouseHeld;
                    }

                    if (useComma)
                    {
                        plan.NeedLeftMouse = false;
                        plan.KeySlotIndex = 7; // ','
                    }
                    else
                    {
                        plan.NeedLeftMouse = true;
                        plan.KeySlotIndex = 0; // 'Z'
                    }
                }
                else
                {
                    // High 2..7: Left Mouse Button + X..M (1..6)
                    plan.NeedLeftMouse = true;
                    plan.KeySlotIndex = pitch.Degree - 1;
                }
            }
            else
            {
                // Double-High 1 (Octave == 2): Left Mouse Button + ',' (slot 7)
                plan.NeedLeftMouse = true;
                plan.KeySlotIndex = 7;
            }

            string keyName = (keyConfig != null && keyConfig.NoteKeys != null && plan.KeySlotIndex < keyConfig.NoteKeys.Length)
                ? keyConfig.NoteKeys[plan.KeySlotIndex]
                : GetDefaultKeyLabel(plan.KeySlotIndex);

            plan.KeyLabel = keyName;
            plan.VirtualKey = ParseVirtualKey(keyName);
            return plan;
        }

        private static string GetDefaultKeyLabel(int slot)
        {
            string[] defaults = { "Z", "X", "C", "V", "B", "N", "M", "," };
            if (slot >= 0 && slot < defaults.Length) return defaults[slot];
            return "Z";
        }

        public static ushort ParseVirtualKey(string keyText)
        {
            if (string.IsNullOrWhiteSpace(keyText)) return 0x5A; // Z
            string k = keyText.Trim().ToUpperInvariant();

            if (k.Length == 1)
            {
                char ch = k[0];
                if (ch >= 'A' && ch <= 'Z') return (ushort)ch;
                if (ch >= '0' && ch <= '9') return (ushort)ch;
                if (ch == ',') return 0xBC; // VK_OEM_COMMA
                if (ch == '.') return 0xBE; // VK_OEM_PERIOD
                if (ch == '/') return 0xBF; // VK_OEM_2
                if (ch == ';') return 0xBA; // VK_OEM_1
                if (ch == '\'') return 0xDE; // VK_OEM_7
                if (ch == '[') return 0xDB; // VK_OEM_4
                if (ch == ']') return 0xDD; // VK_OEM_6
                if (ch == '-') return 0xBD; // VK_OEM_MINUS
                if (ch == '=') return 0xBB; // VK_OEM_PLUS
            }

            switch (k)
            {
                case "COMMA": case "OEMCOMMA": return 0xBC;
                case "PERIOD": case "OEMPERIOD": return 0xBE;
                case "SPACE": return 0x20;
                case "TAB": return 0x09;
                case "ESC": case "ESCAPE": return 0x1B;
                case "F1": return 0x70;
                case "F2": return 0x71;
                case "F3": return 0x72;
                case "F4": return 0x73;
                case "F5": return 0x74;
                case "F6": return 0x75;
                case "F7": return 0x76;
                case "F8": return 0x77;
                case "F9": return 0x78;
                case "F10": return 0x79;
                case "F11": return 0x7A;
                case "F12": return 0x7B;
                case "INSERT": case "INS": return 0x2D;
                case "DELETE": case "DEL": return 0x2E;
                case "HOME": return 0x24;
                case "END": return 0x23;
                case "PAGEUP": case "PGUP": return 0x21;
                case "PAGEDOWN": case "PGDN": return 0x22;
                case "PAUSE": return 0x13;
                case "SCROLL": case "SCROLLLOCK": return 0x91;
                case "`": case "~": return 0xC0;
                case "NUMPAD0": return 0x60;
                case "NUMPAD1": return 0x61;
                case "NUMPAD2": return 0x62;
                case "NUMPAD3": return 0x63;
                case "NUMPAD4": return 0x64;
                case "NUMPAD5": return 0x65;
                case "NUMPAD6": return 0x66;
                case "NUMPAD7": return 0x67;
                case "NUMPAD8": return 0x68;
                case "NUMPAD9": return 0x69;
                default: return 0x5A;
            }
        }
    }
}
