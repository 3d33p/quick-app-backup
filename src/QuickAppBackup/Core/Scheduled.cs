using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace QuickAppBackup.Core
{
    /// <summary>When and what to back up by itself. The when is kept by Windows Task Scheduler, the what is read at every run.</summary>
    public sealed class ScheduleSettings
    {
        /// <summary>The user turned it on. Windows may still not have the task, after a clean install for example.</summary>
        public bool On { get; set; }
        /// <summary>-1 every day, otherwise the day of the week (0 is Sunday).</summary>
        public int Day { get; set; } = -1;
        public int Hour { get; set; } = 20;
        public int Minute { get; set; }
        /// <summary>Skip apps that are the same as their last backup.</summary>
        public bool OnlyChanged { get; set; } = true;
        public bool Notify { get; set; } = true;
        /// <summary>Apps left out. New apps are in by default.</summary>
        public List<string> Unticked { get; set; } = new List<string>();
    }

    /// <summary>What one scheduled backup did.</summary>
    public sealed class ScheduleRun
    {
        public const string Done = "Done", Nothing = "Nothing", Warning = "Warning", Failed = "Failed";
        public string TimeUtc { get; set; }
        public string Result { get; set; }
        public string Summary { get; set; }
        public string File { get; set; }
        /// <summary>Worth telling the user about.</summary>
        public List<string> Problems { get; set; } = new List<string>();
        /// <summary>Left out this time, but nothing to worry about yet.</summary>
        public List<string> Skipped { get; set; } = new List<string>();

        public DateTime LocalTime() => DateTime.TryParseExact(TimeUtc, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime() : DateTime.MinValue;
    }

    /// <summary>The task in Windows Task Scheduler. Windows starts the exe with --scheduled at the set time, and nothing runs in between.</summary>
    public static class ScheduledTask
    {
        public const string Argument = "--scheduled";
        public static string Name => "Quick App Backup (" + Environment.UserName + ")";

        public sealed class Info
        {
            public bool Enabled;
            public string Command;
        }

        static string Schtasks(string args) => Tools.Exec(Tools.System32("schtasks.exe"), args, 30);

        /// <summary>The task as Windows has it, or null if there's none.</summary>
        public static Info Read()
        {
            string xml;
            try { xml = Schtasks($"/Query /TN \"{Name}\" /XML"); }
            catch (Exception ex) when (ex is IOException || ex is TimeoutException) { return null; }
            var settings = Regex.Match(xml, @"<Settings>[\s\S]*?<Enabled>(\w+)</Enabled>");
            return new Info
            {
                Enabled = !settings.Success || settings.Groups[1].Value != "false",
                Command = Unescape(Regex.Match(xml, @"<Command>([^<]*)</Command>").Groups[1].Value.Trim().Trim('"')),
            };
        }

        public static void Install(ScheduleSettings s, string exe)
        {
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            string file = Path.Combine(Path.GetTempPath(), "qab-task-" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(file, Xml(s, exe, sid, DateTime.Now), Encoding.Unicode); // schtasks reads UTF-16 reliably
            try { Schtasks($"/Create /TN \"{Name}\" /XML \"{file}\" /F"); }
            finally { try { File.Delete(file); } catch { } }
        }

        public static void Remove()
        {
            try { Schtasks($"/Delete /TN \"{Name}\" /F"); }
            catch (IOException) { if (Read() != null) throw; }
        }

        public static void RunNow() => Schtasks($"/Run /TN \"{Name}\"");

        /// <summary>The next time it starts, if the PC is on then.</summary>
        public static DateTime NextRun(ScheduleSettings s, DateTime now)
        {
            var t = now.Date.AddHours(s.Hour).AddMinutes(s.Minute);
            while (t <= now || s.Day >= 0 && (int)t.DayOfWeek != s.Day) t = t.AddDays(1);
            return t;
        }

        public static string When(ScheduleSettings s) =>
            (s.Day < 0 ? "every day" : "every " + ((DayOfWeek)s.Day)) + $" at {s.Hour:00}:{s.Minute:00}";

        /// <summary>
        /// Runs as the user, only while they're signed in, so it needs no password or administrator rights and can't
        /// show anything on a locked screen. If the PC was off or asleep, it runs as soon as it can. Low priority.
        /// </summary>
        public static string Xml(ScheduleSettings s, string exe, string userSid, DateTime now)
        {
            string E(string v) => SecurityElement.Escape(v);
            string start = NextRun(s, now).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            string schedule = s.Day < 0
                ? "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>"
                : $"<ScheduleByWeek><DaysOfWeek><{(DayOfWeek)s.Day} /></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>";
            return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Author>Quick App Backup</Author>
    <Description>Backs up app settings. Change it on the Schedule tab of Quick App Backup.</Description>
  </RegistrationInfo>
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>{start}</StartBoundary>
      <Enabled>true</Enabled>
      {schedule}
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{E(userSid)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{E(exe)}</Command>
      <Arguments>{Argument}</Arguments>
      <WorkingDirectory>{E(Path.GetDirectoryName(exe))}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
";
        }

        static string Unescape(string s) =>
            s.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");
    }

    public sealed partial class Engine
    {
        /// <summary>An app that was open is only worth a warning once its last backup is this old.</summary>
        static readonly TimeSpan OpenTooLong = TimeSpan.FromDays(7);

        /// <summary>One scheduled backup, without any window or question. Apps that would need one are skipped.</summary>
        public ScheduleRun RunScheduled(Action<string> log)
        {
            var run = new ScheduleRun();
            var s = settings.Schedule ?? new ScheduleSettings();
            string folder = settings.BackupFolder;
            try
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(folder).TrimEnd('\\', '/'));
                if (!Directory.Exists(folder) && (parent == null || !Directory.Exists(parent)))
                    throw new IOException($"The backup folder {folder} isn't there. Is its drive connected?");

                var last = LastBackups(folder, pc: PcName); // other PCs keep their own settings
                var mine = LastBackups(folder, true);
                var plans = new List<Plan>();
                foreach (var app in AllApps().Where(a => !s.Unticked.Contains(a.id)).OrderBy(a => a.name, StringComparer.CurrentCultureIgnoreCase))
                {
                    if (app.items.Any(i => i.kind == "firewall")) continue; // needs administrator rights
                    Plan plan;
                    try { plan = MakePlan(app); }
                    catch (Exception ex) { run.Problems.Add(app.name + ": " + ex.Message); continue; }
                    if (!plan.Found) continue;
                    if (plan.OpenKeys.Count > 0 && !settings.SaveOpenKeys)
                    {
                        run.Problems.Add($"{app.name}: skipped, because these keys have no passphrase: {string.Join(", ", plan.OpenKeys)}. Back them up once by hand to allow it.");
                        continue;
                    }
                    last.TryGetValue(app.id, out var b);
                    mine.TryGetValue(app.id, out var own);
                    var state = Compare(plan, b, own);
                    if (state == SyncState.BackupNewer || state == SyncState.Conflict)
                    {
                        // Saving this PC's settings would make them the newest and hide the backup worth restoring.
                        run.Problems.Add($"{app.name}: skipped, because a backup made before Windows was reinstalled has settings that aren't here. Restore it, or back up by hand to keep the current ones.");
                        continue;
                    }
                    if (s.OnlyChanged && state == SyncState.Same) continue;
                    if (BackupBlockers(plan).Count > 0)
                    {
                        if (b == null || DateTime.UtcNow - b.TimeUtc > OpenTooLong)
                            run.Problems.Add($"{app.name} was open, so it {(b == null ? "isn't backed up yet" : "hasn't been backed up for over a week")}. Close it before the scheduled time, or back it up by hand.");
                        else run.Skipped.Add($"{app.name} was open. It's tried again next time.");
                        continue;
                    }
                    plans.Add(plan);
                }

                if (plans.Count == 0)
                {
                    run.Result = run.Problems.Count > 0 ? ScheduleRun.Warning : ScheduleRun.Nothing;
                    run.Summary = run.Skipped.Count + run.Problems.Count > 0 ? "Nothing was saved." : "Nothing had changed.";
                    return run;
                }

                var r = Backup(plans, folder, log);
                run.File = r.File;
                int ok = r.Apps.Count(a => a.Outcome == Outcome.Done);
                foreach (var a in r.Apps.Where(a => a.Problems.Count > 0))
                    run.Problems.AddRange(a.Problems.Take(3).Select(p => a.Name + ": " + p));
                run.Summary = $"Saved {Count(ok)}" + (ok < r.Apps.Count ? $", {r.Apps.Count - ok} only partly" : "") +
                              $" ({Fmt.Size(new FileInfo(r.File).Length)}): " + string.Join(", ", r.Apps.Select(a => a.Name)) + ".";
                run.Result = run.Problems.Count > 0 ? ScheduleRun.Warning : ScheduleRun.Done;

                if (settings.KeepBackups > 0)
                    try
                    {
                        var old = Cleanup.Find(folder, settings.KeepBackups);
                        if (old.Count > 0) Cleanup.Recycle(old.Select(f => f.FullName));
                    }
                    catch (Exception ex) { run.Problems.Add("Cleaning up: " + ex.Message); run.Result = ScheduleRun.Warning; }
            }
            catch (Exception ex)
            {
                run.Result = ScheduleRun.Failed;
                run.Summary = "Couldn't back up. " + ex.Message;
            }
            finally { run.TimeUtc = Utc(DateTime.UtcNow); }
            return run;
        }

        static string Count(int n) => n == 1 ? "1 app" : n + " apps";
    }
}
