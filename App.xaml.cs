using System;
using System.Threading;
using System.Windows;

namespace AutoInstrumentPlayer
{
    public partial class App : Application
    {
        private const string MutexName = "Local\\AutoInstrumentPlayer_SingleInstance_v1";
        private const string WakeEventName = "Local\\AutoInstrumentPlayer_WakeEvent_v1";

        private static Mutex _singleMutex;
        private static EventWaitHandle _wakeEvent;
        private static volatile bool _wakeListenerRunning;

        public static event Action WakeRequested;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool createdNew;
            try
            {
                _singleMutex = new Mutex(true, MutexName, out createdNew);
            }
            catch
            {
                createdNew = true;
            }

            if (!createdNew)
            {
                // Signal existing instance (even if minimized in system tray) to restore & focus
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(WakeEventName))
                    {
                        ev.Set();
                    }
                }
                catch { }
                Shutdown(0);
                return;
            }

            StartWakeListener();

            base.OnStartup(e);
            AppDomain.CurrentDomain.UnhandledException += delegate (object sender, UnhandledExceptionEventArgs args)
            {
                try
                {
                    AutoInstrumentPlayer.Engine.Win32Input emergency = new AutoInstrumentPlayer.Engine.Win32Input();
                    emergency.ReleaseAll(false);
                }
                catch { }
            };
        }

        private static void StartWakeListener()
        {
            try
            {
                _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
                _wakeListenerRunning = true;
                Thread t = new Thread(delegate ()
                {
                    while (_wakeListenerRunning)
                    {
                        try
                        {
                            if (_wakeEvent.WaitOne(500))
                            {
                                if (!_wakeListenerRunning) break;
                                Action handler = WakeRequested;
                                if (handler != null) handler();
                            }
                        }
                        catch
                        {
                            break;
                        }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch { }
        }

        public static void ReleaseSingleInstanceLock()
        {
            _wakeListenerRunning = false;
            try
            {
                if (_wakeEvent != null)
                {
                    _wakeEvent.Set();
                    _wakeEvent.Dispose();
                    _wakeEvent = null;
                }
            }
            catch { }

            try
            {
                if (_singleMutex != null)
                {
                    _singleMutex.ReleaseMutex();
                    _singleMutex.Dispose();
                    _singleMutex = null;
                }
            }
            catch { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            ReleaseSingleInstanceLock();
            base.OnExit(e);
        }
    }
}
