using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using AutoInstrumentPlayer.Models;

namespace AutoInstrumentPlayer.Engine
{
    public class PlaybackEngine : IDisposable
    {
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

                // Route to Suona Vertical Mouse Pitch Slider Engine when selected!
                if (_settings.InstrumentMode == (int)InstrumentPlayMode.SuonaMouseSlider)
                {
                    RunSuonaSliderLoop(liveMode);
                    return;
                }

                bool virtualLeftHeld = false;
                bool virtualMiddleHeld = false;
                bool virtualRightHeld = false;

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

                        ScoreEvent evt = _currentScore.Events[idx];
                        double speed = _settings.SpeedMultiplier;
                        if (speed < 0.25) speed = 0.25;
                        if (speed > 3.0) speed = 3.0;

                        double msPerBeat = (60000.0 / Math.Max(20, _currentScore.Bpm)) / speed;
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

                        // Resolve plans for all notes in this event (single note or chord)
                        List<KeyActionPlan> plans = new List<KeyActionPlan>();
                        for (int n = 0; n < evt.Notes.Count; n++)
                        {
                            KeyActionPlan plan = ScoreParser.ResolveKeyAction(
                                evt.Notes[n],
                                _keyConfig,
                                (HighOneStrategy)_settings.HighOneMode,
                                virtualLeftHeld);
                            if (plan != null) plans.Add(plan);
                        }

                        if (plans.Count == 0)
                        {
                            PreciseWait(eventSw, eventDurationMs);
                            continue;
                        }

                        // Determine combined mouse modifiers needed for primary note
                        bool needLeft = plans[0].NeedLeftMouse;
                        bool needMiddle = plans[0].NeedMiddleMouse;
                        bool needRight = plans[0].NeedRightMouse;

                        bool modifierChanged = (needLeft != virtualLeftHeld) ||
                                               (needMiddle != virtualMiddleHeld) ||
                                               (needRight != virtualRightHeld);

                        if (modifierChanged)
                        {
                            if (liveMode)
                            {
                                _input.SetMouseButton(needLeft, needMiddle, needRight, toggleMode);
                            }
                            virtualLeftHeld = needLeft;
                            virtualMiddleHeld = needMiddle;
                            virtualRightHeld = needRight;

                            // Wait modifier lead time so the game UI registers octave/semitone switch before key down
                            int leadMs = Math.Max(0, _settings.ModifierLeadMs);
                            if (liveMode && leadMs > 0)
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

                        // Press note keys (or MIDI audio preview)
                        List<int> activeSlots = new List<int>();
                        for (int p = 0; p < plans.Count; p++)
                        {
                            activeSlots.Add(plans[p].KeySlotIndex);
                            if (liveMode)
                            {
                                _input.KeyDown(plans[p].VirtualKey);
                            }
                            else
                            {
                                _audio.NoteOn(plans[p].Pitch.ToMidiNote(), 106, _settings.PreviewInstrument);
                            }
                        }

                        EmitSnapshot(
                            idx,
                            evt.GetDisplayLabel(),
                            BuildUpcomingText(_currentScore, idx + 1),
                            virtualLeftHeld, virtualMiddleHeld, virtualRightHeld,
                            activeSlots, 0);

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

                        double elapsedSoFar = eventSw.Elapsed.TotalMilliseconds;
                        PreciseWait(eventSw, Math.Min(eventDurationMs - 4.0, elapsedSoFar + holdMs));

                        // Release note keys
                        for (int p = 0; p < plans.Count; p++)
                        {
                            if (liveMode)
                            {
                                _input.KeyUp(plans[p].VirtualKey);
                            }
                            else
                            {
                                _audio.NoteOff(plans[p].Pitch.ToMidiNote());
                            }
                        }

                        // Decide whether to release mouse modifiers or smoothly keep holding into the next note
                        bool releaseModifiersNow = !_settings.KeepMouseModifierHeld;
                        if (!releaseModifiersNow && idx + 1 < _currentScore.Events.Count)
                        {
                            ScoreEvent nextEvt = _currentScore.Events[idx + 1];
                            if (!nextEvt.IsRest)
                            {
                                KeyActionPlan nextPlan = ScoreParser.ResolveKeyAction(
                                    nextEvt.Notes[0],
                                    _keyConfig,
                                    (HighOneStrategy)_settings.HighOneMode,
                                    virtualLeftHeld);
                                if (nextPlan != null &&
                                    (nextPlan.NeedLeftMouse != virtualLeftHeld ||
                                     nextPlan.NeedMiddleMouse != virtualMiddleHeld ||
                                     nextPlan.NeedRightMouse != virtualRightHeld))
                                {
                                    releaseModifiersNow = true;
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

        public static int ComputeBestSuonaTranspose(ParsedScore score, bool autoFitOctave, int manualShift)
        {
            if (score == null || score.Events == null) return manualShift;
            if (!autoFitOctave) return manualShift;

            // Suona vertical bar spans 24 semitones: Low 1 (MIDI 48) -> Mid 1 (MIDI 60) -> High 1 (MIDI 72)
            int[] candidateOctaves = new int[] { 0, -12, 12 };
            int bestShift = 0;
            int bestScore = int.MinValue;

            for (int c = 0; c < candidateOctaves.Length; c++)
            {
                int shift = candidateOctaves[c] + manualShift;
                int inRange = 0;
                double distFromCenter = 0.0;
                int total = 0;

                for (int i = 0; i < score.Events.Count; i++)
                {
                    if (score.Events[i].IsRest) continue;
                    int m = score.Events[i].Notes[0].ToMidiNote() + shift;
                    total++;
                    if (m >= 48 && m <= 72) inRange++;
                    distFromCenter += Math.Abs(m - 60);
                }

                int sc = inRange * 1000 - (int)(distFromCenter / Math.Max(1, total) * 10);
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestShift = shift;
                }
            }

            return bestShift;
        }

        public static void ComputeSuonaSliderPosition(
            int midiNote,
            int topX, int topY,
            int bottomX, int bottomY,
            out int targetX, out int targetY)
        {
            int clamped = midiNote;
            while (clamped < 48) clamped += 12;
            while (clamped > 72) clamped -= 12;

            // Linear chromatic mapping: 48 (Low 1) = 0.0 -> 60 (Mid 1) = 0.5 -> 72 (High 1) = 1.0
            double ratio = (clamped - 48) / 24.0;
            targetX = (int)Math.Round(bottomX + ratio * (topX - bottomX));
            targetY = (int)Math.Round(bottomY + ratio * (topY - bottomY));
        }

        private void RunSuonaSliderLoop(bool liveMode)
        {
            int transpose = ComputeBestSuonaTranspose(_currentScore, _settings.SuonaAutoFitOctave, _settings.SuonaTransposeSemitones);
            bool useRelative = _settings.SuonaUseRelativeDrag;
            bool holdAcross = _settings.SuonaHoldAcrossNotes;
            int slideSteps = Math.Max(1, Math.Min(20, _settings.SuonaSlideSteps));
            int pxPerSemitone = Math.Max(4, Math.Min(100, _settings.SuonaRelativePxPerSemitone));
            int minGap = Math.Max(12, _settings.MinReleaseGapMs);
            int previewProgram = (_settings.PreviewInstrument == 73) ? 111 : _settings.PreviewInstrument; // Default to GM 111 (Shanai/Suona) in Suona mode!

            bool lmbHeld = false;
            int lastMidi = 60; // Game slider handle starts at center Mid 1 (MIDI 60)
            int curX, curY;
            ComputeSuonaSliderPosition(60, _settings.SuonaTopX, _settings.SuonaTopY, _settings.SuonaBottomX, _settings.SuonaBottomY, out curX, out curY);

            do
            {
                for (int idx = _resumeEventIndex; idx < _currentScore.Events.Count; idx++)
                {
                    if (_stopRequested || _pauseRequested)
                    {
                        _resumeEventIndex = idx;
                        FinalizePauseOrStop(false);
                        return;
                    }

                    ScoreEvent evt = _currentScore.Events[idx];
                    double speed = _settings.SpeedMultiplier;
                    if (speed < 0.25) speed = 0.25;
                    if (speed > 3.0) speed = 3.0;

                    double msPerBeat = (60000.0 / Math.Max(20, _currentScore.Bpm)) / speed;
                    double eventDurationMs = Math.Max(35.0, evt.Beats * msPerBeat);
                    Stopwatch eventSw = Stopwatch.StartNew();

                    if (evt.IsRest)
                    {
                        if (lmbHeld)
                        {
                            if (liveMode) _input.SetMouseButton(false, false, false, false);
                            lmbHeld = false;
                        }
                        EmitSnapshot(idx, "休止", BuildUpcomingText(_currentScore, idx + 1), false, false, false, new List<int>(), 0);
                        PreciseWait(eventSw, eventDurationMs);
                        continue;
                    }

                    // Suona is monophonic: take primary melody note and fold cleanly into 48..72
                    int rawMidi = evt.Notes[0].ToMidiNote() + transpose;
                    int targetMidi = rawMidi;
                    while (targetMidi < 48) targetMidi += 12;
                    while (targetMidi > 72) targetMidi -= 12;

                    NotePitch displayPitch = ScoreParser.FromMidiNote(targetMidi);
                    int targetX, targetY;
                    ComputeSuonaSliderPosition(targetMidi, _settings.SuonaTopX, _settings.SuonaTopY, _settings.SuonaBottomX, _settings.SuonaBottomY, out targetX, out targetY);

                    if (liveMode)
                    {
                        // Articulation: if same pitch repeats while LMB held, briefly lift & re-press so game re-tongues the note!
                        if (lmbHeld && targetMidi == lastMidi)
                        {
                            _input.SetMouseButton(false, false, false, false);
                            lmbHeld = false;
                            PreciseSleep(Math.Min(minGap, (int)Math.Max(10, eventDurationMs * 0.25)));
                        }

                        if (!lmbHeld)
                        {
                            if (!useRelative)
                            {
                                _input.MoveMouseAbsolute(targetX, targetY);
                                curX = targetX;
                                curY = targetY;
                            }
                            else
                            {
                                // Relative mode: drag from handle center (60) after pressing LMB
                                _input.SetMouseButton(true, false, false, false);
                                lmbHeld = true;
                                int initDelta = (targetMidi - 60) * pxPerSemitone;
                                GlideMouseRelative(0, -initDelta, slideSteps);
                                lastMidi = targetMidi;
                            }

                            if (!lmbHeld)
                            {
                                PreciseSleep(10);
                                _input.SetMouseButton(true, false, false, false);
                                lmbHeld = true;
                            }
                        }
                        else
                        {
                            // Smooth suona glide from previous note to target pitch while holding LMB!
                            if (!useRelative)
                            {
                                GlideMouseAbsolute(curX, curY, targetX, targetY, slideSteps);
                                curX = targetX;
                                curY = targetY;
                            }
                            else
                            {
                                int deltaSemi = targetMidi - lastMidi;
                                GlideMouseRelative(0, -deltaSemi * pxPerSemitone, slideSteps);
                            }
                        }
                    }
                    else
                    {
                        _audio.NoteOn(targetMidi, 108, previewProgram);
                    }

                    lastMidi = targetMidi;

                    // Map display slot on bottom virtual deck for visual feedback
                    List<int> visualSlot = new List<int>();
                    visualSlot.Add((displayPitch.Octave == 1 && displayPitch.Degree == 1) ? 7 : Math.Max(0, displayPitch.Degree - 1));
                    EmitSnapshot(
                        idx,
                        "唢呐 " + displayPitch.ToDisplaySymbol(),
                        BuildUpcomingText(_currentScore, idx + 1),
                        displayPitch.Octave > 0,
                        displayPitch.Accidental > 0,
                        displayPitch.Octave < 0,
                        visualSlot,
                        0);

                    // Hold duration
                    bool nextIsRestOrEnd = (idx + 1 >= _currentScore.Events.Count) || _currentScore.Events[idx + 1].IsRest;
                    bool shouldReleaseAtEnd = (!holdAcross) || nextIsRestOrEnd;

                    if (shouldReleaseAtEnd || !liveMode)
                    {
                        double ratio = Math.Max(0.45, Math.Min(0.94, _settings.SustainRatio));
                        double holdUntil = Math.Min(eventDurationMs * ratio, Math.Max(25.0, eventDurationMs - minGap));
                        PreciseWait(eventSw, holdUntil);

                        if (liveMode && lmbHeld)
                        {
                            _input.SetMouseButton(false, false, false, false);
                            lmbHeld = false;
                        }
                        if (!liveMode)
                        {
                            _audio.NoteOff(targetMidi);
                        }
                    }

                    PreciseWait(eventSw, eventDurationMs);
                }

                _resumeEventIndex = 0;
            }
            while (_settings.LoopPlayback && !_stopRequested && !_pauseRequested);

            _input.ReleaseAll(false);
            _audio.AllNotesOff();
            _state = PlaybackState.Stopped;
            EmitSnapshot(_currentScore.Events.Count, "演奏完成", "", false, false, false, new List<int>(), 0);
        }

        private void GlideMouseAbsolute(int fromX, int fromY, int toX, int toY, int steps)
        {
            if (steps <= 1 || (fromX == toX && fromY == toY))
            {
                _input.MoveMouseAbsolute(toX, toY);
                return;
            }
            for (int s = 1; s <= steps; s++)
            {
                if (_stopRequested || _pauseRequested) return;
                double t = (double)s / steps;
                int x = (int)Math.Round(fromX + (toX - fromX) * t);
                int y = (int)Math.Round(fromY + (toY - fromY) * t);
                _input.MoveMouseAbsolute(x, y);
                if (s < steps) PreciseSleep(3);
            }
        }

        private void GlideMouseRelative(int totalDx, int totalDy, int steps)
        {
            if (totalDx == 0 && totalDy == 0) return;
            if (steps <= 1)
            {
                _input.MoveMouseRelative(totalDx, totalDy);
                return;
            }
            int accX = 0;
            int accY = 0;
            for (int s = 1; s <= steps; s++)
            {
                if (_stopRequested || _pauseRequested) return;
                double t = (double)s / steps;
                int targetAccX = (int)Math.Round(totalDx * t);
                int targetAccY = (int)Math.Round(totalDy * t);
                _input.MoveMouseRelative(targetAccX - accX, targetAccY - accY);
                accX = targetAccX;
                accY = targetAccY;
                if (s < steps) PreciseSleep(3);
            }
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
            PlaybackStatusSnapshot snap = new PlaybackStatusSnapshot();
            snap.State = _state;
            snap.Mode = _mode;
            snap.SongName = _currentSongName;
            snap.CurrentEventIndex = eventIdx;
            snap.TotalEvents = total;
            snap.ProgressRatio = (total > 0) ? Math.Min(1.0, Math.Max(0.0, (double)eventIdx / total)) : 0.0;
            snap.CurrentNoteDisplay = currentNote;
            snap.UpcomingNotesDisplay = upcoming;
            snap.LeftMouseDown = left;
            snap.MiddleMouseDown = middle;
            snap.RightMouseDown = right;
            snap.ActiveKeySlots = activeSlots;
            snap.CountdownRemainingMs = countdownRemain;
            snap.EffectiveBpm = (_currentScore != null)
                ? (int)Math.Round(_currentScore.Bpm * _settings.SpeedMultiplier)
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
