using System;
using System.Diagnostics;
using System.Threading;
using QuickAppBackup.Core;

namespace QuickAppBackup.UI
{
    /// <summary>Keeps a scheduled backup and one started in the window from running at the same time.</summary>
    public static class WorkLock
    {
        static readonly Semaphore gate = new Semaphore(1, 1, @"Local\QuickAppBackup-work");
        public static bool TryEnter(TimeSpan wait) => gate.WaitOne(wait);
        public static void Exit() => gate.Release();
    }

    /// <summary>What Windows Task Scheduler starts. Backs up, notes the result for the Schedule tab and exits. Shows nothing unless something went wrong.</summary>
    public static class ScheduledRunner
    {
        public static int Run()
        {
            ScheduleRun run;
            Settings settings = null;
            try
            {
                settings = SettingsStore.LoadStrict();
                if (!WorkLock.TryEnter(TimeSpan.FromMinutes(30)))
                    run = new ScheduleRun { Result = ScheduleRun.Failed, Summary = "Quick App Backup was busy for 30 minutes, so this backup was skipped.", TimeUtc = DateTime.UtcNow.ToString("o") };
                else
                    try { run = new Engine(settings).RunScheduled(_ => { }); }
                    finally { WorkLock.Exit(); }
            }
            catch (Exception ex)
            {
                run = new ScheduleRun { Result = ScheduleRun.Failed, Summary = "Couldn't back up. " + ex.Message, TimeUtc = DateTime.UtcNow.ToString("o") };
            }
            try { SettingsStore.AddRun(run); } catch { /* the notification and exit code still tell */ }
            bool bad = run.Result == ScheduleRun.Failed || run.Result == ScheduleRun.Warning;
            if (bad && settings?.Schedule?.Notify != false) Notify(run);
            return run.Result == ScheduleRun.Failed ? 2 : bad ? 1 : 0;
        }

        /// <summary>A notification that opens the app when clicked, then the icon goes away again.</summary>
        static void Notify(ScheduleRun run)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            bool done = false;
            using (var icon = new System.Windows.Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe), Text = "Quick App Backup", Visible = true })
            {
                icon.BalloonTipClicked += (s, e) => { done = true; try { Process.Start(exe)?.Dispose(); } catch { } };
                icon.BalloonTipClosed += (s, e) => done = true;
                string text = run.Result == ScheduleRun.Failed ? run.Summary
                    : run.Problems.Count == 1 ? run.Problems[0] : $"{run.Problems.Count} apps need a look. Click to see them on the Schedule tab.";
                icon.ShowBalloonTip(15000, run.Result == ScheduleRun.Failed ? "Scheduled backup failed" : "Scheduled backup needs a look",
                    text.Length > 250 ? text.Substring(0, 247) + "..." : text,
                    run.Result == ScheduleRun.Failed ? System.Windows.Forms.ToolTipIcon.Error : System.Windows.Forms.ToolTipIcon.Warning);
                var until = DateTime.UtcNow.AddSeconds(20);
                while (!done && DateTime.UtcNow < until)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(100);
                }
                icon.Visible = false;
            }
        }
    }
}
