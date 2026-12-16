using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Engine
{
    public class PlaybackEngine : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private readonly Win32Input _input = new Win32Input();
        private readonly MidiAudioPreview _audio = new MidiAudioPreview();
        private readonly object _controlLock = new object();

        private Thread _workerThread;
        private volatile PlaybackState _state = PlaybackState.Stopped;
        private volatile PlaybackMode _mode = PlaybackMode.LiveGameInput;
        private volatile bool _stopRequested;
        private volatile bool _pauseRequested;

        private ParsedScore _currentScore;
        private string _currentSongName = "";
        private KeyBindingConfig _keyConfig = new KeyBindingConfig();
        private PlaybackSettings _settings = new PlaybackSettings();
        private int _resumeEventIndex = 0;

        public event Action<PlaybackStatusSnapshot> StatusChanged;
        public event Action<string> FocusAutoPaused;

        public PlaybackState State
        {
            get { return _state; }
        }

        public PlaybackMode Mode
        {
            get { return _mode; }
        }

        public void PlaySinglePreviewNote(NotePitch pitch, int gmProgram)
        {
            if (pitch == null || pitch.IsRest) return;
            int midi = pitch.ToMidiNote();
            _audio.NoteOn(midi, 108, gmProgram);
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(380);
                _audio.NoteOff(midi);
            });
        }

        public void PlayChordPreviewNotes(List<NotePitch> pitches, int gmProgram)
        {
            if (pitches == null || pitches.Count == 0) return;
            List<int> midis = new List<int>();
            for (int i = 0; i < pitches.Count; i++)
            {
                if (pitches[i] != null && !pitches[i].IsRest)
                {
                    int m = pitches[i].ToMidiNote();
                    if (!midis.Contains(m)) midis.Add(m);
                }
            }
            if (midis.Count == 0) return;

            for (int i = 0; i < midis.Count; i++)
            {
                _audio.NoteOn(midis[i], 104, gmProgram);
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(520);
                for (int i = 0; i < midis.Count; i++)
                {
                    _audio.NoteOff(midis[i]);
                }
            });
        }

        public void StartOrTogglePause(
            string songName,
            ParsedScore score,
            KeyBindingConfig keyConfig,
            PlaybackSettings settings,
            PlaybackMode mode,
            int countdownOverrideMs)
        {
            lock (_controlLock)
            {
                if (_state == PlaybackState.Playing)
                {
                    _pauseRequested = true;
                    return;
                }

                if (_state == PlaybackState.Paused && _mode == mode && _currentScore != null && _currentSongName == songName &&
                    score != null && score.Events.Count == _currentScore.Events.Count)
                {
                    _currentScore = score;
                    _keyConfig = keyConfig;
                    _settings = settings;
                    StartWorkerLocked(countdownOverrideMs);
                    return;
                }

                // Fresh start
                StopWorkerInternal();
                if (score == null || score.Events.Count == 0) return;

                _currentSongName = songName;
                _currentScore = score;
                _keyConfig = keyConfig;
                _settings = settings;
                _mode = mode;
                _resumeEventIndex = 0;

                StartWorkerLocked(countdownOverrideMs);
            }
        }

        public void Pause()
        {
            lock (_controlLock)
            {
                if (_state == PlaybackState.Playing)
                {
                    _pauseRequested = true;
                }
            }
        }

        public void SeekToRatio(
            string songName,
            ParsedScore score,
            KeyBindingConfig keyConfig,
            PlaybackSettings settings,
            double ratio)
        {
            if (score == null || score.Events.Count == 0) return;
            double clamped = Math.Max(0.0, Math.Min(1.0, ratio));
            int targetIdx = (int)Math.Floor(clamped * Math.Max(0, score.Events.Count - 1));

            lock (_controlLock)
            {
                bool wasPlaying = (_state == PlaybackState.Playing);
                PlaybackMode prevMode = _mode;

                if (wasPlaying)
                {
                    StopWorkerInternal();
                }

                _currentSongName = songName;
                _currentScore = score;
                _keyConfig = keyConfig;
                _settings = settings;
                _resumeEventIndex = targetIdx;

                if (wasPlaying)
                {
                    StartWorkerLocked(0);
                }
                else
                {
                    _state = (targetIdx > 0) ? PlaybackState.Paused : PlaybackState.Stopped;
                    string lbl = score.Events[targetIdx].GetDisplayLabel();
                    EmitSnapshot(targetIdx, lbl, BuildUpcomingText(score, targetIdx + 1), false, false, false, new List<int>(), 0);
                }
            }
        }

        public void Stop()
        {
            lock (_controlLock)
            {
                StopWorkerInternal();
                _resumeEventIndex = 0;
                _state = PlaybackState.Stopped;
                EmitSnapshot(0, "-", BuildUpcomingText(_currentScore, 0), false, false, false, new List<int>(), 0);
            }
        }

        private void StartWorkerLocked(int countdownOverrideMs)
        {
            _stopRequested = false;
            _pauseRequested = false;
            _state = PlaybackState.Playing;

            int countdown = countdownOverrideMs >= 0 ? countdownOverrideMs : _settings.CountdownMs;
            if (_mode == PlaybackMode.AudioPreview) countdown = 0;

            _workerThread = new Thread(delegate () { PlaybackLoop(countdown); });
            _workerThread.IsBackground = true;
            _workerThread.Priority = ThreadPriority.AboveNormal;
            _workerThread.Start();
        }

        private void StopWorkerInternal()
        {
            _stopRequested = true;
            _pauseRequested = false;

            Thread t = _workerThread;
            if (t != null && t.IsAlive && t != Thread.CurrentThread)
            {
                Monitor.Exit(_controlLock);
                try
                {
                    t.Join(1200);
                }
                finally
                {
                    Monitor.Enter(_controlLock);
                }
            }
            _workerThread = null;
            _input.ReleaseAll(_settings != null && _settings.MouseMode == (int)MouseModifierMode.Toggle);
            _audio.AllNotesOff();
        }

        private void PlaybackLoop(int countdownMs)
        {
            bool timerBoosted = false;
            bool toggleMode = (_settings.MouseMode == (int)MouseModifierMode.Toggle);
            bool liveMode = (_mode == PlaybackMode.LiveGameInput);

            try
            {
                timerBoosted = (Win32Input.timeBeginPeriod(1) == 0);

                // Optional countdown before sending real game inputs
                if (countdownMs > 0)
                {
                    Stopwatch cdSw = Stopwatch.StartNew();
                    while (cdSw.ElapsedMilliseconds < countdownMs)
                    {
                        if (_stopRequested || _pauseRequested) break;
                        int remain = (int)Math.Max(0, countdownMs - cdSw.ElapsedMilliseconds);
                        EmitSnapshot(
                            _resumeEventIndex,
                            string.Format("准备 {0:0.0}s", remain / 1000.0),
                            BuildUpcomingText(_currentScore, _resumeEventIndex),
                            false, false, false, new List<int>(), remain);
                        Thread.Sleep(40);
                    }
                }

                if (_stopRequested || _pauseRequested)
                {
                    FinalizePauseOrStop(toggleMode);
                    return;
                }

                bool virtualLeftHeld = false;
                bool virtualMiddleHeld = false;
                bool virtualRightHeld = false;
                IntPtr lockedTargetHwnd = (liveMode && _settings.AutoPauseOnFocusChange) ? GetForegroundWindow() : IntPtr.Zero;

                do
                {
                    for (int idx = _resumeEventIndex; idx < _currentScore.Events.Count; idx++)
                    {
                        if (_stopRequested || _pauseRequested)
                        {
                            _resumeEventIndex = idx;
                            FinalizePauseOrStop(toggleMode);
                            return;
                        }

                        if (liveMode && _settings.AutoPauseOnFocusChange && lockedTargetHwnd != IntPtr.Zero)
                        {
                            IntPtr curFg = GetForegroundWindow();
                            if (curFg != IntPtr.Zero && curFg != lockedTargetHwnd)
                            {
                                _pauseRequested = true;
                                _resumeEventIndex = idx;
                                FinalizePauseOrStop(toggleMode);
                                Action<string> fp = FocusAutoPaused;
                                if (fp != null) { try { fp("检测到切出目标游戏窗口，已自动暂停并松开全部键鼠（防误打字）"); } catch { } }
                                return;
                            }
                        }

                        ScoreEvent evt = _currentScore.Events[idx];
                        double effectiveBpm = ComputeEffectiveBpm(_currentScore, _settings, evt, idx);
                        double msPerBeat = 60000.0 / effectiveBpm;
                        double eventDurationMs = Math.Max(30.0, evt.Beats * msPerBeat);

                        Stopwatch eventSw = Stopwatch.StartNew();

                        if (evt.IsRest)
                        {
                            // Release mouse modifiers on long rests so mouse isn't held unnecessarily
                            if (eventDurationMs >= 260 && (virtualLeftHeld || virtualMiddleHeld || virtualRightHeld))
                            {
                                if (liveMode) _input.SetMouseButton(false, false, false, toggleMode);
                                virtualLeftHeld = virtualMiddleHeld = virtualRightHeld = false;
                            }

                            EmitSnapshot(
                                idx,
                                "休止",
                                BuildUpcomingText(_currentScore, idx + 1),
                                virtualLeftHeld, virtualMiddleHeld, virtualRightHeld,
                                new List<int>(), 0);

                            PreciseWait(eventSw, eventDurationMs);
                            continue;
                        }

                        // Resolve plans for all notes in this event (chord-aware +1 optimization)
                        List<KeyActionPlan> plans = ScoreParser.ResolveEventPlans(
                            evt,
                            _keyConfig,
                            (HighOneStrategy)_settings.HighOneMode,
                            virtualLeftHeld);

                        if (plans.Count == 0)
                        {
                            PreciseWait(eventSw, eventDurationMs);
                            continue;
                        }

                        // Compute hold time (Sustain vs Tap)
                        double holdMs;
                        int minGap = Math.Max(10, _settings.MinReleaseGapMs);
                        if (_settings.PressStyle == (int)NotePressStyle.Tap)
                        {
                            holdMs = Math.Min(_settings.TapHoldMs, Math.Max(18.0, eventDurationMs - minGap));
                        }
                        else
                        {
                            double ratio = _settings.SustainRatio;
                            if (ratio < 0.25) ratio = 0.25;
                            if (ratio > 0.96) ratio = 0.96;
                            holdMs = Math.Min(eventDurationMs * ratio, Math.Max(22.0, eventDurationMs - minGap));
                        }

                        // Optional organic breath humanization (deterministic subtle phrasing without tempo drift)
                        if (_settings.HumanizePlayback && eventDurationMs >= 160.0)
                        {
                            double jitter = (((idx * 37 + 13) % 9) - 4) * 1.1; // -4.4ms .. +4.4ms
                            if (evt.Beats >= 1.5) jitter -= 14.0; // Natural breath release before next phrase
                            holdMs = Math.Max(24.0, Math.Min(eventDurationMs - Math.Max(12, minGap), holdMs + jitter));
                        }

                        if (!liveMode)
                        {
                            // Audio preview mode: true polyphonic simultaneous chord playback across all octaves!
                            List<int> activeSlots = new List<int>();
                            bool prevLeft = false, prevMid = false, prevRight = false;
                            for (int p = 0; p < plans.Count; p++)
                            {
                                if (!activeSlots.Contains(plans[p].KeySlotIndex)) activeSlots.Add(plans[p].KeySlotIndex);
                                if (plans[p].NeedLeftMouse) prevLeft = true;
                                if (plans[p].NeedMiddleMouse) prevMid = true;
                                if (plans[p].NeedRightMouse) prevRight = true;
                                _audio.NoteOn(plans[p].Pitch.ToMidiNote(), 106, _settings.PreviewInstrument);
                            }

                            EmitSnapshot(
                                idx,
                                evt.GetDisplayLabel(),
                                BuildUpcomingText(_currentScore, idx + 1),
                                prevLeft, prevMid, prevRight,
                                activeSlots, 0);

                            double elapsedPreview = eventSw.Elapsed.TotalMilliseconds;
                            PreciseWait(eventSw, Math.Min(eventDurationMs - 4.0, elapsedPreview + holdMs));

                            for (int p = 0; p < plans.Count; p++)
                            {
                                _audio.NoteOff(plans[p].Pitch.ToMidiNote());
                            }
                        }
                        else
                        {
                            // Live game mode: group notes by mouse modifier (LMB/MMB/RMB).
                            // - Single group (e.g. (1 3 5), (+1 +3 +5), (1 5 +1)): 100% simultaneous multi-key press!
                            // - Multiple groups (e.g. (-5 1 3), (1 #4 5)): smart low-to-high fast-roll chord so every octave & accidental is exact!
                            List<List<KeyActionPlan>> modGroups = GroupChordPlansByModifier(plans);
                            double targetHoldEndMs = Math.Min(eventDurationMs - 4.0, holdMs);
                            int rollBaseMs = _settings.ChordRollMs;
                            if (rollBaseMs < 12) rollBaseMs = 28;
                            if (rollBaseMs > 100) rollBaseMs = 100;

                            for (int g = 0; g < modGroups.Count; g++)
                            {
                                if (_stopRequested || _pauseRequested)
                                {
                                    _resumeEventIndex = idx;
                                    FinalizePauseOrStop(toggleMode);
                                    return;
                                }

                                List<KeyActionPlan> grp = modGroups[g];
                                bool needLeft = grp[0].NeedLeftMouse;
                                bool needMiddle = grp[0].NeedMiddleMouse;
                                bool needRight = grp[0].NeedRightMouse;

                                bool modifierChanged = (needLeft != virtualLeftHeld) ||
                                                       (needMiddle != virtualMiddleHeld) ||
                                                       (needRight != virtualRightHeld);

                                if (modifierChanged)
                                {
                                    _input.SetMouseButton(needLeft, needMiddle, needRight, toggleMode);
                                    virtualLeftHeld = needLeft;
                                    virtualMiddleHeld = needMiddle;
                                    virtualRightHeld = needRight;

                                    int leadMs = Math.Max(0, _settings.ModifierLeadMs);
                                    if (leadMs > 0)
                                    {
                                        PreciseSleep(leadMs);
                                    }
                                }

                                if (_stopRequested || _pauseRequested)
                                {
                                    _resumeEventIndex = idx;
                                    FinalizePauseOrStop(toggleMode);
                                    return;
                                }

                                // Press all unique keys in this modifier group in ONE atomic SendInput syscall!
                                List<int> activeSlots = new List<int>();
                                List<ushort> pressedVks = new List<ushort>();
                                for (int p = 0; p < grp.Count; p++)
                                {
                                    if (!activeSlots.Contains(grp[p].KeySlotIndex)) activeSlots.Add(grp[p].KeySlotIndex);
                                    if (!pressedVks.Contains(grp[p].VirtualKey)) pressedVks.Add(grp[p].VirtualKey);
                                }
                                _input.KeysDown(pressedVks);

                                EmitSnapshot(
                                    idx,
                                    evt.GetDisplayLabel(),
                                    BuildUpcomingText(_currentScore, idx + 1),
                                    virtualLeftHeld, virtualMiddleHeld, virtualRightHeld,
                                    activeSlots, 0);

                                bool isLastGroup = (g == modGroups.Count - 1);
                                if (!isLastGroup)
                                {
                                    double nowMs = eventSw.Elapsed.TotalMilliseconds;
                                    double remainForChord = Math.Max(18.0, targetHoldEndMs - nowMs);
                                    int groupsRemaining = modGroups.Count - g;
                                    double sliceMs = Math.Min(rollBaseMs, Math.Max(16.0, remainForChord / (groupsRemaining + 0.6)));
                                    PreciseWait(eventSw, nowMs + sliceMs);

                                    _input.KeysUp(pressedVks);

                                    // Brief modifier settle before switching mouse button for next octave group
                                    int midTail = Math.Min(8, Math.Max(0, _settings.ModifierTailMs));
                                    if (midTail > 0) PreciseSleep(midTail);
                                }
                                else
                                {
                                    double nowMs = eventSw.Elapsed.TotalMilliseconds;
                                    double finalTarget = Math.Max(nowMs + Math.Min(24.0, Math.Max(14.0, eventDurationMs - nowMs - 4.0)), targetHoldEndMs);
                                    PreciseWait(eventSw, Math.Min(eventDurationMs - 4.0, finalTarget));

                                    _input.KeysUp(pressedVks);
                                }
                            }
                        }

                        // Decide whether to release mouse modifiers or smoothly keep holding into the next note
                        bool releaseModifiersNow = !_settings.KeepMouseModifierHeld;
                        if (!releaseModifiersNow && idx + 1 < _currentScore.Events.Count)
                        {
                            ScoreEvent nextEvt = _currentScore.Events[idx + 1];
                            if (!nextEvt.IsRest)
                            {
                                List<KeyActionPlan> nextPlans = ScoreParser.ResolveEventPlans(
                                    nextEvt,
                                    _keyConfig,
                                    (HighOneStrategy)_settings.HighOneMode,
                                    virtualLeftHeld);
                                if (nextPlans.Count > 0)
                                {
                                    List<List<KeyActionPlan>> nextGroups = GroupChordPlansByModifier(nextPlans);
                                    KeyActionPlan nextFirst = nextGroups[0][0];
                                    if (nextFirst.NeedLeftMouse != virtualLeftHeld ||
                                        nextFirst.NeedMiddleMouse != virtualMiddleHeld ||
                                        nextFirst.NeedRightMouse != virtualRightHeld)
                                    {
                                        releaseModifiersNow = true;
                                    }
                                }
                            }
                        }
                        else if (idx + 1 >= _currentScore.Events.Count)
                        {
                            releaseModifiersNow = true;
                        }

                        if (releaseModifiersNow && (virtualLeftHeld || virtualMiddleHeld || virtualRightHeld))
                        {
                            int tailMs = Math.Max(0, _settings.ModifierTailMs);
                            if (liveMode && tailMs > 0)
                            {
                                PreciseSleep(Math.Min(tailMs, (int)Math.Max(0, eventDurationMs - eventSw.Elapsed.TotalMilliseconds - 2)));
                            }
                            if (liveMode)
                            {
                                _input.SetMouseButton(false, false, false, toggleMode);
                            }
                            virtualLeftHeld = virtualMiddleHeld = virtualRightHeld = false;
                        }

                        // Update UI showing keys released between notes
                        EmitSnapshot(
                            idx,
                            evt.GetDisplayLabel(),
                            BuildUpcomingText(_currentScore, idx + 1),
                            virtualLeftHeld, virtualMiddleHeld, virtualRightHeld,
                            new List<int>(), 0);

                        // Wait remaining beat duration
                        PreciseWait(eventSw, eventDurationMs);
                    }

                    _resumeEventIndex = 0;
                }
                while (_settings.LoopPlayback && !_stopRequested && !_pauseRequested);

                // Finished cleanly
                _input.ReleaseAll(toggleMode);
                _audio.AllNotesOff();
                _state = PlaybackState.Stopped;
                EmitSnapshot(_currentScore.Events.Count, "演奏完成", "", false, false, false, new List<int>(), 0);
            }
            finally
            {
                _input.ReleaseAll(toggleMode);
                _audio.AllNotesOff();
                if (timerBoosted)
                {
                    Win32Input.timeEndPeriod(1);
                }
            }
        }

        /// <summary>
        /// Groups chord KeyActionPlans by their required mouse modifier state (LMB/MMB/RMB),
        /// ordered from lowest pitch group to highest pitch group so bass enters first and melody sustains longest.
        /// </summary>
        public static List<List<KeyActionPlan>> GroupChordPlansByModifier(List<KeyActionPlan> plans)
        {
            List<List<KeyActionPlan>> groups = new List<List<KeyActionPlan>>();
            if (plans == null || plans.Count == 0) return groups;

            for (int i = 0; i < plans.Count; i++)
            {
                KeyActionPlan p = plans[i];
                List<KeyActionPlan> matched = null;
                for (int g = 0; g < groups.Count; g++)
                {
                    KeyActionPlan head = groups[g][0];
                    if (head.NeedLeftMouse == p.NeedLeftMouse &&
                        head.NeedMiddleMouse == p.NeedMiddleMouse &&
                        head.NeedRightMouse == p.NeedRightMouse)
                    {
                        matched = groups[g];
                        break;
                    }
                }
                if (matched == null)
                {
                    matched = new List<KeyActionPlan>();
                    groups.Add(matched);
                }
                matched.Add(p);
            }

            if (groups.Count > 1)
            {
                groups.Sort(delegate (List<KeyActionPlan> a, List<KeyActionPlan> b)
                {
                    int minA = int.MaxValue;
                    for (int i = 0; i < a.Count; i++)
                    {
                        int m = a[i].Pitch != null ? a[i].Pitch.ToMidiNote() : 60;
                        if (m < minA) minA = m;
                    }
                    int minB = int.MaxValue;
                    for (int i = 0; i < b.Count; i++)
                    {
                        int m = b[i].Pitch != null ? b[i].Pitch.ToMidiNote() : 60;
                        if (m < minB) minB = m;
                    }
                    return minA.CompareTo(minB);
                });
            }

            return groups;
        }

        private void FinalizePauseOrStop(bool toggleMode)
        {
            _input.ReleaseAll(toggleMode);
            _audio.AllNotesOff();
            if (_pauseRequested && !_stopRequested)
            {
                _state = PlaybackState.Paused;
                EmitSnapshot(
                    _resumeEventIndex,
                    "已暂停",
                    BuildUpcomingText(_currentScore, _resumeEventIndex),
                    false, false, false, new List<int>(), 0);
            }
            else
            {
                _resumeEventIndex = 0;
                _state = PlaybackState.Stopped;
                EmitSnapshot(0, "-", BuildUpcomingText(_currentScore, 0), false, false, false, new List<int>(), 0);
            }
        }

        private void PreciseWait(Stopwatch sw, double targetMs)
        {
            while (!_stopRequested && !_pauseRequested)
            {
                double remain = targetMs - sw.Elapsed.TotalMilliseconds;
                if (remain <= 0.5) break;
                if (remain > 16.0)
                {
                    Thread.Sleep(Math.Min(12, (int)(remain - 8.0)));
                }
                else if (remain > 2.5)
                {
                    Thread.Sleep(1);
                }
                else
                {
                    Thread.SpinWait(40);
                }
            }
        }

        private void PreciseSleep(int ms)
        {
            if (ms <= 0) return;
            Stopwatch sw = Stopwatch.StartNew();
            PreciseWait(sw, ms);
        }

        private string BuildUpcomingText(ParsedScore score, int startIndex)
        {
            if (score == null || score.Events.Count == 0) return "";
            StringBuilder sb = new StringBuilder();
            int count = 0;
            for (int i = startIndex; i < score.Events.Count && count < 8; i++)
            {
                if (score.Events[i].IsRest) continue;
                if (sb.Length > 0) sb.Append("  ");
                sb.Append(score.Events[i].GetDisplayLabel());
                count++;
            }
            return sb.ToString();
        }

        public static double ComputeEffectiveBpm(ParsedScore score, PlaybackSettings settings, ScoreEvent evt, int eventIdx)
        {
            double baseBpm = (score != null && score.Bpm >= 20) ? score.Bpm : 80.0;
            double speed = (settings != null) ? settings.SpeedMultiplier : 1.0;
            if (speed < 0.25) speed = 0.25;
            if (speed > 3.0) speed = 3.0;

            int mode = (settings != null) ? settings.SpeedMode : (int)SpeedControlMode.Constant;
            double effective = baseBpm * speed;

            if (mode == (int)SpeedControlMode.Curve)
            {
                double progress = 0.0;
                if (score != null && score.TotalBeats > 0.01 && evt != null)
                {
                    progress = Math.Max(0.0, Math.Min(1.0, evt.StartBeat / score.TotalBeats));
                }
                else if (score != null && score.Events != null && score.Events.Count > 1)
                {
                    progress = Math.Max(0.0, Math.Min(1.0, (double)eventIdx / (score.Events.Count - 1)));
                }
                double curveMult = SpeedCurveHelper.Evaluate(settings != null ? settings.ActiveSpeedCurve : null, progress);
                effective = baseBpm * speed * curveMult;
            }
            else if (mode == (int)SpeedControlMode.SectionBpm && evt != null)
            {
                double secBpm = (evt.EventBpm >= 20 && evt.EventBpm <= 360) ? evt.EventBpm : baseBpm;
                double secScale = (evt.EventSpeedScale >= 0.25 && evt.EventSpeedScale <= 3.0) ? evt.EventSpeedScale : 1.0;
                effective = secBpm * speed * secScale;
            }

            if (effective < 20.0) effective = 20.0;
            if (effective > 480.0) effective = 480.0;
            return effective;
        }

        public static double EstimateTotalSeconds(ParsedScore score, PlaybackSettings settings)
        {
            if (score == null || score.Events == null || score.Events.Count == 0) return 0.0;
            double totalMs = 0.0;
            for (int i = 0; i < score.Events.Count; i++)
            {
                ScoreEvent evt = score.Events[i];
                double effBpm = ComputeEffectiveBpm(score, settings, evt, i);
                totalMs += Math.Max(30.0, evt.Beats * (60000.0 / effBpm));
            }
            return totalMs / 1000.0;
        }

        private void EmitSnapshot(
            int eventIdx,
            string currentNote,
            string upcoming,
            bool left,
            bool middle,
            bool right,
            List<int> activeSlots,
            int countdownRemain)
        {
            Action<PlaybackStatusSnapshot> handler = StatusChanged;
            if (handler == null) return;

            int total = (_currentScore != null) ? _currentScore.Events.Count : 0;
            ScoreEvent curEvt = (_currentScore != null && eventIdx >= 0 && eventIdx < _currentScore.Events.Count)
                ? _currentScore.Events[eventIdx]
                : null;
            PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
            snap.State = _state;
            snap.Mode = _mode;
            snap.SongName = _currentSongName;
            snap.CurrentEventIndex = eventIdx;
            snap.TotalEvents = total;
            snap.ProgressRatio = (total > 0) ? Math.Min(1.0, Math.Max(0.0, (double)eventIdx / total)) : 0.0;
            snap.CurrentNoteDisplay = currentNote;
            snap.UpcomingNotesDisplay = upcoming;
            snap.CurrentLyric = (curEvt != null) ? (curEvt.LyricLine ?? "") : "";
            snap.LeftMouseDown = left;
            snap.MiddleMouseDown = middle;
            snap.RightMouseDown = right;
            snap.ActiveKeySlots = activeSlots;
            snap.CountdownRemainingMs = countdownRemain;
            snap.EffectiveBpm = (_currentScore != null)
                ? (int)Math.Round(ComputeEffectiveBpm(_currentScore, _settings, curEvt, eventIdx))
                : 80;

            try { handler(snap); } catch { }
        }

        public void Dispose()
        {
            Stop();
            _audio.Dispose();
        }
    }
}
