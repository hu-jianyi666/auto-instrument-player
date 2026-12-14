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
            snap.CurrentLyric = (_currentScore != null && eventIdx >= 0 && eventIdx < _currentScore.Events.Count)
                ? (_currentScore.Events[eventIdx].LyricLine ?? "")
                : "";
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
