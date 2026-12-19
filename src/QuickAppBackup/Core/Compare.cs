using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace QuickAppBackup.Core
{
    /// <summary>How an app's settings on this PC relate to a backup.</summary>
    public enum SyncState
    {
        /// <summary>No settings here and no backup.</summary>
        Nothing,
        NotBackedUp,
        Same,
        /// <summary>Changed here since the backup: back up.</summary>
        PcNewer,
        /// <summary>The backup has something this PC never had: restore.</summary>
        BackupNewer,
        /// <summary>No settings here, but there's a backup: restore.</summary>
        Missing,
        /// <summary>Changed here, and there's also a newer backup from elsewhere: the user has to choose.</summary>
        Conflict,
        /// <summary>The last backup from here has no fingerprint: made before comparing was added, or incomplete. Back up again.</summary>
        NoFingerprint,
        /// <summary>Can't be read right now or at all, like firewall rules.</summary>
        Unknown,
    }

    /// <summary>What an app's settings looked like right after restoring them on a Windows installation.</summary>
    public sealed class SyncRecord
    {
        public string Backup { get; set; }
        public string TimeUtc { get; set; }
        public string Fingerprint { get; set; }
    }

    /// <summary>
    /// Compares by content, never by file dates alone. After a clean install the newest files are the empty default
    /// settings, and going by date would suggest saving those over the real ones. Instead every backup and restore notes a
    /// fingerprint of the settings. If today's fingerprint differs from the last one noted on this Windows installation, the
    /// settings were changed here; if a backup is newer than that note, it was changed elsewhere.
    /// </summary>
    public sealed partial class Engine
    {
        // ------------------------------------------------------------------ which Windows is this

        static string windowsId;

        /// <summary>Different for every PC and after every clean install. Hashed, so the real ID isn't in the backup.</summary>
        public static string WindowsId
        {
            get
            {
                if (windowsId != null) return windowsId;
                string guid = null;
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography")) guid = k?.GetValue("MachineGuid") as string;
                }
                catch { }
                return windowsId = Hash(Encoding.UTF8.GetBytes("QuickAppBackup|" + (guid ?? Environment.MachineName))).Substring(0, 16);
            }
            set { windowsId = value; } // for the tests
        }

        static bool IsMine(Manifest m, DateTime madeUtc)
        {
            if (m.Windows != null) return m.Windows == WindowsId;
            // Backups from before the ID was added: same PC name, and made after this Windows was installed.
            if (!string.Equals(m.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    return k?.GetValue("InstallDate") is int s && new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds((uint)s) < madeUtc;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ fingerprints

        static string Hash(byte[] data)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        /// <summary>Path, size and date -> content hash, so a refresh only reads what changed.</summary>
        static readonly ConcurrentDictionary<string, string> hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string HashFile(string file)
        {
            file = Tools.Long(file);
            var info = new FileInfo(file);
            string key = file + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
            if (hashes.TryGetValue(key, out var known)) return known;
            using (var sha = SHA256.Create())
            using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return hashes[key] = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "");
        }

        /// <summary>Databases rewrite these every time their program starts, even if nothing changed.</summary>
        static bool Noise(Part p, string rel)
        {
            string n = Path.GetFileName(rel);
            return p.Replace && (n == "LOG" || n == "LOG.old" || n == "CURRENT" || n.StartsWith("MANIFEST-"));
        }

        /// <summary>The same for the same settings, on any PC. Null if they can't be compared or read right now.</summary>
        public static string Fingerprint(Plan plan)
        {
            // Firewall rules can only be read as administrator, and asking for that at every start would be too much.
            if (plan.Parts.Count == 0 || plan.Parts.Any(p => p.Kind == "firewall")) return null;
            var lines = new List<string>();
            string temp = null;
            try
            {
                foreach (var p in plan.Parts)
                {
                    string head = p.Kind + "|" + (p.Kind == "export" ? "" : p.Target) + "|";
                    switch (p.Kind)
                    {
                        case "folder":
                            foreach (var rel in Walk(p.Source, p.Exclude).Where(r => !Noise(p, r)))
                                lines.Add(head + rel.Replace('\\', '/') + "|" + HashFile(Path.Combine(p.Source, rel)));
                            break;
                        case "registry":
                            temp = temp ?? Tools.NewTempDir();
                            string reg = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".reg");
                            Tools.Exec(Tools.System32("reg.exe"), $"export \"{p.Target}\" \"{reg}\" /y", 60);
                            lines.Add(head + Hash(File.ReadAllBytes(reg)));
                            break;
                        case "extensions":
                            lines.Add(head + string.Join(",", ReadExtensions(p.Source)).ToLowerInvariant());
                            break;
                        case "vscode-state":
                            lines.Add(head + Hash(Encoding.UTF8.GetBytes(StateDb.Read(p.Source, p.Key)?[1] ?? "")));
                            break;
                        // Browser data is large and always in use, so sizes and dates have to do.
                        case BrowserProfiles.Kind:
                            lines.AddRange(BrowserProfiles.AllFiles(p.Source).Select(f => head + Stamp(p.Source, f)));
                            break;
                        case FirefoxProfile.Kind:
                            lines.AddRange(FirefoxProfile.AllFiles(p.Source).Select(f => head + Stamp(p.Source, f)));
                            break;
                        default: // file, export
                            lines.Add(head + HashFile(p.Source));
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is TimeoutException) { return null; }
            finally { if (temp != null) Tools.TryDeleteDir(temp); }
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            return Hash(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        }

        static string Stamp(string root, string file)
        {
            var i = new FileInfo(Tools.Long(Path.Combine(root, file)));
            return file.Replace('\\', '/') + "|" + i.Length + "|" + i.LastWriteTimeUtc.Ticks;
        }

        // ------------------------------------------------------------------ comparing

        /// <summary>The file that brings back the settings from before the last restore on this Windows, or null.</summary>
        public string UndoFile => settings.Undo.TryGetValue(WindowsId, out var f) && File.Exists(f) ? f : null;

        static string RecordKey(string appId) => WindowsId + ":" + appId;

        static DateTime Utc(string s) =>
            DateTime.TryParseExact(s, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.MinValue;

        static string Utc(DateTime t) => t.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        /// <param name="plan">The app on this PC now. Null if the app isn't in the list.</param>
        /// <param name="backup">The backup to compare with, or null if there's none.</param>
        /// <param name="mine">The newest backup made on this Windows installation, or null.</param>
        public SyncState Compare(Plan plan, BackupInfo backup, BackupInfo mine)
        {
            if (plan == null) return SyncState.Unknown;
            settings.Synced.TryGetValue(RecordKey(plan.App.id), out var r);
            if (!plan.Found)
                return backup == null ? SyncState.Nothing
                    : r != null && r.Backup == backup.Key && r.Fingerprint == "" ? SyncState.Same // restored, but imported by hand
                    : SyncState.Missing;
            if (backup == null) return SyncState.NotBackedUp;
            if (plan.Parts.Any(p => p.Kind == "firewall")) return SyncState.Unknown;

            string now = Fingerprint(plan);
            if (now == null) return SyncState.Unknown;
            if (now == backup.Fingerprint) return SyncState.Same;

            // The last moment the settings here were known: a backup made here, or a restore.
            string known = mine?.Fingerprint, from = mine?.Key;
            DateTime when = mine?.TimeUtc ?? DateTime.MinValue;
            if (r != null && Utc(r.TimeUtc) > when)
            {
                known = r.Fingerprint; from = r.Backup; when = Utc(r.TimeUtc);
            }

            if (from == null) return SyncState.BackupNewer; // never saved or restored here: these are probably defaults
            if (known == null) return SyncState.NoFingerprint;
            bool changedHere = now != known;
            if (from == backup.Key) return changedHere ? SyncState.PcNewer : SyncState.Same; // same after a restore, even if paths were adjusted
            if (backup.TimeUtc <= when) return SyncState.PcNewer;
            return changedHere ? SyncState.Conflict : SyncState.BackupNewer;
        }

        /// <summary>Notes what a completely restored app looks like now.</summary>
        void RememberRestore(BackedUpApp app, string backupKey)
        {
            try
            {
                var def = FindApp(app);
                if (def == null) return;
                var plan = MakePlan(def);
                string print = plan.Found ? Fingerprint(plan) : "";
                if (print != null) settings.Synced[RecordKey(def.id)] = new SyncRecord { Backup = backupKey, TimeUtc = Utc(DateTime.UtcNow), Fingerprint = print };
            }
            catch { /* only costs a suggestion */ }
        }

        /// <summary>The entry for a saved app in this PC's list, or its own definition if it was added on another PC.</summary>
        public AppDef FindApp(BackedUpApp app) => AllApps().FirstOrDefault(a => a.id == app.Id) ?? app.Custom;
    }
}
