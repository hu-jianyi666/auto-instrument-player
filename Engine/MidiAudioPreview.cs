using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AutoInstrumentPlayer.Engine
{
    public class MidiAudioPreview : IDisposable
    {
        [DllImport("winmm.dll")]
        private static extern int midiOutOpen(out IntPtr lphMidiOut, int uDeviceID, IntPtr dwCallback, IntPtr dwInstance, int dwFlags);

        [DllImport("winmm.dll")]
        private static extern int midiOutShortMsg(IntPtr hMidiOut, int dwMsg);

        [DllImport("winmm.dll")]
        private static extern int midiOutClose(IntPtr hMidiOut);

        private IntPtr _midiOut = IntPtr.Zero;
        private readonly object _lock = new object();
        private readonly HashSet<int> _activeNotes = new HashSet<int>();
        private int _currentProgram = 73; // General MIDI 73 = Flute

        public bool EnsureOpened(int gmProgram)
        {
            lock (_lock)
            {
                if (_midiOut == IntPtr.Zero)
                {
                    int res = midiOutOpen(out _midiOut, -1, IntPtr.Zero, IntPtr.Zero, 0);
                    if (res != 0)
                    {
                        _midiOut = IntPtr.Zero;
                        return false;
                    }
                    _currentProgram = -1;
                }

                if (gmProgram != _currentProgram)
                {
                    _currentProgram = gmProgram;
                    int progMsg = 0xC0 | ((gmProgram & 0x7F) << 8);
                    midiOutShortMsg(_midiOut, progMsg);
                }

                return true;
            }
        }

        public void NoteOn(int midiNote, int velocity, int gmProgram)
        {
            if (midiNote < 0 || midiNote > 127) return;
            lock (_lock)
            {
                if (!EnsureOpened(gmProgram)) return;
                int msg = 0x90 | ((midiNote & 0x7F) << 8) | ((velocity & 0x7F) << 16);
                midiOutShortMsg(_midiOut, msg);
                _activeNotes.Add(midiNote);
            }
        }

        public void NoteOff(int midiNote)
        {
            if (midiNote < 0 || midiNote > 127) return;
            lock (_lock)
            {
                if (_midiOut == IntPtr.Zero) return;
                int msg = 0x80 | ((midiNote & 0x7F) << 8);
                midiOutShortMsg(_midiOut, msg);
                _activeNotes.Remove(midiNote);
            }
        }

        public void AllNotesOff()
        {
            lock (_lock)
            {
                if (_midiOut == IntPtr.Zero) return;
                foreach (int note in _activeNotes)
                {
                    int msg = 0x80 | ((note & 0x7F) << 8);
                    midiOutShortMsg(_midiOut, msg);
                }
                _activeNotes.Clear();
                // Control Change 123: All Notes Off
                midiOutShortMsg(_midiOut, 0xB0 | (123 << 8));
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                AllNotesOff();
                if (_midiOut != IntPtr.Zero)
                {
                    midiOutClose(_midiOut);
                    _midiOut = IntPtr.Zero;
                }
            }
        }
    }
}
