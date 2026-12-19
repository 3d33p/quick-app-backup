using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace QuickAppBackup.Core
{
    /// <summary>
    /// Backs up one Brave profile at a time.
    ///
    /// Chromium signs some settings with an ID of the Windows installation ("Secure Preferences": installed extensions,
    /// home page, startup pages, default search engine) and throws them away when they turn up on another one. Those
    /// aren't copied. They are listed on a page with links instead, so they can be added again in a few clicks. What an
    /// extension has stored isn't signed, and the extension finds it again once it's installed.
    ///
    /// Only known-good files are copied. Passwords, cookies, autofill, cards, sync keys, wallets, site data and caches never are.
    /// </summary>
    public static class BrowserProfiles
    {
        public const string Kind = "browser-profile";

        public sealed class Browser
        {
            public string Id, Name, UserData, Process, Exe;
        }

        static readonly Browser[] Browsers =
        {
            new Browser { Id = "brave-origin", Name = "Brave Origin", Process = "brave", UserData = @"%LOCALAPPDATA%\BraveSoftware\Brave-Origin\User Data", Exe = @"BraveSoftware\Brave-Origin\Application\brave.exe" },
            new Browser { Id = "brave", Name = "Brave", Process = "brave", UserData = @"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\User Data", Exe = @"BraveSoftware\Brave-Browser\Application\brave.exe" },
        };

        static readonly string[] Databases = { "History", "Favicons", "Top Sites", "Shortcuts" };
        static readonly string[] PlainFiles = { "Bookmarks", "AccountBookmarks", "Custom Dictionary.txt" };
        static readonly string[] PlainDirs = { "sanitized_background_images", "AdBlock Custom Resources" };
        static readonly string[] ExtensionStores = { "Local Extension Settings", "Sync Extension Settings" };

        /// <summary>Password managers and wallets. The extension is listed, its data isn't copied; signing in brings it back.</summary>
        static readonly HashSet<string> Secret = new HashSet<string>
        {
            "nngceckbapebfimnlniiiahkandclblb", "jbkfoedolllekgbhcbcoahefnbanhhlh", // Bitwarden (Chrome store, Edge store)
            "aeblfdkhhhdcdjpifhhbdiojplfjncoa", "dppgmdbiimibapkepcbdbmkaabgiofem", // 1Password
            "hdokiejnpimakedhajhdlcegeplioahd", // LastPass
            "fdjamakpfbbddfjaooikfcpapjohcfmg", // Dashlane
            "ghmbeldphafepmbegfdlkpapadhbakde", // Proton Pass
            "oboonakemofpalcgghocfoadofidjkkk", // KeePassXC
            "eiaeiblijfjekdanodkjadfinkhbfgcd", // NordPass
            "bfogiafebfohielmmehodmfbbebbbpei", // Keeper
            "nkbihfbeogaeaoehlefnkodbefgpgknn", // MetaMask
            "bfnaelmomeimhlpmgjnjophhpkkoljpa", // Phantom
        };

        static readonly Regex StoreId = new Regex("^[a-p]{32}$");

        // ------------------------------------------------------------------ finding

        /// <summary>One app entry per profile, named the way the browser names it.</summary>
        public static List<AppDef> Find()
        {
            var list = new List<AppDef>();
            foreach (var b in Browsers)
            {
                string root = Folders.Expand(b.UserData, null);
                if (root == null || !Directory.Exists(root)) continue;
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in Profiles(root))
                    list.Add(new AppDef
                    {
                        // By name, like restoring: the same profile can be in another folder on another PC.
                        id = "browser-" + b.Id + "-" + Regex.Replace(names.Add(p.Value) ? p.Value : p.Value + " " + p.Key, @"\W", "-").ToLowerInvariant(),
                        name = b.Name + ": " + p.Value,
                        restoreNote = "Extensions and a few protected settings have to be added again. You get a page with links for that.",
                        items = new List<ItemDef> { new ItemDef { kind = Kind, path = b.UserData + "\\" + p.Key, key = p.Value } },
                    });
            }
            return list;
        }

        /// <summary>Folder name -> profile name.</summary>
        static Dictionary<string, string> Profiles(string root)
        {
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cache = Get(ReadJson(Path.Combine(root, "Local State")), "profile.info_cache") as Dictionary<string, object>;
            foreach (var d in Directory.GetDirectories(root).Select(Path.GetFileName).OrderBy(n => n.Length).ThenBy(n => n))
            {
                if (d != "Default" && !Regex.IsMatch(d, @"^Profile \d+$")) continue;
                if (!File.Exists(Path.Combine(root, d, "Preferences"))) continue;
                found[d] = cache != null && cache.TryGetValue(d, out var info) && Get(info, "name") is string n && n.Length > 0 ? n : d;
            }
            return found;
        }

        public static string NameOf(string dir) => Profiles(Path.GetDirectoryName(dir)).TryGetValue(Path.GetFileName(dir), out var n) ? n : Path.GetFileName(dir);

        static Browser BrowserOf(string target) =>
            Browsers.FirstOrDefault(b => target != null && target.StartsWith(b.UserData + "\\", StringComparison.OrdinalIgnoreCase));

        public static string ProcessOf(string target) => BrowserOf(target)?.Process;

        public static bool Exists(string dir) => dir != null && File.Exists(Path.Combine(dir, "Preferences"));

        // ------------------------------------------------------------------ backing up

        static IEnumerable<string> Files(string dir) =>
            PlainFiles.Concat(Databases).Where(f => File.Exists(Path.Combine(dir, f)));

        static IEnumerable<string> Dirs(string dir)
        {
            foreach (var d in PlainDirs) if (Directory.Exists(Path.Combine(dir, d))) yield return d;
            foreach (var store in ExtensionStores.Select(s => Path.Combine(dir, s)).Where(Directory.Exists))
                foreach (var e in Directory.GetDirectories(store))
                    if (StoreId.IsMatch(Path.GetFileName(e)) && !Secret.Contains(Path.GetFileName(e)))
                        yield return Path.Combine(Path.GetFileName(store), Path.GetFileName(e));
            string idb = Path.Combine(dir, "IndexedDB");
            if (Directory.Exists(idb))
                foreach (var e in Directory.GetDirectories(idb, "chrome-extension_*")) // the other folders belong to websites
                {
                    var m = Regex.Match(Path.GetFileName(e), @"^chrome-extension_([a-p]{32})_");
                    if (m.Success && !Secret.Contains(m.Groups[1].Value)) yield return Path.Combine("IndexedDB", Path.GetFileName(e));
                }
        }

        /// <summary>Everything that would be copied, as relative paths.</summary>
        public static IEnumerable<string> AllFiles(string dir) =>
            Files(dir).Concat(new[] { "Preferences" }).Concat(Dirs(dir).SelectMany(d => Engine.Walk(Path.Combine(dir, d), null)
                .Where(f => !Regex.IsMatch(Path.GetFileName(f), @"^(LOG(\.old)?|CURRENT|MANIFEST-.*)$")).Select(f => Path.Combine(d, f))));

        public static long Size(string dir)
        {
            long total = 0;
            foreach (var f in Files(dir).Concat(new[] { "Preferences" })) total += new FileInfo(Path.Combine(dir, f)).Length;
            foreach (var d in Dirs(dir))
                try { total += new DirectoryInfo(Tools.Long(Path.Combine(dir, d))).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
            return total;
        }

        /// <summary>Puts a cleaned copy of the profile in a folder, ready for zipping.</summary>
        public static void Collect(string dir, string to, List<string> problems)
        {
            string profile = Path.Combine(to, "profile");
            Directory.CreateDirectory(profile);
            foreach (var f in Files(dir))
                try { File.Copy(Path.Combine(dir, f), Path.Combine(profile, f)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { problems.Add(f + ": " + ex.Message); }
            foreach (var d in Dirs(dir))
                try { CopyDatabase(Path.Combine(dir, d), Path.Combine(profile, d)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { problems.Add(d + ": " + ex.Message); }

            // Newer versions also keep an encrypted copy that only this Windows account can read, and may stop writing the plain one.
            string plain = Path.Combine(dir, "Bookmarks"), enc = Path.Combine(dir, "EncryptedBookmarks2");
            if (File.Exists(enc) && (!File.Exists(plain) || File.GetLastWriteTimeUtc(enc) - File.GetLastWriteTimeUtc(plain) > TimeSpan.FromDays(1)))
                problems.Add("Bookmarks are only up to date in an encrypted file that can't be moved. Export them from the bookmark manager too.");

            var prefs = ReadJson(Path.Combine(dir, "Preferences")) ?? throw new IOException("The profile's Preferences file can't be read.");
            foreach (var k in prefs.Keys.Where(k => k.StartsWith("brave_sync")).ToList()) prefs.Remove(k);
            foreach (var k in new[] { "account_info", "account_values", "google", "signin", "sync", "gcm", "protection", "brave.wallet", "extensions.settings" })
                Remove(prefs, k);
            WriteJson(Path.Combine(profile, "Preferences"), prefs);

            WriteJson(Path.Combine(to, "browser.json"), FromLocalState(dir));
            WriteJson(Path.Combine(to, "readd.json"), ReadManual(dir));
        }

        static void CopyDatabase(string from, string to)
        {
            from = Tools.Long(from);
            to = Tools.Long(to);
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) if (Path.GetFileName(f) != "LOCK") File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
            foreach (var d in Directory.GetDirectories(from)) CopyDatabase(d, Path.Combine(to, Path.GetFileName(d)));
        }

        static readonly string[] Looks =
        {
            "name", "is_using_default_name", "avatar_icon", "is_using_default_avatar", "profile_highlight_color",
            "default_avatar_fill_color", "default_avatar_stroke_color", "profile_color_seed",
        };

        /// <summary>Parts of the profile that the browser keeps outside the profile's folder.</summary>
        static Dictionary<string, object> FromLocalState(string dir)
        {
            var state = ReadJson(Path.Combine(Path.GetDirectoryName(dir), "Local State"));
            var cache = Get(state, "profile.info_cache") as Dictionary<string, object>;
            var look = new Dictionary<string, object>();
            if (cache != null && cache.TryGetValue(Path.GetFileName(dir), out var v) && v is Dictionary<string, object> info)
                foreach (var k in Looks) if (info.ContainsKey(k)) look[k] = info[k];
            var ads = new Dictionary<string, object>();
            foreach (var k in new[] { "custom_filters", "regional_filters", "list_subscriptions" })
                if (Get(state, "brave.ad_block." + k) is object o) ads[k] = o;
            return new Dictionary<string, object> { ["look"] = look, ["ad_block"] = ads, ["flags"] = Get(state, "browser.enabled_labs_experiments") };
        }

        // ------------------------------------------------------------------ what has to be added by hand

        public sealed class Extension
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public bool Off { get; set; }
            /// <summary>Folder of an extension loaded in developer mode.</summary>
            public string Folder { get; set; }
        }

        public sealed class Manual
        {
            public List<Extension> Extensions { get; set; } = new List<Extension>();
            /// <summary>Setting -> value, in words.</summary>
            public Dictionary<string, string> Settings { get; set; } = new Dictionary<string, string>();
            /// <summary>Shortcut -> "name: address".</summary>
            public Dictionary<string, string> SearchEngines { get; set; } = new Dictionary<string, string>();
        }

        static Manual ReadManual(string dir)
        {
            var m = new Manual();
            foreach (var file in new[] { "Secure Preferences", "Preferences" })
            {
                var p = ReadJson(Path.Combine(dir, file));
                if (p == null) continue;
                if (Get(p, "extensions.settings") is Dictionary<string, object> all)
                    foreach (var kv in all.OrderBy(k => k.Key, StringComparer.Ordinal))
                    {
                        long where = Get(kv.Value, "location") is long l ? l : 0;
                        // 1-3 and 6: installed by the user or another program. 4: loaded from a folder. The rest is built in.
                        if (!StoreId.IsMatch(kv.Key) || !(where >= 1 && where <= 4 || where == 6) || m.Extensions.Any(e => e.Id == kv.Key)) continue;
                        object why = Get(kv.Value, "disable_reasons");
                        m.Extensions.Add(new Extension
                        {
                            Id = kv.Key, Name = ExtensionName(dir, kv.Key, kv.Value), Folder = where == 4 ? Get(kv.Value, "path") as string : null,
                            Off = Get(kv.Value, "state") is long s && s == 0 || why is long w && w != 0 || why is object[] list && list.Length > 0,
                        });
                    }

                if (Get(p, "homepage") is string home && home.Length > 0 && Get(p, "homepage_is_newtabpage") is bool ntp && !ntp) m.Settings["Home page"] = home;
                if (Get(p, "session.restore_on_startup") is long start)
                {
                    if (start == 1) m.Settings["On startup"] = "Continue where you left off";
                    if (start == 4 && Get(p, "session.startup_urls") is object[] urls) m.Settings["On startup"] = "Open " + string.Join(" , ", urls);
                }
                if (Get(p, "default_search_provider_data.template_url_data.short_name") is string engine) m.Settings["Default search engine"] = engine;
                if (Get(p, "pinned_tabs") is object[] tabs && tabs.Length > 0)
                    m.Settings["Pinned tabs"] = string.Join(" , ", tabs.Select(t => Get(t, "url") as string).Where(u => u != null));
            }
            try
            {
                foreach (var r in StateDb.Query(Path.Combine(dir, "Web Data"),
                             "SELECT keyword, short_name, url FROM keywords WHERE prepopulate_id = 0 AND safe_for_autoreplace = 0", 3))
                    if (!r[0].StartsWith("@")) m.SearchEngines[r[0]] = r[1] + ": " + r[2].Replace("{searchTerms}", "%s");
            }
            catch (IOException) { /* no search engines of your own, or a newer format */ }
            return m;
        }

        static string ExtensionName(string dir, string id, object settings)
        {
            object manifest = Get(settings, "manifest");
            string root = null;
            try
            {
                string versions = Path.Combine(dir, "Extensions", id);
                if (Directory.Exists(versions)) root = Directory.GetDirectories(versions).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
                if (root != null) manifest = ReadJson(Path.Combine(root, "manifest.json")) ?? manifest;
            }
            catch (IOException) { }
            string name = Get(manifest, "name") as string;
            if (name == null) return id;
            var key = Regex.Match(name, "^__MSG_(.+)__$");
            if (!key.Success) return name;
            if (root == null || !(Get(manifest, "default_locale") is string locale) || !Regex.IsMatch(locale, @"^\w+$")) return id;
            var texts = ReadJson(Path.Combine(root, "_locales", locale, "messages.json"));
            var hit = texts?.FirstOrDefault(t => t.Key.Equals(key.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Value;
            return Get(hit, "message") as string ?? id;
        }

        // ------------------------------------------------------------------ restoring

        /// <summary>
        /// Which folder a profile goes to on this PC: the profile with the same name, else its old folder if that's free
        /// (the first profile always goes to the first profile), else a new one. Never another profile's folder.
        /// </summary>
        public static string TargetDir(Part part)
        {
            string original = Folders.Expand(part.Target, null), root = Path.GetDirectoryName(original), folder = Path.GetFileName(original);
            if (!Directory.Exists(root)) return original;
            var now = Profiles(root);
            if (now.TryGetValue(folder, out var same) && same == part.Key) return original;
            var named = now.Where(p => p.Value == part.Key).Select(p => p.Key).FirstOrDefault();
            if (named != null) return Path.Combine(root, named);
            if (folder == "Default" || !Directory.Exists(original)) return original;
            int n = 1;
            while (Directory.Exists(Path.Combine(root, "Profile " + n))) n++;
            return Path.Combine(root, "Profile " + n);
        }

        /// <param name="staged">The extracted part.</param>
        public static void Restore(Part part, string staged, AppResult result)
        {
            var browser = BrowserOf(part.Target) ?? throw new IOException("This browser isn't supported.");
            string dir = TargetDir(part), root = Path.GetDirectoryName(dir), folder = Path.GetFileName(dir);
            string statePath = Path.Combine(root, "Local State");
            var state = ReadJson(statePath) ?? throw new IOException($"Install {browser.Name}, open it once and close it, then restore again.");

            string from = Path.Combine(staged, "profile");
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(from).Where(f => Path.GetFileName(f) != "Preferences"))
            {
                string name = Path.GetFileName(f);
                foreach (var side in new[] { "-journal", "-wal", "-shm" }) File.Delete(Path.Combine(dir, name + side)); // belongs to the old database
                Tools.CopyFile(f, Path.Combine(dir, name));
            }
            // An encrypted copy would win over the restored file. The browser makes a new one by itself.
            if (File.Exists(Path.Combine(from, "Bookmarks")))
                foreach (var f in new[] { "EncryptedBookmarks", "EncryptedBookmarks2", "Bookmarks.bak" }) File.Delete(Path.Combine(dir, f));
            if (File.Exists(Path.Combine(from, "AccountBookmarks")))
                foreach (var f in new[] { "EncryptedAccountBookmarks", "EncryptedAccountBookmarks2" }) File.Delete(Path.Combine(dir, f));
            foreach (var d in Directory.GetDirectories(from))
                if (PlainDirs.Contains(Path.GetFileName(d))) Tools.CopyDir(d, Path.Combine(dir, Path.GetFileName(d)));
                else foreach (var db in Directory.GetDirectories(d)) Tools.Swap(db, Path.Combine(dir, Path.GetFileName(d), Path.GetFileName(db)));
            Tools.CopyFile(Path.Combine(from, "Preferences"), Path.Combine(dir, "Preferences"));

            MergeLocalState(state, folder, part.Key, ReadJson(Path.Combine(staged, "browser.json")));
            string temp = statePath + ".qab-new";
            WriteJson(temp, state);
            File.Replace(temp, statePath, statePath + ".qab-old");

            var want = Json.Read<Manual>(File.ReadAllText(Path.Combine(staged, "readd.json"), Encoding.UTF8));
            string page = Page(browser, part.Key, want, ReadManual(dir));
            if (page == null) return;
            string safe = Regex.Replace(browser.Name + " " + part.Key, @"[^\w \-]", "_");
            string file = Path.Combine(Folders.Known["%DESKTOP%"], "Import by hand", safe + " - finish setup.html");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, page, new UTF8Encoding(true));
            result.Notes.Add($"To finish, open \"{Path.GetFileName(file)}\" from \"Import by hand\" on your desktop, in the {part.Key} profile.");
            string exe = new[] { "%PROGRAMFILES%", "%PROGRAMFILES(X86)%", "%LOCALAPPDATA%" }
                .Where(Folders.Known.ContainsKey).Select(t => Path.Combine(Folders.Known[t], browser.Exe)).FirstOrDefault(File.Exists);
            if (exe != null) result.Open = new OpenPage { Title = browser.Name + ": " + part.Key, Exe = exe, Args = $"--profile-directory=\"{folder}\" \"{file}\"" };
        }

        static void MergeLocalState(Dictionary<string, object> state, string folder, string name, Dictionary<string, object> saved)
        {
            var profile = Child(state, "profile");
            var info = Child(Child(profile, "info_cache"), folder);
            if (Get(saved, "look") is Dictionary<string, object> look) foreach (var kv in look) info[kv.Key] = kv.Value;
            if (!info.ContainsKey("name")) info["name"] = name;
            // The browser numbers new profiles with this counter and would otherwise reuse the folder.
            var number = Regex.Match(folder, @"^Profile (\d+)$");
            if (number.Success)
            {
                long next = long.Parse(number.Groups[1].Value) + 1, now = profile.TryGetValue("profiles_created", out var c) && c is long l ? l : 1;
                profile["profiles_created"] = Math.Max(next, now);
            }

            // Ad block lists and flags are shared by all profiles, so add to them and never take anything away.
            if (Get(saved, "ad_block") is Dictionary<string, object> ads && ads.Count > 0)
            {
                var mine = Child(Child(state, "brave"), "ad_block");
                foreach (var k in new[] { "regional_filters", "list_subscriptions" })
                    if (ads.TryGetValue(k, out var v) && v is Dictionary<string, object> lists)
                        foreach (var kv in lists) Child(mine, k)[kv.Key] = kv.Value;
                if (ads.TryGetValue("custom_filters", out var f) && f is string text)
                {
                    string have = mine.TryGetValue("custom_filters", out var h) ? h as string ?? "" : "";
                    var lines = new HashSet<string>(have.Split('\n').Select(x => x.Trim()));
                    var add = text.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Trim().Length > 0 && !lines.Contains(x.Trim())).ToList();
                    if (have.Length == 0) mine["custom_filters"] = text;
                    else if (add.Count > 0) mine["custom_filters"] = have.TrimEnd('\r', '\n') + "\n" + string.Join("\n", add);
                }
            }
            if (Get(saved, "flags") is object[] flags && flags.Length > 0)
            {
                var b = Child(state, "browser");
                var now = b.TryGetValue("enabled_labs_experiments", out var x) && x is object[] y ? y : new object[0];
                // "name@2" is choice 2 of a flag; keep what's already chosen on this PC.
                var names = new HashSet<string>(now.OfType<string>().Select(n => n.Split('@')[0]));
                b["enabled_labs_experiments"] = now.Concat(flags.OfType<string>().Where(n => !names.Contains(n.Split('@')[0]))).ToArray();
            }
        }

        /// <summary>The page with everything that's still missing, or null if nothing is.</summary>
        static string Page(Browser browser, string profile, Manual want, Manual have)
        {
            var ext = want.Extensions.Where(e => have.Extensions.All(h => h.Id != e.Id)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            var set = want.Settings.Where(s => !have.Settings.TryGetValue(s.Key, out var v) || v != s.Value).ToList();
            var eng = want.SearchEngines.Where(s => !have.SearchEngines.ContainsKey(s.Key)).ToList();
            if (ext.Count + set.Count + eng.Count == 0) return null;

            string H(string s) => WebUtility.HtmlEncode(s);
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"color-scheme\" content=\"light dark\"><title>Finish setup: ")
              .Append(H(profile)).Append("</title><style>body{font:16px/1.5 'Segoe UI',sans-serif;max-width:760px;margin:40px auto;padding:0 20px}" +
                      "li{margin:6px 0}td,th{text-align:left;padding:6px 16px 6px 0;vertical-align:top;overflow-wrap:anywhere}small{opacity:.7}</style></head><body>");
            sb.Append("<h1>").Append(H(browser.Name)).Append(": ").Append(H(profile)).Append("</h1><p>Open this page in the <b>").Append(H(profile))
              .Append("</b> profile. The browser protects these settings, so they can't be copied from another Windows installation.</p>");
            if (ext.Count > 0)
            {
                sb.Append("<h2>Extensions</h2><p>Open each one and click <b>Add</b>. Their settings are already in place, except for password managers and wallets: sign in to those. " +
                          "If one comes back without its settings, close the browser and restore this profile once more.</p><ul>");
                foreach (var e in ext)
                {
                    sb.Append("<li>");
                    if (e.Folder != null) sb.Append(H(e.Name)).Append(" <small>loaded from a folder: ").Append(H(e.Folder)).Append("</small>");
                    else sb.Append("<a target=\"_blank\" href=\"https://chromewebstore.google.com/detail/").Append(StoreId.IsMatch(e.Id ?? "") ? e.Id : "").Append("\">").Append(H(e.Name)).Append("</a>");
                    if (e.Off) sb.Append(" <small>(was turned off)</small>");
                    sb.Append("</li>");
                }
                sb.Append("</ul>");
            }
            void Table(string title, string where, List<KeyValuePair<string, string>> rows)
            {
                if (rows.Count == 0) return;
                sb.Append("<h2>").Append(title).Append("</h2><p>").Append(where).Append("</p><table>");
                foreach (var r in rows) sb.Append("<tr><th>").Append(H(r.Key)).Append("</th><td>").Append(H(r.Value)).Append("</td></tr>");
                sb.Append("</table>");
            }
            Table("Settings", "Set these in the browser's settings.", set);
            Table("Search shortcuts", "Add these under Search engine &gt; Manage search engines and site search.", eng);
            return sb.Append("</body></html>").ToString();
        }

        // ------------------------------------------------------------------ json helpers

        static Dictionary<string, object> ReadJson(string file)
        {
            try { return File.Exists(file) ? Json.ReadAny(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object> : null; }
            catch (FormatException) { return null; }
        }

        static void WriteJson(string file, object o) => File.WriteAllText(file, Json.Write(o), new UTF8Encoding(false));

        static object Get(object o, string path)
        {
            foreach (var k in path.Split('.'))
                if (!(o is Dictionary<string, object> d) || !d.TryGetValue(k, out o)) return null;
            return o;
        }

        static void Remove(Dictionary<string, object> o, string path)
        {
            int i = path.LastIndexOf('.');
            if (i < 0) o.Remove(path);
            else (Get(o, path.Substring(0, i)) as Dictionary<string, object>)?.Remove(path.Substring(i + 1));
        }

        static Dictionary<string, object> Child(Dictionary<string, object> o, string key)
        {
            if (o.TryGetValue(key, out var v) && v is Dictionary<string, object> d) return d;
            var n = new Dictionary<string, object>();
            o[key] = n;
            return n;
        }
    }
}
