using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace QuickAppBackup.Core
{
    /// <summary>
    /// Clones the profile Firefox opens by default. Firefox copes with a profile that has moved, so unlike Chromium browsers
    /// the extensions and all settings come along. The profile keeps its folder name, because Firefox ties the default search
    /// engine to it. On a new PC the clone is added next to the profile that's there and made the default.
    ///
    /// Only known files are copied. Passwords, cookies, form data, certificates, the Firefox account, open tabs, website data
    /// and caches never are.
    /// </summary>
    public static class FirefoxProfile
    {
        public const string Kind = "firefox-profile";
        const string Root = @"%APPDATA%\Mozilla\Firefox";

        static readonly string[] PlainFiles =
        {
            "user.js", "extensions.json", "addonStartup.json.lz4", "extension-preferences.json", "extension-settings.json",
            "search.json.mozlz4", "handlers.json", "containers.json", "persdict.dat", "xulstore.json", "compatibility.ini", "times.json",
        };
        /// <summary>places holds bookmarks and history. storage.sqlite is the index of extension data.</summary>
        static readonly string[] Databases =
            { "places.sqlite", "favicons.sqlite", "permissions.sqlite", "content-prefs.sqlite", "storage-sync-v2.sqlite", "storage.sqlite" };
        static readonly string[] SideFiles = { "-wal", "-shm", "-journal" };

        /// <summary>Password managers and wallets. The extension comes along, its data doesn't; signing in brings it back.</summary>
        static readonly string[] Secret =
        {
            "{446900e4-71c2-419f-a6a7-df9c091e268b}", // Bitwarden
            "{d634138d-c276-4fc8-924b-40a0ea21d284}", // 1Password
            "support@lastpass.com", "jetpack-extension@dashlane.com", "78272b6fa58f4a1abaac99321d503a20@proton.me",
            "keepassxc-browser@keepassxc.org", "nordpassStandalone@nordsecurity.com", "KeeperFFStoreExtension@KeeperSecurityInc",
            "webextension@metamask.io",
        };

        /// <summary>Account, sync and per-installation IDs that shouldn't exist twice.</summary>
        static readonly Regex DroppedPrefs = new Regex(
            @"^(services\.sync\.|identity\.fxaccounts\.|toolkit\.profiles\.storeID$|browser\.profiles\.created$|datareporting\.dau\.|" +
            @"toolkit\.telemetry\.cached|dom\.push\.userAgentID$|app\.normandy\.user_id$|nimbus\.profileId$)");

        static readonly Regex PrefLine = new Regex("^user_pref\\(\"((?:[^\"\\\\]|\\\\.)*)\",\\s*(.*)\\);\\s*$");

        // ------------------------------------------------------------------ finding

        public static List<AppDef> Find()
        {
            var list = new List<AppDef>();
            string root = Folders.Expand(Root, null);
            var ini = Ini.Read(Path.Combine(root ?? "", "profiles.ini"));
            string dir = ini == null ? null : Current(ini, root).Dir;
            if (!Exists(dir)) return list;
            list.Add(new AppDef
            {
                id = "browser-firefox", name = "Firefox", processes = new List<string> { "firefox" },
                restoreNote = "Install the same or a newer Firefox first, open it once and close it. Then sign in to your sites, password manager and Firefox account again.",
                items = new List<ItemDef> { new ItemDef { kind = Kind, path = Folders.Tokenize(dir, null) } },
            });
            return list;
        }

        public static bool Exists(string dir) => dir != null && File.Exists(Path.Combine(dir, "prefs.js"));

        struct Choice { public Ini.Section Install; public string Dir; }

        /// <summary>
        /// Every Firefox installation has its own default profile. With more than one (Developer Edition, Nightly),
        /// takes the one that was used last.
        /// </summary>
        static Choice Current(Ini ini, string root)
        {
            var installs = ini.Sections.Where(s => Regex.IsMatch(s.Name, "^Install[0-9A-F]+$"))
                .Select(s => new Choice { Install = s, Dir = DirOf(s.Get("Default"), root) }).ToList();
            var used = installs.Where(c => Exists(c.Dir)).OrderByDescending(c => File.GetLastWriteTimeUtc(Path.Combine(c.Dir, "prefs.js"))).ToList();
            if (used.Count > 0) return used[0];
            if (installs.Count > 0) return installs[0];
            var old = ini.Sections.FirstOrDefault(s => s.Name.StartsWith("Profile") && s.Get("Default") == "1");
            return new Choice { Dir = old == null ? null : DirOf(old.Get("Path"), root) };
        }

        static string DirOf(string path, string root)
        {
            if (string.IsNullOrEmpty(path)) return null;
            path = path.Replace('/', Path.DirectorySeparatorChar);
            return Path.IsPathRooted(path) ? path : Path.Combine(root, path);
        }

        // ------------------------------------------------------------------ backing up

        static IEnumerable<string> Files(string dir) =>
            PlainFiles.Concat(Databases.SelectMany(d => new[] { d, d + "-wal" })).Where(f => File.Exists(Path.Combine(dir, f)));

        static IEnumerable<string> Dirs(string dir)
        {
            foreach (var d in new[] { "extensions", "chrome" }) if (Directory.Exists(Path.Combine(dir, d))) yield return d;
            var ids = ExtensionIds(dir);
            bool Skip(string id) => id != null && Secret.Contains(id, StringComparer.OrdinalIgnoreCase);
            string old = Path.Combine(dir, "browser-extension-data");
            if (Directory.Exists(old))
                foreach (var d in Directory.GetDirectories(old).Select(Path.GetFileName))
                    if (!Skip(d)) yield return Path.Combine("browser-extension-data", d);
            string store = Path.Combine(dir, "storage", "default");
            if (Directory.Exists(store))
                foreach (var d in Directory.GetDirectories(store, "moz-extension+++*").Select(Path.GetFileName)) // the rest belongs to websites
                    if (!Skip(ids.TryGetValue(d.Substring("moz-extension+++".Length).Split('^')[0], out var id) ? id : null))
                        yield return Path.Combine("storage", "default", d);
        }

        /// <summary>Firefox gives every extension a random ID per profile, and names its data after that. Random ID -> extension.</summary>
        static Dictionary<string, string> ExtensionIds(string dir)
        {
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadLines(Path.Combine(dir, "prefs.js"), Encoding.UTF8))
            {
                var m = PrefLine.Match(line);
                if (!m.Success || m.Groups[1].Value != "extensions.webextensions.uuids") continue;
                if (Json.ReadAny(Json.ReadAny(m.Groups[2].Value) as string ?? "") is Dictionary<string, object> all)
                    foreach (var kv in all) if (kv.Value is string uuid) ids[uuid] = kv.Key;
            }
            return ids;
        }

        /// <summary>Everything that would be copied, as relative paths.</summary>
        public static IEnumerable<string> AllFiles(string dir) =>
            Files(dir).Concat(new[] { "prefs.js" }).Concat(Dirs(dir).SelectMany(d => Engine.Walk(Path.Combine(dir, d), null).Select(f => Path.Combine(d, f))));

        public static long Size(string dir)
        {
            long total = new FileInfo(Path.Combine(dir, "prefs.js")).Length + Files(dir).Sum(f => new FileInfo(Path.Combine(dir, f)).Length);
            foreach (var d in Dirs(dir))
                try { total += new DirectoryInfo(Tools.Long(Path.Combine(dir, d))).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
            return total;
        }

        public static void Collect(string dir, string to, List<string> problems)
        {
            // Not switched on in any released version yet. Such files can only be read on this PC.
            string compat = Path.Combine(dir, "compatibility.ini");
            if (File.Exists(compat) && File.ReadAllText(compat).Contains("EncryptedDatabases=1"))
                throw new IOException("This Firefox profile is encrypted for this PC, so it can't be moved.");

            Directory.CreateDirectory(to);
            foreach (var f in Files(dir))
                try { File.Copy(Path.Combine(dir, f), Path.Combine(to, f)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { problems.Add(f + ": " + ex.Message); }
            foreach (var d in Dirs(dir))
                try { Tools.CopyDir(Path.Combine(dir, d), Path.Combine(to, d)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { problems.Add(d + ": " + ex.Message); }

            File.WriteAllLines(Path.Combine(to, "prefs.js"),
                File.ReadLines(Path.Combine(dir, "prefs.js"), Encoding.UTF8)
                    .Where(l => { var m = PrefLine.Match(l); return !m.Success || !DroppedPrefs.IsMatch(m.Groups[1].Value); }),
                new UTF8Encoding(false));

            // The index also lists websites, whose data isn't copied. Firefox fills it in again.
            Clean(Path.Combine(to, "storage.sqlite"), "UPDATE cache SET valid = 0", "DELETE FROM origin");
            Clean(Path.Combine(to, "storage-sync-v2.sqlite"),
                  Secret.Select(id => "DELETE FROM storage_sync_data WHERE ext_id = '" + id + "' COLLATE NOCASE").ToArray());
        }

        static void Clean(string db, params string[] sql)
        {
            if (!File.Exists(db)) return;
            try { StateDb.Execute(db, sql); }
            catch (IOException)
            {
                // Unknown format: better without it than with data that should have been left out.
                foreach (var f in new[] { "" }.Concat(SideFiles)) File.Delete(db + f);
            }
        }

        // ------------------------------------------------------------------ restoring

        public static void Restore(Part part, string staged, AppResult result)
        {
            string root = Folders.Expand(Root, null), iniPath = Path.Combine(root, "profiles.ini");
            string dir = Folders.Expand(part.Target, null);
            var ini = Ini.Read(iniPath);
            var now = ini == null ? default(Choice) : Current(ini, root);
            if (now.Install == null) throw new IOException("Install Firefox, open it once and close it, then restore again.");

            Directory.CreateDirectory(dir);
            foreach (var f in Databases.Where(d => File.Exists(Path.Combine(staged, d))))
                foreach (var side in SideFiles) File.Delete(Path.Combine(dir, f + side)); // belongs to the old database
            // Written again at the next start. An old one would describe the extensions from before.
            File.Delete(Path.Combine(dir, "addonStartup.json.lz4"));
            foreach (var f in Directory.GetFiles(staged)) Tools.CopyFile(f, Path.Combine(dir, Path.GetFileName(f)));
            foreach (var d in new[] { "extensions", "chrome" }.Where(d => Directory.Exists(Path.Combine(staged, d))))
                Tools.Swap(Path.Combine(staged, d), Path.Combine(dir, d));
            foreach (var group in new[] { "browser-extension-data", Path.Combine("storage", "default") })
                if (Directory.Exists(Path.Combine(staged, group)))
                    foreach (var d in Directory.GetDirectories(Path.Combine(staged, group)))
                        Tools.Swap(d, Path.Combine(dir, group, Path.GetFileName(d)));
            string local = Folders.Expand(@"%LOCALAPPDATA%\Mozilla\Firefox\Profiles\" + Path.GetFileName(dir), null);
            if (local != null) Tools.TryDeleteDir(Path.Combine(local, "startupCache"));

            if (now.Dir != null && SameDir(now.Dir, dir)) return;

            bool relative = Folders.Inside(dir, root);
            string path = relative ? dir.Substring(root.Length + 1).Replace('\\', '/') : dir;
            var profiles = ini.Sections.Where(s => Regex.IsMatch(s.Name, @"^Profile\d+$")).ToList();
            if (!profiles.Any(p => SameDir(DirOf(p.Get("Path"), root) ?? "", dir)))
            {
                string name = Regex.Replace(Path.GetFileName(dir), @"^\w+\.", "");
                if (profiles.Any(p => p.Get("Name") == name)) name = Path.GetFileName(dir);
                int n = 0;
                while (profiles.Any(p => p.Name == "Profile" + n)) n++;
                var mine = new Ini.Section("Profile" + n);
                mine.Set("Name", name);
                mine.Set("IsRelative", relative ? "1" : "0");
                mine.Set("Path", path);
                ini.Sections.Add(mine);
            }
            now.Install.Set("Default", path);
            now.Install.Set("Locked", "1");
            string temp = iniPath + ".qab-new";
            ini.Write(temp);
            File.Replace(temp, iniPath, iniPath + ".qab-old");
            if (Exists(now.Dir)) result.Notes.Add("The profile Firefox used until now is still there. You can open or delete it in about:profiles.");
        }

        static bool SameDir(string a, string b) =>
            string.Equals(a.Replace('/', '\\').TrimEnd('\\'), b.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        /// <summary>Just enough to change profiles.ini without losing anything in it.</summary>
        sealed class Ini
        {
            public sealed class Section
            {
                public readonly string Name;
                public readonly List<string> Lines = new List<string>();
                public Section(string name) { Name = name; }

                public string Get(string key) =>
                    Lines.Where(l => l.StartsWith(key + "=", StringComparison.Ordinal)).Select(l => l.Substring(key.Length + 1)).FirstOrDefault();

                public void Set(string key, string value)
                {
                    int i = Lines.FindIndex(l => l.StartsWith(key + "=", StringComparison.Ordinal));
                    if (i >= 0) Lines[i] = key + "=" + value; else Lines.Add(key + "=" + value);
                }
            }

            public readonly List<Section> Sections = new List<Section>();

            public static Ini Read(string file)
            {
                if (!File.Exists(file)) return null;
                var ini = new Ini();
                foreach (var line in File.ReadAllLines(file, Encoding.UTF8).Select(l => l.Trim()).Where(l => l.Length > 0))
                    if (line[0] == '[' && line.EndsWith("]")) ini.Sections.Add(new Section(line.Substring(1, line.Length - 2)));
                    else if (ini.Sections.Count > 0) ini.Sections[ini.Sections.Count - 1].Lines.Add(line);
                return ini;
            }

            public void Write(string file) => File.WriteAllText(file,
                string.Join("\r\n", Sections.Select(s => "[" + s.Name + "]\r\n" + string.Concat(s.Lines.Select(l => l + "\r\n")))), new UTF8Encoding(false));
        }
    }
}
