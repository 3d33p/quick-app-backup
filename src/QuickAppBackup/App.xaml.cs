using System.Windows;
using System.Windows.Threading;
using QuickAppBackup.Core;
using QuickAppBackup.UI;

namespace QuickAppBackup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Elevated helper mode: run a list of steps and exit, without any window.
            if (e.Args.Length == 3 && e.Args[0] == "--admin")
            {
                Shutdown(Admin.RunHelper(e.Args[1], e.Args[2]));
                return;
            }
            // Started by Windows Task Scheduler.
            if (e.Args.Length == 1 && e.Args[0] == ScheduledTask.Argument)
            {
                Shutdown(ScheduledRunner.Run());
                return;
            }

            DispatcherUnhandledException += OnUnhandled;
            ThemeManager.Init(this);
            var main = new QuickAppBackup.MainWindow();
            MainWindow = main;
            main.Show();
        }

        void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            Dialogs.Info(MainWindow, "Unexpected error", e.Exception.Message, danger: true);
        }
    }
}
