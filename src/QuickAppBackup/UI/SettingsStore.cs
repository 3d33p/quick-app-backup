using System;
using System.IO;
using System.Text;
using QuickAppBackup.Core;

namespace QuickAppBackup.UI
{
    /// <summary>Settings live next to the exe, so they survive a clean install together with it. Falls back to AppData.</summary>
    public static class SettingsStore
    {
        static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static readonly string Dir = Tools.CanWrite(ExeDir) ? ExeDir : Path.Combine(Folders.Known["%APPDATA%"], "QuickAppBackup");
        static readonly string FilePath = Path.Combine(Dir, "QuickAppBackup.settings.json");

        public static string DefaultBackupFolder =>
            Path.Combine(Dir == ExeDir ? ExeDir : Folders.Known["%DOCUMENTS%"], "App Backups");

        public static Settings Load()
        {
            Settings s = null;
            try { if (File.Exists(FilePath)) s = Json.Read<Settings>(File.ReadAllText(FilePath)); }
            catch { try { File.Copy(FilePath, FilePath + ".broken", true); } catch { } }
            s = s ?? new Settings();
            if (string.IsNullOrEmpty(s.BackupFolder)) s.BackupFolder = DefaultBackupFolder;
            return s;
        }

        public static void Save(Settings s)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, Json.Write(s), new UTF8Encoding(false));
        }
    }
}
