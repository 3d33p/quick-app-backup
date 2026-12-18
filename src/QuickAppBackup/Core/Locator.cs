using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace QuickAppBackup.Core
{
    /// <summary>Finds where an app lives, including portable apps that never registered themselves.</summary>
    public static class Locator
    {
        static readonly string[] PortableRoots = { "Apps", "Portable", "PortableApps", "Programs", "Tools", "Software" };
        static List<string> shortcuts;
        static readonly object gate = new object();

        /// <summary>All folders that contain the exe, best guess first.</summary>
        public static List<string> Find(string exe)
        {
            var found = new List<string>();
            void Add(string dir)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(dir)) return;
                    dir = dir.Trim().Trim('"').TrimEnd('\\');
                    if (dir.Length > 2 && File.Exists(Path.Combine(dir, exe)) &&
                        !found.Contains(dir, StringComparer.OrdinalIgnoreCase)) found.Add(dir);
                }
                catch { }
            }
            foreach (var d in FromProcesses(exe)) Add(d);
            foreach (var d in FromRegistry(exe)) Add(d);
            foreach (var d in FromShortcuts(exe)) Add(d);
            foreach (var d in FromFolders()) Add(d);
            return found;
        }

        /// <summary>
        /// Where to start looking by hand for an app that wasn't found: where it was before, a folder that has its name,
        /// the folder with the other portable apps, or Program Files.
        /// </summary>
        public static string Guess(string name, string exe, string before)
        {
            if (!string.IsNullOrEmpty(before))
            {
                if (Directory.Exists(before)) return before;
                string parent = Path.GetDirectoryName(before);
                // Not the top of a drive: that says nothing about where the app is.
                if (parent != null && Path.GetDirectoryName(parent) != null && Directory.Exists(parent)) before = parent; else before = null;
            }
            var roots = Roots().Where(Directory.Exists).ToList();
            return ByName(roots, name, exe) ?? before
                ?? roots.FirstOrDefault(r => PortableRoots.Contains(Path.GetFileName(r), StringComparer.OrdinalIgnoreCase) && !r.StartsWith(LocalAppData, StringComparison.OrdinalIgnoreCase))
                ?? roots.FirstOrDefault();
        }

        /// <summary>Compares letters and digits only, so "Fan Control", "FanControl" and "FanControl_v226" are the same app.</summary>
        public static string ByName(IEnumerable<string> roots, string name, string exe)
        {
            string Key(string s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            var keys = new[] { Key(name), Key(Path.GetFileNameWithoutExtension(exe)) }.Where(k => k.Length > 2).Distinct().ToList();
            var dirs = new List<string>();
            foreach (var r in roots) try { dirs.AddRange(Directory.GetDirectories(r)); } catch { }
            return dirs.FirstOrDefault(d => keys.Contains(Key(Path.GetFileName(d))))
                ?? dirs.FirstOrDefault(d => keys.Any(k => Key(Path.GetFileName(d)).StartsWith(k, StringComparison.Ordinal)));
        }

        static string LocalAppData => Folders.Known.TryGetValue("%LOCALAPPDATA%", out var d) ? d : "?";

        static IEnumerable<string> FromProcesses(string exe)
        {
            var dirs = new List<string>();
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
                using (p)
                    try { dirs.Add(Path.GetDirectoryName(p.MainModule.FileName)); } catch { /* elevated process */ }
            return dirs;
        }

        static IEnumerable<string> FromRegistry(string exe)
        {
            var dirs = new List<string>();
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    try
                    {
                        using (var root = RegistryKey.OpenBaseKey(hive, view))
                        {
                            using (var k = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                                if (k?.GetValue(null) is string p) dirs.Add(DirOf(p));
                            using (var list = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                                foreach (var name in list?.GetSubKeyNames() ?? new string[0])
                                    using (var k = list.OpenSubKey(name))
                                    {
                                        dirs.Add(k?.GetValue("InstallLocation") as string);
                                        dirs.Add(DirOf(k?.GetValue("DisplayIcon") as string));
                                    }
                        }
                    }
                    catch { }
            return dirs;
        }

        static string DirOf(string file)
        {
            if (string.IsNullOrWhiteSpace(file)) return null;
            try { return Path.GetDirectoryName(file.Split(',')[0].Trim().Trim('"')); } catch { return null; }
        }

        static IEnumerable<string> FromShortcuts(string exe)
        {
            lock (gate) if (shortcuts == null) shortcuts = ReadShortcuts();
            return shortcuts.Where(t => t.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase)).Select(DirOf);
        }

        static List<string> ReadShortcuts()
        {
            var targets = new List<string>();
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return targets;
                object shell = Activator.CreateInstance(type);
                foreach (var f in new[]
                {
                    Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu,
                    Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
                })
                    foreach (var lnk in SafeFiles(Environment.GetFolderPath(f), "*.lnk"))
                        try
                        {
                            object s = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                            if (s.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, s, null) is string t && t.Length > 0)
                                targets.Add(t);
                        }
                        catch { }
            }
            catch { }
            return targets;
        }

        static IEnumerable<string> SafeFiles(string dir, string pattern)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) yield break;
            var todo = new Stack<string>();
            todo.Push(dir);
            while (todo.Count > 0)
            {
                string d = todo.Pop();
                string[] files, dirs;
                try { files = Directory.GetFiles(d, pattern); dirs = Directory.GetDirectories(d); } catch { continue; }
                foreach (var f in files) yield return f;
                foreach (var s in dirs) todo.Push(s);
            }
        }

        static List<string> Roots()
        {
            var roots = new List<string>();
            foreach (var t in new[] { "%PROGRAMFILES%", "%PROGRAMFILES(X86)%" })
                if (Folders.Known.TryGetValue(t, out var r)) roots.Add(r);
            if (Folders.Known.TryGetValue("%LOCALAPPDATA%", out var local)) roots.Add(Path.Combine(local, "Programs"));
            try
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                    roots.AddRange(PortableRoots.Select(n => Path.Combine(d.RootDirectory.FullName, n)));
            }
            catch { }
            return roots;
        }

        static IEnumerable<string> FromFolders()
        {
            var dirs = new List<string>();
            foreach (var r in Roots().Where(Directory.Exists))
                try { dirs.AddRange(Directory.GetDirectories(r)); } catch { }
            return dirs;
        }
    }
}
