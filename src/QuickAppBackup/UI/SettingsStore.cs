using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using QuickAppBackup.Core;

namespace QuickAppBackup.UI
{
    /// <summary>Settings live next to the exe, so they survive a clean install together with it. Falls back to AppData.</summary>
    public static class SettingsStore
    {
        static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static readonly string Dir = Tools.CanWrite(ExeDir) ? ExeDir : Path.Combine(Folders.Known["%APPDATA%"], "QuickAppBackup");
        static readonly string FilePath = Path.Combine(Dir, ".quick-app-backup.json");
        /// <summary>The earlier name. Renamed the first time it's found.</summary>
        static readonly string OldFilePath = Path.Combine(Dir, "QuickAppBackup.settings.json");

        /// <summary>The last scheduled backups. Only the scheduled run writes it, so the window never overwrites it.</summary>
        static readonly string RunsPath = Path.Combine(Dir, ".quick-app-backup-runs.json");

        public static string DefaultBackupFolder =>
            Path.Combine(Dir == ExeDir ? ExeDir : Folders.Known["%DOCUMENTS%"], "App Backups");

        public static Settings Load()
        {
            Settings s = null;
            try { if (!File.Exists(FilePath) && File.Exists(OldFilePath)) File.Move(OldFilePath, FilePath); } catch (IOException) { }
            try { if (File.Exists(FilePath)) s = Json.Read<Settings>(File.ReadAllText(FilePath)); }
            catch { try { File.Copy(FilePath, FilePath + ".broken", true); } catch { } }
            s = s ?? new Settings();
            if (string.IsNullOrEmpty(s.BackupFolder)) s.BackupFolder = DefaultBackupFolder;
            return s;
        }

        /// <summary>For a scheduled run: waits if the window is saving right now, and never falls back to defaults.</summary>
        public static Settings LoadStrict()
        {
            for (int i = 0; ; i++)
                try
                {
                    if (!File.Exists(FilePath)) throw new FileNotFoundException("The app's settings aren't next to it any more: " + FilePath);
                    var s = Json.Read<Settings>(File.ReadAllText(FilePath));
                    if (string.IsNullOrEmpty(s.BackupFolder)) s.BackupFolder = DefaultBackupFolder;
                    return s;
                }
                catch (Exception) when (i < 10) { Thread.Sleep(300); }
        }

        public static List<ScheduleRun> LoadRuns()
        {
            try { return File.Exists(RunsPath) ? Json.Read<List<ScheduleRun>>(File.ReadAllText(RunsPath)) ?? new List<ScheduleRun>() : new List<ScheduleRun>(); }
            catch { return new List<ScheduleRun>(); }
        }

        public static void AddRun(ScheduleRun run)
        {
            var runs = LoadRuns();
            runs.Add(run);
            Write(RunsPath, Json.Write(runs.Skip(Math.Max(0, runs.Count - 20)).ToList()));
        }

        public static void Save(Settings s) => Write(FilePath, Json.Write(s));

        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Dir);
            // Not File.WriteAllText: Windows refuses that for a hidden file, and people like to hide dot files.
            using (var f = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write))
            {
                f.SetLength(0);
                var data = new UTF8Encoding(false).GetBytes(text);
                f.Write(data, 0, data.Length);
            }
        }
    }
}
