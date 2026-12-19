using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QuickAppBackup.Core
{
    public enum ChangeKind { Different, OnlyHere, OnlyInBackup }

    public sealed class Change
    {
        public ChangeKind Kind;
        public string Name;
        /// <summary>What's different inside, if it's text.</summary>
        public List<string> Lines = new List<string>();
    }

    /// <summary>Lists what differs between the settings on this PC and a backup.</summary>
    public sealed partial class Engine
    {
        const int MaxLines = 6, MaxLength = 140, MaxText = 4 * 1024 * 1024;

        public static List<Change> Changes(Plan plan, BackupInfo backup)
        {
            var list = new List<Change>();
            using (var zip = ZipFile.OpenRead(backup.File))
            {
                var manifest = ReadManifest(zip);
                var saved = manifest.Apps.First(a => a.Id == backup.App.Id).Parts.ToList();
                var fixer = new PathFixer(manifest.Folders, backup.App.InstallDir, plan.InstallDir);
                foreach (var here in plan.Parts)
                {
                    var there = saved.FirstOrDefault(p => Same(p, here));
                    if (there != null) saved.Remove(there);
                    if (here.Kind == "firewall") continue;
                    if (there == null) { list.Add(new Change { Kind = ChangeKind.OnlyHere, Name = Describe(here) }); continue; }
                    Compare(zip, here, there, fixer, backup.TimeUtc, list);
                }
                list.AddRange(saved.Where(p => p.Kind != "firewall").Select(p => new Change { Kind = ChangeKind.OnlyInBackup, Name = Describe(p) }));
            }
            return list;
        }

        static bool Same(Part a, Part b) => a.Kind == b.Kind &&
            (a.Kind == "export" || a.Kind == BrowserProfiles.Kind || a.Kind == FirefoxProfile.Kind || string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase));

        static void Compare(ZipArchive zip, Part here, Part there, PathFixer fixer, DateTime backupUtc, List<Change> list)
        {
            var entries = Entries(zip, there);
            switch (here.Kind)
            {
                case "folder":
                {
                    string name = here.Target.TrimEnd('\\').Split('\\').Last();
                    var old = entries.ToDictionary(e => e.FullName.Substring(there.Zip.Length), e => e, StringComparer.OrdinalIgnoreCase);
                    foreach (var rel in Walk(here.Source, here.Exclude).Where(r => !Noise(here, r)))
                    {
                        string key = rel.Replace('\\', '/'), show = name + "\\" + rel;
                        if (!old.TryGetValue(key, out var e)) { list.Add(new Change { Kind = ChangeKind.OnlyHere, Name = show }); continue; }
                        old.Remove(key);
                        CompareFile(Path.Combine(here.Source, rel), e, show, fixer, list);
                    }
                    list.AddRange(old.Keys.Where(k => !Noise(here, k)).OrderBy(k => k)
                        .Select(k => new Change { Kind = ChangeKind.OnlyInBackup, Name = name + "\\" + k.Replace('/', '\\') }));
                    break;
                }
                case "file":
                case "export":
                    if (entries.Count > 0) CompareFile(here.Source, entries[0], Path.GetFileName(here.Source), fixer, list);
                    break;

                case "registry":
                {
                    string temp = Tools.NewTempDir();
                    try
                    {
                        string reg = Path.Combine(temp, "now.reg");
                        Tools.Exec(Tools.System32("reg.exe"), $"export \"{here.Target}\" \"{reg}\" /y", 60);
                        if (entries.Count > 0) list.AddRange(CompareRegistry(Text(fixer.Fix(Bytes(entries[0]))), Text(File.ReadAllBytes(reg)), here.Target));
                    }
                    finally { Tools.TryDeleteDir(temp); }
                    break;
                }
                case "extensions":
                {
                    var now = ReadExtensions(here.Source);
                    var old = entries.Count > 0 ? Text(Bytes(entries[0])).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : new List<string>();
                    list.AddRange(now.Except(old, StringComparer.OrdinalIgnoreCase).Select(x => new Change { Kind = ChangeKind.OnlyHere, Name = "Extension " + x }));
                    list.AddRange(old.Except(now, StringComparer.OrdinalIgnoreCase).Select(x => new Change { Kind = ChangeKind.OnlyInBackup, Name = "Extension " + x }));
                    break;
                }
                case "vscode-state":
                    if (entries.Count > 0 && StateDb.Read(here.Source, here.Key)?[1] != fixer.Fix(Text(Bytes(entries[0]))))
                        list.Add(new Change { Kind = ChangeKind.Different, Name = Describe(here) });
                    break;

                case BrowserProfiles.Kind:
                case FirefoxProfile.Kind:
                {
                    // Cleaned copies are saved, so dates tell more than contents here.
                    var files = here.Kind == BrowserProfiles.Kind ? BrowserProfiles.AllFiles(here.Source) : FirefoxProfile.AllFiles(here.Source);
                    var since = files.Where(f => File.GetLastWriteTimeUtc(Tools.Long(Path.Combine(here.Source, f))) > backupUtc)
                        .Select(BrowserPart).GroupBy(n => n).OrderBy(g => g.Key);
                    list.AddRange(since.Select(g => new Change { Kind = ChangeKind.Different, Name = g.Key }));
                    break;
                }
            }
        }

        static string BrowserPart(string file)
        {
            string top = file.Split('\\', '/')[0];
            switch (top.EndsWith("-wal") ? top.Substring(0, top.Length - 4) : top)
            {
                case "places.sqlite": return "Bookmarks and history";
                case "Preferences": case "prefs.js": return "Preferences";
                case "Local Extension Settings": case "Sync Extension Settings": case "IndexedDB": case "storage":
                case "browser-extension-data": case "storage.sqlite": case "storage-sync-v2.sqlite": return "Data saved by extensions";
                case "extensions": case "extensions.json": case "addonStartup.json.lz4": return "Installed extensions";
                case "Favicons": case "favicons.sqlite": return "Website icons";
                default: return top;
            }
        }

        static void CompareFile(string file, ZipArchiveEntry entry, string show, PathFixer fixer, List<Change> list)
        {
            file = Tools.Long(file);
            var change = new Change { Kind = ChangeKind.Different, Name = show };
            try
            {
                long size = new FileInfo(file).Length;
                bool text = PathFixer.IsText(file) && size <= MaxText && entry.Length <= MaxText;
                if (!text)
                {
                    if (size == entry.Length && HashFile(file) == HashEntry(entry)) return;
                }
                else
                {
                    byte[] now, old = fixer.Fix(Bytes(entry));
                    using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var ms = new MemoryStream()) { f.CopyTo(ms); now = ms.ToArray(); }
                    if (now.SequenceEqual(old)) return;
                    if (Array.IndexOf(now, (byte)0) < 0 || now.Length > 1 && now[0] == 0xFF && now[1] == 0xFE)
                        change.Lines = SshKeys.IsPrivateKey(Text(now)) || SshKeys.IsPrivateKey(Text(old)) ? new List<string> { "A private key (hidden)" } : NewLines(Text(old), Text(now));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { change.Lines.Add("Can't be read right now."); }
            list.Add(change);
        }

        static string HashEntry(ZipArchiveEntry e)
        {
            using (var sha = SHA256.Create())
            using (var s = e.Open()) return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "");
        }

        static byte[] Bytes(ZipArchiveEntry e)
        {
            using (var s = e.Open())
            using (var ms = new MemoryStream()) { s.CopyTo(ms); return ms.ToArray(); }
        }

        static string Text(byte[] b) =>
            b.Length > 1 && b[0] == 0xFF && b[1] == 0xFE ? Encoding.Unicode.GetString(b, 2, b.Length - 2) : Encoding.UTF8.GetString(b).TrimStart('\uFEFF');

        /// <summary>Lines that are here but not in the backup, or else the ones that are gone.</summary>
        static List<string> NewLines(string old, string now)
        {
            List<string> Split(string t) => t.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 2).ToList();
            List<string> Minus(List<string> a, List<string> b)
            {
                var count = b.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
                return a.Where(x => { if (!count.TryGetValue(x, out int n) || n == 0) return true; count[x] = n - 1; return false; }).ToList();
            }
            List<string> was = Split(old), isNow = Split(now);
            var added = Minus(isNow, was);
            return Shorten(added.Count > 0 ? added : Minus(was, isNow).Select(l => "Removed: " + l).ToList());
        }

        static List<string> Shorten(List<string> lines)
        {
            var show = lines.Take(MaxLines).Select(l =>
            {
                l = Hide(l);
                return l.Length > MaxLength ? l.Substring(0, MaxLength) + "..." : l;
            }).ToList();
            if (lines.Count > MaxLines) show.Add($"and {lines.Count - MaxLines} more");
            return show;
        }

        /// <summary>The window may end up in a screenshot, so logins aren't shown.</summary>
        static string Hide(string line)
        {
            line = Regex.Replace(line, @"(://)[^/\s@]+@", "$1(hidden)@"); // a login inside an address
            var m = Regex.Match(line, @"^(.*?(passw|token|secret|api_?key|serial|credential|cookie|extraheader)[^=:>]*[=:>])", RegexOptions.IgnoreCase);
            return m.Success ? m.Value + " (hidden)" : line;
        }

        /// <summary>One entry per registry key, with the names of the values that differ.</summary>
        public static List<Change> CompareRegistry(string old, string now, string root)
        {
            Dictionary<string, Dictionary<string, string>> Parse(string text)
            {
                var keys = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> key = null;
                // A trailing backslash continues a long value on the next line.
                foreach (var l in Regex.Replace(text, @"\\\r?\n\s*", "").Split('\n').Select(l => l.Trim('\r', ' ')))
                {
                    if (l.StartsWith("[") && l.EndsWith("]")) keys[l.Substring(1, l.Length - 2)] = key = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    else if (key != null)
                    {
                        var m = Regex.Match(l, "^(@|\"(?:[^\"\\\\]|\\\\.)*\")=(.*)$");
                        if (m.Success) key[m.Groups[1].Value.Trim('"')] = m.Groups[2].Value;
                    }
                }
                return keys;
            }
            var list = new List<Change>();
            var a = Parse(old);
            var b = Parse(now);
            string Name(string k) => "Registry: " + (k.Length > root.Length && Folders.Inside(k, root) ? k.Substring(root.Length + 1) : k.Substring(k.LastIndexOf('\\') + 1));
            foreach (var k in b)
            {
                if (!a.TryGetValue(k.Key, out var was)) { list.Add(new Change { Kind = ChangeKind.OnlyHere, Name = Name(k.Key) }); continue; }
                var lines = k.Value.Where(v => !was.TryGetValue(v.Key, out var o) || o != v.Value).Select(v => v.Key + " = " + v.Value)
                    .Concat(was.Keys.Where(v => !k.Value.ContainsKey(v)).Select(v => "Removed: " + v)).ToList();
                if (lines.Count > 0) list.Add(new Change { Kind = ChangeKind.Different, Name = Name(k.Key), Lines = Shorten(lines) });
            }
            list.AddRange(a.Keys.Where(k => !b.ContainsKey(k)).Select(k => new Change { Kind = ChangeKind.OnlyInBackup, Name = Name(k) }));
            return list;
        }
    }
}
