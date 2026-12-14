using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Engine
{
    public class MidiImportResult
    {
        public string SuggestedTitle;
        public int Bpm;
        public string ScoreText;
        public int NoteCount;
        public int ChordCount;
        public int TransposeSemitones;
    }

    public static class MidiImporter
    {
        private class RawMidiNote
        {
            public long StartTick;
            public long EndTick;
            public int NoteNumber;
            public int Velocity;
            public int Channel;
        }

        public static MidiImportResult ImportMidiFile(string filePath)
        {
            return ImportMidiFile(filePath, true);
        }

        public static MidiImportResult ImportMidiFile(string filePath, bool preserveChords)
        {
            byte[] data = File.ReadAllBytes(filePath);
            int pos = 0;

            if (data.Length < 14 || ReadAscii(data, pos, 4) != "MThd")
            {
                throw new InvalidDataException("不是有效的标准 MIDI (.mid) 文件。");
            }
            pos += 4;

            int headerLen = ReadInt32BE(data, ref pos);
            int format = ReadUInt16BE(data, ref pos);
            int trackCount = ReadUInt16BE(data, ref pos);
            int division = ReadUInt16BE(data, ref pos);
            pos = 8 + headerLen;

            int ticksPerQuarter = (division & 0x8000) == 0 ? division : 480;
            if (ticksPerQuarter <= 0) ticksPerQuarter = 480;

            int detectedBpm = 100;
            bool foundTempo = false;
            List<RawMidiNote> allNotes = new List<RawMidiNote>();

            for (int t = 0; t < trackCount && pos + 8 <= data.Length; t++)
            {
                string chunkType = ReadAscii(data, pos, 4);
                pos += 4;
                int trackLen = ReadInt32BE(data, ref pos);
                int trackEnd = Math.Min(data.Length, pos + trackLen);

                if (chunkType != "MTrk")
                {
                    pos = trackEnd;
                    continue;
                }

                long tick = 0;
                byte runningStatus = 0;
                Dictionary<int, RawMidiNote> activeNotes = new Dictionary<int, RawMidiNote>();

                while (pos < trackEnd)
                {
                    int delta = ReadVarLen(data, ref pos, trackEnd);
                    tick += delta;
                    if (pos >= trackEnd) break;

                    byte status = data[pos];
                    if ((status & 0x80) != 0)
                    {
                        pos++;
                        if (status < 0xF0) runningStatus = status;
                    }
                    else
                    {
                        status = runningStatus;
                    }

                    if (status == 0xFF) // Meta event
                    {
                        if (pos >= trackEnd) break;
                        byte metaType = data[pos++];
                        int len = ReadVarLen(data, ref pos, trackEnd);
                        if (metaType == 0x51 && len == 3 && pos + 3 <= trackEnd && !foundTempo)
                        {
                            int microPerQuarter = (data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2];
                            if (microPerQuarter > 0)
                            {
                                detectedBpm = (int)Math.Round(60000000.0 / microPerQuarter);
                                if (detectedBpm < 30) detectedBpm = 30;
                                if (detectedBpm > 240) detectedBpm = 240;
                                foundTempo = true;
                            }
                        }
                        pos = Math.Min(trackEnd, pos + len);
                    }
                    else if (status == 0xF0 || status == 0xF7) // SysEx
                    {
                        int len = ReadVarLen(data, ref pos, trackEnd);
                        pos = Math.Min(trackEnd, pos + len);
                    }
                    else
                    {
                        int cmd = status & 0xF0;
                        int channel = status & 0x0F;

                        if (cmd == 0xC0 || cmd == 0xD0)
                        {
                            pos = Math.Min(trackEnd, pos + 1);
                        }
                        else if (pos + 2 <= trackEnd)
                        {
                            int d1 = data[pos++];
                            int d2 = data[pos++];

                            // Skip percussion channel 9 (MIDI channel 10)
                            if (channel == 9) continue;

                            int key = (channel << 8) | d1;
                            if (cmd == 0x90 && d2 > 0)
                            {
                                if (activeNotes.ContainsKey(key))
                                {
                                    activeNotes[key].EndTick = tick;
                                    allNotes.Add(activeNotes[key]);
                                    activeNotes.Remove(key);
                                }
                                RawMidiNote rn = new RawMidiNote();
                                rn.StartTick = tick;
                                rn.EndTick = tick + (ticksPerQuarter / 2);
                                rn.NoteNumber = d1;
                                rn.Velocity = d2;
                                rn.Channel = channel;
                                activeNotes[key] = rn;
                            }
                            else if (cmd == 0x80 || (cmd == 0x90 && d2 == 0))
                            {
                                if (activeNotes.ContainsKey(key))
                                {
                                    RawMidiNote rn = activeNotes[key];
                                    rn.EndTick = Math.Max(rn.StartTick + 1, tick);
                                    allNotes.Add(rn);
                                    activeNotes.Remove(key);
                                }
                            }
                        }
                        else
                        {
                            pos = trackEnd;
                        }
                    }
                }

                foreach (KeyValuePair<int, RawMidiNote> kv in activeNotes)
                {
                    allNotes.Add(kv.Value);
                }

                pos = trackEnd;
            }

            if (allNotes.Count == 0)
            {
                throw new InvalidDataException("该 MIDI 文件中未检测到可演奏音符（已自动过滤打击乐通道）。");
            }

            // Sort notes chronologically; for flute monophonic melody, pick highest pitch when simultaneous notes occur
            allNotes.Sort(delegate (RawMidiNote a, RawMidiNote b)
            {
                int cmp = a.StartTick.CompareTo(b.StartTick);
                if (cmp != 0) return cmp;
                return b.NoteNumber.CompareTo(a.NoteNumber); // Highest melody note first
            });

            // Auto-transpose into instrument range C3(48)..C6(84), preferring C4..C5 center (MIDI 66)
            int bestShift = FindBestOctaveTranspose(allNotes);

            // Group near-simultaneous notes (within 1/8th beat):
            // - preserveChords == true: keep up to 3 distinct pitches per chord (bass + inner + top melody) -> (1 3 5)
            // - preserveChords == false: keep highest melody note only
            List<List<RawMidiNote>> eventGroups = new List<List<RawMidiNote>>();
            long chordThreshold = Math.Max(1, ticksPerQuarter / 8);
            for (int i = 0; i < allNotes.Count; i++)
            {
                RawMidiNote cur = allNotes[i];
                if (eventGroups.Count > 0 && Math.Abs(cur.StartTick - eventGroups[eventGroups.Count - 1][0].StartTick) <= chordThreshold)
                {
                    List<RawMidiNote> grp = eventGroups[eventGroups.Count - 1];
                    if (preserveChords)
                    {
                        bool dupPitch = false;
                        for (int k = 0; k < grp.Count; k++)
                        {
                            if (grp[k].NoteNumber == cur.NoteNumber)
                            {
                                dupPitch = true;
                                if (cur.EndTick > grp[k].EndTick) grp[k].EndTick = cur.EndTick;
                                break;
                            }
                        }
                        if (!dupPitch) grp.Add(cur);
                    }
                    else
                    {
                        if (cur.NoteNumber > grp[0].NoteNumber)
                        {
                            grp[0] = cur;
                        }
                    }
                    continue;
                }

                List<RawMidiNote> fresh = new List<RawMidiNote>();
                fresh.Add(cur);
                eventGroups.Add(fresh);
            }

            // Convert to Jianpu text with 1/4-beat (sixteenth) quantization
            StringBuilder sb = new StringBuilder();
            string title = Path.GetFileNameWithoutExtension(filePath);
            sb.AppendFormat("// 由 MIDI 自动导入: {0} (八度移调: {1} 半音 · {2})\n", title, bestShift, preserveChords ? "保留和音" : "单旋律");
            sb.AppendFormat("@bpm {0}\n\n", detectedBpm);

            long cursorTick = eventGroups[0][0].StartTick;
            int tokensInLine = 0;
            int chordCount = 0;

            for (int i = 0; i < eventGroups.Count; i++)
            {
                List<RawMidiNote> grp = eventGroups[i];
                long startTick = grp[0].StartTick;

                // Insert rest if there is a gap
                double gapBeats = (startTick - cursorTick) / (double)ticksPerQuarter;
                if (gapBeats >= 0.20)
                {
                    double qGap = QuantizeBeat(gapBeats);
                    sb.Append(FormatTokenWithDuration("0", qGap));
                    sb.Append(" ");
                    tokensInLine++;
                }

                long maxEndTick = grp[0].EndTick;
                for (int k = 1; k < grp.Count; k++)
                {
                    if (grp[k].EndTick > maxEndTick) maxEndTick = grp[k].EndTick;
                }

                long nextStart = (i + 1 < eventGroups.Count) ? eventGroups[i + 1][0].StartTick : maxEndTick;
                long durTicks = Math.Min(Math.Max(maxEndTick - startTick, ticksPerQuarter / 4), Math.Max(nextStart - startTick, ticksPerQuarter / 4));
                double durBeats = QuantizeBeat(durTicks / (double)ticksPerQuarter);

                // Shift and deduplicate into playable range C3(48)..C6(84), sort low-to-high, cap at 3 notes (bass + mid + top)
                List<int> shiftedMidis = new List<int>();
                for (int k = 0; k < grp.Count; k++)
                {
                    int sm = grp[k].NoteNumber + bestShift;
                    while (sm < 48) sm += 12;
                    while (sm > 84) sm -= 12;
                    if (!shiftedMidis.Contains(sm)) shiftedMidis.Add(sm);
                }
                shiftedMidis.Sort();
                if (shiftedMidis.Count > 3)
                {
                    List<int> trimmed = new List<int>();
                    trimmed.Add(shiftedMidis[0]);                        // Bass
                    trimmed.Add(shiftedMidis[shiftedMidis.Count / 2]);   // Middle harmony
                    trimmed.Add(shiftedMidis[shiftedMidis.Count - 1]);   // Top melody
                    shiftedMidis = trimmed;
                }

                if (shiftedMidis.Count == 1)
                {
                    NotePitch np = ScoreParser.FromMidiNote(shiftedMidis[0]);
                    sb.Append(FormatTokenWithDuration(np.ToAsciiToken(), durBeats));
                }
                else
                {
                    chordCount++;
                    List<string> noteStrs = new List<string>();
                    for (int k = 0; k < shiftedMidis.Count; k++)
                    {
                        noteStrs.Add(ScoreParser.FromMidiNote(shiftedMidis[k]).ToAsciiToken());
                    }
                    sb.Append(FormatTokenWithDuration("(" + string.Join(" ", noteStrs.ToArray()) + ")", durBeats));
                }

                sb.Append(" ");
                tokensInLine++;

                cursorTick = startTick + (long)Math.Round(durBeats * ticksPerQuarter);

                if (tokensInLine >= 10)
                {
                    sb.Append("\n");
                    tokensInLine = 0;
                }
            }

            MidiImportResult res = new MidiImportResult();
            res.SuggestedTitle = title;
            res.Bpm = detectedBpm;
            res.ScoreText = sb.ToString().Trim();
            res.NoteCount = eventGroups.Count;
            res.ChordCount = chordCount;
            res.TransposeSemitones = bestShift;
            return res;
        }

        private static int FindBestOctaveTranspose(List<RawMidiNote> notes)
        {
            int bestShift = 0;
            int bestScore = int.MinValue;

            for (int shift = -24; shift <= 24; shift += 12)
            {
                int inRange = 0;
                double distSum = 0;
                for (int i = 0; i < notes.Count; i++)
                {
                    int m = notes[i].NoteNumber + shift;
                    if (m >= 48 && m <= 84) inRange++;
                    distSum += Math.Abs(m - 67); // Center around G4
                }
                int score = inRange * 100 - (int)(distSum / Math.Max(1, notes.Count));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestShift = shift;
                }
            }
            return bestShift;
        }

        private static double QuantizeBeat(double rawBeats)
        {
            double q = Math.Round(rawBeats * 4.0) / 4.0;
            if (q < 0.25) q = 0.25;
            if (q > 4.0) q = 4.0;
            return q;
        }

        private static string FormatTokenWithDuration(string pitchToken, double beats)
        {
            if (Math.Abs(beats - 0.25) < 0.05) return pitchToken + "//";
            if (Math.Abs(beats - 0.5) < 0.05) return pitchToken + "/";
            if (Math.Abs(beats - 0.75) < 0.05) return pitchToken + "/.";
            if (Math.Abs(beats - 1.0) < 0.05) return pitchToken;
            if (Math.Abs(beats - 1.5) < 0.05) return pitchToken + "=";
            if (Math.Abs(beats - 2.0) < 0.05) return pitchToken + "-";
            if (Math.Abs(beats - 2.5) < 0.05) return pitchToken + "-=";
            if (Math.Abs(beats - 3.0) < 0.05) return pitchToken + "--";
            if (Math.Abs(beats - 4.0) < 0.05) return pitchToken + "---";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}*{1:0.##}", pitchToken, beats);
        }

        private static string ReadAscii(byte[] data, int offset, int count)
        {
            return Encoding.ASCII.GetString(data, offset, count);
        }

        private static int ReadInt32BE(byte[] data, ref int pos)
        {
            int val = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
            pos += 4;
            return val;
        }

        private static int ReadUInt16BE(byte[] data, ref int pos)
        {
            int val = (data[pos] << 8) | data[pos + 1];
            pos += 2;
            return val;
        }

        private static int ReadVarLen(byte[] data, ref int pos, int maxPos)
        {
            int val = 0;
            int guard = 0;
            while (pos < maxPos && guard < 5)
            {
                byte b = data[pos++];
                val = (val << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) break;
                guard++;
            }
            return val;
        }
    }
}
