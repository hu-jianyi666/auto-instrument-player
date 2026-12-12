using System;
using System.Windows;

namespace AutoInstrumentPlayer
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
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
    }
}
