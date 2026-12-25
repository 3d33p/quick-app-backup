using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using QuickAppBackup.Core;

/// <summary>Runs the engine against throwaway folders that stand in for two PCs. Never touches real app settings.</summary>
static class Tests
{
    static int failed, passed;
    static readonly bool Windows = Path.DirectorySeparatorChar == '\\';
    static string root;

    static void Check(bool ok, string what)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
    }

    static string P(params string[] parts) => Path.Combine(parts);

    static void Put(string file, string text)
    {
        file = Tools.Long(file);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, text);
    }

    static void UsePc(string pc, string user)
    {
        string u = P(root, pc, "Users", user);
        var f = new Dictionary<string, string>
        {
            ["%APPDATA%"] = P(u, "AppData", "Roaming"), ["%LOCALAPPDATA%"] = P(u, "AppData", "Local"),
            ["%DOCUMENTS%"] = P(u, "Documents"), ["%DESKTOP%"] = P(u, "Desktop"), ["%DOWNLOADS%"] = P(u, "Downloads"),
            ["%USERPROFILE%"] = u, ["%PROGRAMDATA%"] = P(root, pc, "PD"), ["%PROGRAMFILES(X86)%"] = P(root, pc, "PF86"), ["%PROGRAMFILES%"] = P(root, pc, "PF"),
        };
        foreach (var d in f.Values) Directory.CreateDirectory(d);
        Folders.Known = f;
    }

    static string F(string token, params string[] rest) => rest.Aggregate(Folders.Known[token], Path.Combine);

    static Engine NewEngine(Settings s = null) => new Engine(s ?? new Settings());
    static List<Plan> Plans(Engine e, params string[] ids) => e.AllApps().Where(a => ids.Contains(a.id)).Select(e.MakePlan).Where(p => p.Found).ToList();
    static readonly Action<string> Quiet = s => { };

    static int Main()
    {
        root = P(Path.GetTempPath(), "qab-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var t in new Action[] { AppList, JsonFormat, PathRewriting, RoundTrip, SafetyNet, DamagedBackups, RegistryAndCustom, BraveProfiles, MoreApps, MediaAndKeys, Scheduling, TwoPcs, Firefox, FolderGuess, ListDetails, Comparing, CleaningUp, WhatChanged, ClosingApps })
            {
                Console.WriteLine(t.Method.Name);
                try { t(); } catch (Exception ex) { Check(false, "threw " + ex); }
            }
        }
        finally { Tools.TryDeleteDir(root); }
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    static void AppList()
    {
        var kinds = new[] { "folder", "file", "registry", "firewall", "extensions", "vscode-state", "browser-extension", "export" };
        var apps = Engine.BuiltIn();
        Check(apps.Count > 0 && apps.All(a => a.id != null && a.name != null && a.items.Count > 0), "apps.json is complete");
        Check(apps.Select(a => a.id).Distinct().Count() == apps.Count, "ids are unique");
        Check(apps.SelectMany(a => a.items).All(i => kinds.Contains(i.kind)), "only known kinds");
        Check(apps.All(a => a.exe != null || !a.items.Any(i => (i.path ?? "").StartsWith("%INSTALL%"))), "%INSTALL% always comes with an exe");
    }

    static void JsonFormat()
    {
        string tricky = "q\" b\\ n\n t\t \u0001 é 日 😀 </x>";
        var s = new Settings { BackupFolder = tricky, Unticked = { "a", "" }, InstallDirs = { [tricky] = @"D:\x" } };
        var back = Json.Read<Settings>("\uFEFF" + Json.Write(s));
        Check(back.BackupFolder == tricky && back.InstallDirs[tricky] == @"D:\x" && back.Unticked.SequenceEqual(s.Unticked), "text survives");
        var p = Json.Read<Part>(Json.Write(new Part { Bytes = 5000000000, Files = 3, Replace = true, Source = "secret" }));
        Check(p.Bytes == 5000000000 && p.Files == 3 && p.Replace && p.Exclude == null && p.Source == null, "numbers, flags and nulls survive");
        var d = (Dictionary<string, object>)Json.ReadAny(" { \"u\" : \"\\u00e9\\/\", \"n\": [ -1.5e2, 7, true, null, {}, [] ] } ");
        var n = (object[])d["n"];
        Check((string)d["u"] == "é/" && (double)n[0] == -150 && (long)n[1] == 7 && (bool)n[2] && n[3] == null && n.Length == 6, "reads standard JSON");
        Check(Json.Read<AppDef>("{\"ID\":\"x\",\"unknown\":[1,{\"a\":2}]}").id == "x", "unknown fields are skipped");
        foreach (var bad in new[] { "", "{", "{\"a\":}", "[1,]", "{} x", "\"abc", "{\"a\" 1}", "nul" })
        {
            bool threw = false;
            try { Json.ReadAny(bad); } catch (FormatException) { threw = true; }
            Check(threw, "refuses broken JSON: " + bad);
        }
    }

    static void PathRewriting()
    {
        var known = Folders.Known;
        try
        {
            Folders.Known = new Dictionary<string, string> { ["%USERPROFILE%"] = @"C:\Users\newname", ["%DOCUMENTS%"] = @"D:\Docs" };
            var fix = new PathFixer(new Dictionary<string, string> { ["%USERPROFILE%"] = @"C:\Users\bob", ["%DOCUMENTS%"] = @"C:\Users\bob\Documents" },
                                    @"D:\Apps\XnConvert", @"E:\Tools\XnConvert");
            void Is(string from, string to) { var r = fix.Fix(from); Check(r == to, from + " -> " + r); }
            Is(@"C:\Users\bob\a", @"C:\Users\newname\a");
            Is(@"""c:\\Users\\Bob\\a""", @"""c:\\Users\\newname\\a""");
            Is("file:///c%3A/Users/bob/a", "file:///c%3A/Users/newname/a");
            Is("D:/Apps/XnConvert/presets/A.xbs, D:/Apps/XnConvert/presets/B.xbs", "E:/Tools/XnConvert/presets/A.xbs, E:/Tools/XnConvert/presets/B.xbs");
            Is(@"C:\Users\bob\Documents\x", @"D:\Docs\x");
            Is(@"C:\Users\bobby\a", @"C:\Users\bobby\a");
            Is(@"C:\Users\bob.old\a", @"C:\Users\bob.old\a");
            Is(@"C:\Users\bob", @"C:\Users\newname");
            var odd = new byte[] { 0x80, 0xFF, 0x00, 0xE9, 0x0A };
            Check(fix.Fix(odd).SequenceEqual(odd), "unknown bytes survive");
            var database = Encoding.ASCII.GetBytes("SQLite format 3\0" + @"C:\Users\bob\Downloads\a.zip");
            Check(ReferenceEquals(fix.Fix(database), database), "databases are never rewritten");
            var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(@"C:\\Users\\bob\\é")).ToArray();
            Check(Encoding.Unicode.GetString(fix.Fix(utf16)).EndsWith(@"C:\\Users\\newname\\é"), "UTF-16 .reg text");
            Check(!new PathFixer(Folders.Known, null, null).Needed, "same PC needs no rewriting");
        }
        finally { Folders.Known = known; }
    }

    static void FillOldPc(Settings s)
    {
        UsePc("old", "bob");
        string ps = F("%APPDATA%", "Adobe", "Adobe Photoshop 2026");
        Put(P(ps, "Adobe Photoshop 2026 Settings", "Brushes.psp"), "brushes");
        Put(P(ps, "AutoRecover", "big.psb"), "huge");
        Put(F("%DOCUMENTS%", "ShareX", "HotkeysConfig.json"), "hotkeys");
        Put(F("%DOCUMENTS%", "ShareX", "Screenshots", "a.png"), "png");
        string ext = F("%LOCALAPPDATA%", "BraveSoftware", "Brave-Origin", "User Data", "Default", "Local Extension Settings", "dlnejlppicbjfcfcedcflplfjajinajd");
        Put(P(ext, "000003.log"), "old-db");
        Put(P(ext, "LOCK"), "");
        Put(F("%APPDATA%", "Cursor", "User", "settings.json"), "{ \"a\": 1 }");
        Put(F("%USERPROFILE%", ".cursor", "extensions", "extensions.json"),
            "[{\"identifier\":{\"id\":\"pub.one\"}},{\"identifier\":{\"id\":\"bad & calc\"}},{\"identifier\":{\"id\":\"pub.two\"}}]");
        StateDb.Write(F("%APPDATA%", "Cursor", "User", "globalStorage", "state.vscdb"), "l13rary.L13-projects", "{\"favorites\":[{\"label\":\"héllo 'x'\"}]}");
        StateDb.Write(F("%APPDATA%", "Cursor", "User", "globalStorage", "state.vscdb"), "other.key", "keep out");
        Put(F("%LOCALAPPDATA%", "Syncthing", "config.xml"), "<configuration/>");
        Put(F("%LOCALAPPDATA%", "Syncthing", "key.pem"), "key");
        Put(F("%LOCALAPPDATA%", "Syncthing", "index-v2", "main.db"), "index");
        Put(F("%APPDATA%", "Desktop Plus", "IndexedDB", "file__0.indexeddb.leveldb", "000005.ldb"), "repos");
        Put(F("%DOCUMENTS%", "Winaero Tweaker.ini"), "tweaks");
        string xn = P(root, "old", "Apps", "XnConvert");
        Put(P(xn, "xnconvert.exe"), "");
        Put(P(xn, "presets", "Renders.xbs"), "preset");
        Put(F("%APPDATA%", "XnConvert", "xnconvert.ini"), "Path=x");
        Put(F("%APPDATA%", "XnConvert", "batch_convert_log.txt"), "log");
        s.InstallDirs["xnconvert"] = xn;
    }

    static readonly string[] Everything =
        { "photoshop", "sharex", "bonjourr", "cursor", "l13-cursor", "syncthing", "desktop-plus", "winaero", "xnconvert" };

    static string MakeBackup()
    {
        var s = new Settings();
        FillOldPc(s);
        var e = NewEngine(s);
        var r = e.Backup(Plans(e, Everything), P(root, "backups"), Quiet);
        Check(r.Apps.Count == Everything.Length && r.Apps.All(a => a.Outcome == Outcome.Done),
              "backup is clean " + string.Join("; ", r.Apps.SelectMany(a => a.Problems)));
        return r.File;
    }

    static void RoundTrip()
    {
        string zip = MakeBackup();
        using (var z = ZipFile.OpenRead(zip))
        {
            var names = z.Entries.Select(x => x.FullName).ToList();
            Check(!names.Any(n => n.Contains("AutoRecover") || n.Contains("Screenshots") || n.Contains("index-v2") || n.EndsWith("/LOCK") || n.Contains("batch_convert")), "caches left out");
        }

        UsePc("new", "alice");
        var s = new Settings();
        string xn = P(root, "new", "Tools", "Xn");
        Put(P(xn, "xnconvert.exe"), "");
        s.InstallDirs["xnconvert"] = xn;
        // The browser was opened once and Bonjourr installed, so a different database is there.
        string ext = F("%LOCALAPPDATA%", "BraveSoftware", "Brave-Origin", "User Data", "Default", "Local Extension Settings", "dlnejlppicbjfcfcedcflplfjajinajd");
        Put(P(ext, "000009.log"), "new-db");
        Put(F("%DOCUMENTS%", "ShareX", "Mine.json"), "mine");

        var r = NewEngine(s).Restore(zip, Everything, P(root, "backups"), Quiet);
        string Text(string f) => File.Exists(f) ? File.ReadAllText(f) : null;
        Check(Text(F("%APPDATA%", "Adobe", "Adobe Photoshop 2026", "Adobe Photoshop 2026 Settings", "Brushes.psp")) == "brushes", "Photoshop");
        Check(Text(F("%DOCUMENTS%", "ShareX", "HotkeysConfig.json")) == "hotkeys" && Text(F("%DOCUMENTS%", "ShareX", "Mine.json")) == "mine", "ShareX merged");
        Check(Text(P(ext, "000003.log")) == "old-db" && !File.Exists(P(ext, "000009.log")), "Bonjourr database swapped, not mixed");
        Check(!Directory.Exists(ext + ".qab-old"), "no leftovers after swap");
        Check(Text(F("%APPDATA%", "Cursor", "User", "settings.json")) == "{ \"a\": 1 }", "Cursor settings");
        var kv = StateDb.Read(F("%APPDATA%", "Cursor", "User", "globalStorage", "state.vscdb"), "L13RARY.l13-projects");
        Check(kv != null && kv[0] == "l13rary.L13-projects" && kv[1].Contains("héllo 'x'"), "L13 projects, even without a database yet");
        Check(StateDb.Read(F("%APPDATA%", "Cursor", "User", "globalStorage", "state.vscdb"), "other.key") == null, "other editor state isn't copied");
        Check(Text(F("%LOCALAPPDATA%", "Syncthing", "key.pem")) == "key" && !Directory.Exists(F("%LOCALAPPDATA%", "Syncthing", "index-v2")), "Syncthing identity without index");
        Check(Text(F("%APPDATA%", "Desktop Plus", "IndexedDB", "file__0.indexeddb.leveldb", "000005.ldb")) == "repos", "Desktop Plus");
        Check(Text(P(xn, "presets", "Renders.xbs")) == "preset", "XnConvert presets go to the new install folder");
        Check(Text(F("%DESKTOP%", "Import by hand", "Winaero Tweaker.ini")) == "tweaks", "Winaero export lands on the desktop");
        var cursor = r.Apps.Single(a => a.Id == "cursor");
        Check(cursor.Outcome == Outcome.Partly && cursor.Problems[0].Contains("editor"), "missing editor is reported, rest is restored");
        Check(r.Apps.Where(a => a.Id != "cursor").All(a => a.Outcome == Outcome.Done), "everything else is clean " + string.Join("; ", r.Apps.SelectMany(a => a.Problems)));
    }

    static void SafetyNet()
    {
        string zip = MakeBackup();
        string file = F("%DOCUMENTS%", "ShareX", "HotkeysConfig.json");
        string db = F("%APPDATA%", "Cursor", "User", "globalStorage", "state.vscdb");
        Put(file, "changed");
        StateDb.Write(db, "L13RARY.l13-projects", "changed");
        var ids = new[] { "sharex", "l13-cursor" };
        var r = NewEngine().Restore(zip, ids, P(root, "safety"), Quiet);
        Check(File.ReadAllText(file) == "hotkeys", "restored over the current file");
        Check(StateDb.Read(db, "other.key")?[1] == "keep out", "other extensions' state untouched");
        Check(r.SafetyFile != null && File.Exists(r.SafetyFile), "safety backup made");
        NewEngine().Restore(r.SafetyFile, ids, P(root, "safety2"), Quiet);
        Check(File.ReadAllText(file) == "changed" && StateDb.Read(db, "L13RARY.l13-projects")[1] == "changed", "undo brings the old settings back");

        if (Windows)
        {
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool refused = false;
                try { NewEngine().Restore(zip, new[] { "sharex" }, P(root, "safety3"), Quiet); } catch (IOException) { refused = true; }
                Check(refused, "refuses to restore when the current settings can't be saved");
            }
            // A stand-in for cursor.cmd, in a folder with a space, that records what it's asked to install.
            string cmd = F("%LOCALAPPDATA%", "Programs", "cursor", "resources", "app", "bin", "cursor.cmd"), said = P(root, "installed.txt");
            Put(cmd, "@echo %*>>\"" + said + "\"\r\n");
            Put(F("%USERPROFILE%", ".cursor", "extensions", "extensions.json"), "[{\"identifier\":{\"id\":\"pub.one\"}}]");
            var c = NewEngine().Restore(zip, new[] { "cursor" }, P(root, "safety4"), Quiet);
            Check(c.Apps[0].Outcome == Outcome.Done && File.ReadAllText(said).Trim() == "--install-extension pub.two",
                  "installs only missing extensions, ignores unsafe ids");

            string ldb = F("%APPDATA%", "Desktop Plus", "IndexedDB", "x");
            Put(P(ldb, "LOCK"), "");
            Check(!Engine.DatabaseInUse(ldb), "closed database is free");
            using (new FileStream(P(ldb, "LOCK"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(Engine.DatabaseInUse(ldb), "open database is noticed");
        }
    }

    static void DamagedBackups()
    {
        string Throws(Action a) { try { a(); return null; } catch (Exception ex) { return ex.Message; } }
        string other = P(root, "other.zip");
        using (var z = ZipFile.Open(other, ZipArchiveMode.Create)) z.CreateEntry("x.txt");
        Check(Throws(() => Engine.ReadManifest(other))?.Contains("wasn't made by") == true, "random zip is refused");

        UsePc("evil", "eve");
        string evil = P(root, "evil.zip");
        var m = new Manifest { Folders = new Dictionary<string, string>() };
        var app = new BackedUpApp { Id = "x", Name = "X" };
        app.Parts.Add(new Part { Kind = "folder", Zip = "data/x/0/", Target = @"%APPDATA%\X", Files = 1 });
        m.Apps.Add(app);
        using (var z = ZipFile.Open(evil, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write(Json.Write(m));
            using (var w = new StreamWriter(z.CreateEntry("data/x/0/../../../../evil.txt").Open())) w.Write("evil");
        }
        var r = NewEngine().Restore(evil, new[] { "x" }, P(root, "safety"), Quiet);
        Check(r.Apps[0].Outcome == Outcome.Failed && r.Apps[0].Problems[0].Contains("unsafe"), "paths that climb out are refused");
        m.Format = 99;
        string future = P(root, "future.zip");
        using (var z = ZipFile.Open(future, ZipArchiveMode.Create))
        using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write(Json.Write(m));
        Check(Throws(() => Engine.ReadManifest(future))?.Contains("newer") == true, "newer format is refused");
    }

    static void BraveProfiles()
    {
        const string Ext = "dlnejlppicbjfcfcedcflplfjajinajd", Bitwarden = "nngceckbapebfimnlniiiahkandclblb";
        string Root() => F("%LOCALAPPDATA%", "BraveSoftware", "Brave-Origin", "User Data");
        object Dig(string file, params string[] keys) => keys.Aggregate(Json.ReadAny(File.ReadAllText(file)), (o, k) => o is Dictionary<string, object> d && d.TryGetValue(k, out var v) ? v : null);

        UsePc("bold", "bob");
        Put(P(Root(), "Local State"), "{\"profile\":{\"info_cache\":{\"Default\":{\"name\":\"Personal\",\"gaia_id\":\"g\"},\"Profile 1\":{\"name\":\"Work\",\"avatar_icon\":\"icon7\"}},\"profiles_created\":2}," +
            "\"brave\":{\"ad_block\":{\"custom_filters\":\"||a.com^\\n||b.com^\"}},\"browser\":{\"enabled_labs_experiments\":[\"flag@1\"]}}");
        foreach (var d in new[] { "Default", "Profile 1", "System Profile" })
        {
            string dir = P(Root(), d);
            Put(P(dir, "Preferences"), "{\"zoom\":1.0,\"dl\":\"C:\\\\x\",\"account_info\":[\"me\"],\"brave_sync_v2\":{\"seed\":\"s\"},\"brave\":{\"wallet\":{\"k\":1},\"tabs\":{\"vertical\":true}}}");
            Put(P(dir, "Secure Preferences"), "{\"homepage\":\"https://home.example/\",\"homepage_is_newtabpage\":false,\"extensions\":{\"settings\":{" +
                "\"" + Ext + "\":{\"location\":1,\"manifest\":{\"name\":\"__MSG_n__\"}},\"" + Bitwarden + "\":{\"location\":1,\"disable_reasons\":[1],\"manifest\":{\"name\":\"Bit<warden>\"}}," +
                "\"mnojpmjdmbbfmejpflffifhffcmidifd\":{\"location\":5,\"manifest\":{\"name\":\"Built in\"}}}}}");
            Put(P(dir, "Extensions", Ext, "1.0_0", "manifest.json"), "{\"name\":\"__MSG_n__\",\"default_locale\":\"en\"}");
            Put(P(dir, "Extensions", Ext, "1.0_0", "_locales", "en", "messages.json"), "{\"N\":{\"message\":\"Bonjourr\"}}");
            Put(P(dir, "Bookmarks"), "bookmarks of " + d);
            Put(P(dir, "History"), "history");
            Put(P(dir, "Login Data"), "PASSWORDS");
            Put(P(dir, "Network", "Cookies"), "COOKIES");
            Put(P(dir, "Local Extension Settings", Ext, "1.log"), "ext of " + d);
            Put(P(dir, "Local Extension Settings", Bitwarden, "1.log"), "VAULT");
            Put(P(dir, "IndexedDB", "chrome-extension_" + Ext + "_0.indexeddb.leveldb", "1.log"), "idb");
            Put(P(dir, "IndexedDB", "https_site.com_0.indexeddb.leveldb", "1.log"), "SITE");
        }
        var e = NewEngine();
        var found = e.AllApps().Where(a => a.id.StartsWith("browser-")).ToList();
        Check(string.Join("|", found.Select(a => a.name)) == "Brave Origin: Personal|Brave Origin: Work", "each profile is listed by name");
        string work = found[1].id;
        var b = e.Backup(Plans(e, work), P(root, "brave"), Quiet);
        Check(b.Apps.Single().Outcome == Outcome.Done, "one profile backs up alone " + string.Join("; ", b.Apps[0].Problems));
        using (var z = ZipFile.OpenRead(b.File))
        {
            string all = string.Join("\n", z.Entries.Select(x => { using (var r = new StreamReader(x.Open())) return x.FullName + " " + r.ReadToEnd(); }));
            Check(!new[] { "PASSWORDS", "COOKIES", "VAULT", "SITE", "account_info", "brave_sync", "wallet", "of Default" }.Any(all.Contains), "no secrets, site data or other profile in the backup");
        }

        // New PC: the first profile has the default name, and "Profile 1" is somebody else.
        UsePc("bnew", "alice");
        Put(P(Root(), "Local State"), "{\"os_crypt\":{\"k\":\"keep\"},\"brave\":{\"ad_block\":{\"custom_filters\":\"||b.com^\\n||c.com^\"}},\"profile\":{\"info_cache\":{\"Default\":{\"name\":\"Your Brave\"},\"Profile 1\":{\"name\":\"Games\"}},\"profiles_created\":2}}");
        Put(P(Root(), "Default", "Preferences"), "{}");
        Put(P(Root(), "Profile 1", "Preferences"), "{}");
        Put(P(Root(), "Profile 1", "Bookmarks"), "games");
        var res = NewEngine().Restore(b.File, new[] { work }, P(root, "safety"), Quiet);
        string p2 = P(Root(), "Profile 2"), ls = P(Root(), "Local State");
        Check(res.Apps[0].Outcome == Outcome.Done, "profile restores " + string.Join("; ", res.Apps[0].Problems));
        Check(File.ReadAllText(P(Root(), "Profile 1", "Bookmarks")) == "games", "another profile in the same folder is left alone");
        Check(File.ReadAllText(P(p2, "Bookmarks")) == "bookmarks of Profile 1" && File.ReadAllText(P(p2, "Local Extension Settings", Ext, "1.log")) == "ext of Profile 1"
              && Directory.Exists(P(p2, "IndexedDB", "chrome-extension_" + Ext + "_0.indexeddb.leveldb")), "bookmarks and extension data arrive");
        Check((string)Dig(ls, "profile", "info_cache", "Profile 2", "name") == "Work" && (string)Dig(ls, "profile", "info_cache", "Profile 2", "avatar_icon") == "icon7"
              && (long)Dig(ls, "profile", "profiles_created") == 3 && (string)Dig(ls, "os_crypt", "k") == "keep", "browser knows the profile, and the rest of its state is kept");
        Check((string)Dig(ls, "brave", "ad_block", "custom_filters") == "||b.com^\n||c.com^\n||a.com^", "ad block filters are merged");
        Check(Dig(P(p2, "Preferences"), "zoom") is double && (bool)Dig(P(p2, "Preferences"), "brave", "tabs", "vertical"), "preferences keep their types");
        string html = File.ReadAllText(Directory.GetFiles(F("%DESKTOP%", "Import by hand")).Single());
        Check(html.Contains("detail/" + Ext + "\">Bonjourr</a>") && html.Contains("Bit&lt;warden&gt;</a> <small>(was turned off)") && html.Contains("https://home.example/") && !html.Contains("Built in"), "page lists what to add again");

        // Again, over a profile that now has the same name and an encrypted bookmark file.
        Put(P(p2, "EncryptedBookmarks2"), "enc");
        Put(P(p2, "Bookmarks"), "newer");
        Put(P(p2, "Secure Preferences"), "signed");
        res = NewEngine().Restore(b.File, new[] { work }, P(root, "safety"), Quiet);
        Check(!Directory.Exists(P(Root(), "Profile 3")) && File.ReadAllText(P(p2, "Bookmarks")) == "bookmarks of Profile 1" && !File.Exists(P(p2, "EncryptedBookmarks2")), "same name goes to the same profile, encrypted copy can't win");
        Check(File.ReadAllText(P(p2, "Secure Preferences")) == "signed", "the signed file is never touched");
        NewEngine().Restore(res.SafetyFile, new[] { work }, P(root, "safety"), Quiet);
        Check(File.ReadAllText(P(p2, "Bookmarks")) == "newer", "undo works for profiles");

        Directory.Delete(Root(), true);
        res = NewEngine().Restore(b.File, new[] { work }, P(root, "safety"), Quiet);
        Check(res.Apps[0].Outcome == Outcome.Failed && res.Apps[0].Problems[0].Contains("open it once"), "asks for the browser first");
    }

    static void Firefox()
    {
        const string Leaf = "ab12cd34.default-release", Ext = "11111111-1111-1111-1111-111111111111", Bit = "22222222-2222-2222-2222-222222222222";
        string Ff(params string[] rest) => rest.Aggregate(F("%APPDATA%", "Mozilla", "Firefox"), Path.Combine);
        string Read(string f) => File.Exists(Tools.Long(f)) ? File.ReadAllText(Tools.Long(f)) : null;
        string deep = new string('d', 60) + ".files"; // over 260 characters in total, as happens with real profiles
        // Paths in the files are written the Windows way, whatever this test runs on.
        string oldHome = null, newHome = null;
        if (Windows) oldHome = P(root, "fold", "Users", "bob").Replace(@"\", @"\\");

        UsePc("fold", "bob");
        string dir = Ff("Profiles", Leaf);
        Put(Ff("profiles.ini"), "[Install308046B0AF4A39CB]\nDefault=Profiles/" + Leaf + "\nLocked=1\n\n[Profile1]\nName=default\nIsRelative=1\nPath=Profiles/zz.default\nDefault=1\n\n[Profile0]\nName=default-release\nIsRelative=1\nPath=Profiles/" + Leaf + "\n\n[General]\nStartWithLastProfile=1\nVersion=2\n");
        Put(P(dir, "prefs.js"), "// Mozilla User Preferences\n\nuser_pref(\"browser.startup.homepage\", \"https://home.example/\");\nuser_pref(\"services.sync.username\", \"ME@MAIL\");\n" +
            "user_pref(\"toolkit.profiles.storeID\", \"STORE\");\nuser_pref(\"browser.download.dir\", \"" + oldHome + "\\\\dl\");\n" +
            "user_pref(\"extensions.webextensions.uuids\", \"{\\\"ublock@x\\\":\\\"" + Ext + "\\\",\\\"{446900e4-71c2-419f-a6a7-df9c091e268b}\\\":\\\"" + Bit + "\\\"}\");\n");
        Put(P(dir, "extensions", "ublock@x.xpi"), "xpi");
        Put(P(dir, "extensions.json"), "{}");
        Put(P(dir, "search.json.mozlz4"), "search");
        Put(P(dir, "places.sqlite"), "places");
        Put(P(dir, "places.sqlite-wal"), "wal");
        foreach (var f in new[] { "logins.json", "key4.db", "cookies.sqlite", "cert9.db", "signedInUser.json", "formhistory.sqlite", "sessionstore.jsonlz4" }) Put(P(dir, f), "SECRET");
        Put(P(dir, "storage", "default", "moz-extension+++" + Ext + "^userContextId=4294967295", "idb", deep, "1.sqlite"), "ext data");
        Put(P(dir, "storage", "default", "moz-extension+++" + Bit + "^userContextId=4294967295", "idb", "1.sqlite"), "SECRET");
        Put(P(dir, "storage", "default", "https+++site.com", "idb", "1.sqlite"), "SECRET");
        StateDb.Create(P(dir, "storage.sqlite"), "CREATE TABLE cache (valid INTEGER)", "INSERT INTO cache VALUES (1)", "CREATE TABLE origin (origin TEXT)", "INSERT INTO origin VALUES ('https://SECRET')");
        StateDb.Create(P(dir, "storage-sync-v2.sqlite"), "CREATE TABLE storage_sync_data (ext_id TEXT, data TEXT)", "INSERT INTO storage_sync_data VALUES ('ublock@x', 'keep'), ('{446900E4-71c2-419f-a6a7-df9c091e268b}', 'SECRET')");

        var e = NewEngine();
        var b = e.Backup(Plans(e, "browser-firefox"), P(root, "ff"), Quiet);
        Check(b.Apps.Count == 1 && b.Apps[0].Outcome == Outcome.Done, "the default profile is found and saved " + string.Join("; ", b.Apps.SelectMany(a => a.Problems)));
        using (var z = ZipFile.OpenRead(b.File))
            Check(!z.Entries.Any(x => { using (var r = new StreamReader(x.Open(), Encoding.GetEncoding(28591))) { var t = r.ReadToEnd(); return t.Contains("SECRET") || t.Contains("ME@MAIL") || t.Contains("STORE\""); } }),
                  "no passwords, cookies, accounts or site data in the backup");

        UsePc("fnew", "alice");
        if (Windows) newHome = P(root, "fnew", "Users", "alice").Replace(@"\", @"\\");
        var res = NewEngine().Restore(b.File, new[] { "browser-firefox" }, P(root, "safety"), Quiet);
        Check(res.Apps[0].Outcome == Outcome.Failed && res.Apps[0].Problems[0].Contains("open it once"), "asks for Firefox first");

        Put(Ff("profiles.ini"), "[Profile0]\nName=default-release\nIsRelative=1\nPath=Profiles/new.default-release\nStoreID=keep\n\n[InstallE7CF176E110C211B]\nDefault=Profiles/new.default-release\nLocked=1\n\n[General]\nVersion=2\n");
        Put(Ff("Profiles", "new.default-release", "prefs.js"), "new");
        res = NewEngine().Restore(b.File, new[] { "browser-firefox" }, P(root, "safety"), Quiet);
        dir = Ff("Profiles", Leaf);
        string ini = Read(Ff("profiles.ini")).Replace("\r", "");
        Check(res.Apps[0].Outcome == Outcome.Done, "restores next to a fresh profile " + string.Join("; ", res.Apps[0].Problems));
        Check(ini.Contains("[InstallE7CF176E110C211B]\nDefault=Profiles/" + Leaf + "\nLocked=1") && ini.Contains("[Profile1]\nName=" + Leaf + "\nIsRelative=1\nPath=Profiles/" + Leaf + "\n") && ini.Contains("StoreID=keep"), "and becomes the default");
        Check(Read(Ff("Profiles", "new.default-release", "prefs.js")) == "new", "the fresh profile is left alone");
        Check(Read(P(dir, "extensions", "ublock@x.xpi")) == "xpi" && Read(P(dir, "search.json.mozlz4")) == "search" && Read(P(dir, "places.sqlite")) == "places" && Read(P(dir, "places.sqlite-wal")) == "wal"
              && Read(P(dir, "storage", "default", "moz-extension+++" + Ext + "^userContextId=4294967295", "idb", deep, "1.sqlite")) == "ext data", "extensions, their data, search engines and bookmarks arrive");
        Check(StateDb.Query(P(dir, "storage-sync-v2.sqlite"), "SELECT data FROM storage_sync_data", 1).Single()[0] == "keep" && StateDb.Query(P(dir, "storage.sqlite"), "SELECT valid FROM cache", 1).Single()[0] == "0", "shared databases are cleaned, not dropped");
        string prefs = Read(P(dir, "prefs.js"));
        Check(prefs.Contains("home.example") && (!Windows || prefs.Contains(newHome + @"\\dl")), "settings arrive, with paths for the new user");

        // Again over itself, with a newer state, then undo.
        Put(P(dir, "places.sqlite"), "newer");
        Put(P(dir, "places.sqlite-journal"), "stale");
        Put(P(dir, "extensions", "added@x.xpi"), "added");
        Put(P(dir, "logins.json"), "mine");
        string before = Read(Ff("profiles.ini"));
        res = NewEngine().Restore(b.File, new[] { "browser-firefox" }, P(root, "safety"), Quiet);
        Check(Read(P(dir, "places.sqlite")) == "places" && !File.Exists(P(dir, "places.sqlite-journal")) && !File.Exists(P(dir, "extensions", "added@x.xpi")) && Read(P(dir, "logins.json")) == "mine" && Read(Ff("profiles.ini")) == before, "over the same profile, saved passwords stay");
        NewEngine().Restore(res.SafetyFile, new[] { "browser-firefox" }, P(root, "safety"), Quiet);
        Check(Read(P(dir, "places.sqlite")) == "newer" && Read(P(dir, "extensions", "added@x.xpi")) == "added", "undo works for Firefox");
    }

    static void Comparing()
    {
        string folder = P(root, "compare");
        Settings sa = new Settings(), sb = new Settings();
        SyncState State(Settings s, string id)
        {
            var e = NewEngine(s);
            BackupInfo Get(bool mine) => Engine.LastBackups(folder, mine).TryGetValue(id, out var b) ? b : null;
            return e.Compare(e.MakePlan(e.AllApps().Single(a => a.id == id)), Get(false), Get(true));
        }
        void Is(Settings s, string id, SyncState want, string what) { var got = State(s, id); Check(got == want, what + (got == want ? "" : ": " + got)); }
        void Save(Settings s, params string[] ids) { System.Threading.Thread.Sleep(20); NewEngine(s).Backup(Plans(NewEngine(s), ids), folder, Quiet); }
        void A() { UsePc("cmpA", "bob"); Engine.WindowsId = "AAAA"; }
        void B() { UsePc("cmpB", "alice"); Engine.WindowsId = "BBBB"; }
        string Hotkeys() => F("%DOCUMENTS%", "ShareX", "HotkeysConfig.json");
        try
        {
            A();
            Put(Hotkeys(), "mine");
            Put(F("%APPDATA%", "nomacs", "Image Lounge", "settings.ini"), "n");
            Put(F("%DOCUMENTS%", "Winaero Tweaker.ini"), "w");
            Put(F("%APPDATA%", "Desktop Plus", "IndexedDB", "db", "000005.ldb"), "repos");
            Put(F("%APPDATA%", "Desktop Plus", "IndexedDB", "db", "LOG"), "1");
            Is(sa, "sharex", SyncState.NotBackedUp, "nothing saved yet");
            Is(sa, "potplayer", SyncState.Nothing, "app that isn't here and has no backup");
            Save(sa, "sharex", "nomacs", "winaero", "desktop-plus");
            Is(sa, "sharex", SyncState.Same, "up to date after a backup");
            File.SetLastWriteTimeUtc(Hotkeys(), DateTime.UtcNow.AddHours(1));
            Put(F("%APPDATA%", "Desktop Plus", "IndexedDB", "db", "LOG"), "2");
            Is(sa, "sharex", SyncState.Same, "a new date with the same content isn't a change");
            Is(sa, "desktop-plus", SyncState.Same, "starting an app isn't a change to its database");
            Put(Hotkeys(), "mine 2");
            Is(sa, "sharex", SyncState.PcNewer, "edited here: back up");
            Save(sa, "sharex");

            // Clean install: the default settings are newer than the backup, but worth less.
            B();
            Put(Hotkeys(), "defaults");
            File.SetLastWriteTimeUtc(Hotkeys(), DateTime.UtcNow.AddDays(1));
            Is(sb, "sharex", SyncState.BackupNewer, "fresh defaults don't win over the backup");
            Is(sb, "nomacs", SyncState.Missing, "app without settings can be restored");
            var last = Engine.LastBackups(folder);
            Check(last["sharex"].File != last["nomacs"].File, "newest backups are in different files");
            var files = new[] { "sharex", "nomacs", "winaero" }.ToDictionary(i => i, i => last[i].File);
            var r = NewEngine(sb).Restore(files, P(root, "safety"), Quiet);
            Check(r.Apps.Count == 3 && r.Apps.All(a => a.Outcome == Outcome.Done) && File.ReadAllText(Hotkeys()) == "mine 2", "restores from several files at once " + string.Join("; ", r.Apps.SelectMany(a => a.Problems)));
            sb = Json.Read<Settings>(Json.Write(sb));
            Is(sb, "sharex", SyncState.Same, "up to date after a restore, also after a restart");
            Is(sb, "winaero", SyncState.Same, "an export to import by hand counts as restored");
            Put(Hotkeys(), "from B");
            Is(sb, "sharex", SyncState.PcNewer, "edited after the restore: back up");
            Save(sb, "sharex");
            Is(sb, "sharex", SyncState.Same, "and up to date again");

            A();
            Is(sa, "sharex", SyncState.BackupNewer, "the other PC made a newer backup: restore");
            Put(Hotkeys(), "from A");
            Is(sa, "sharex", SyncState.Conflict, "changed on both PCs");
            Save(sa, "sharex");
            Is(sa, "sharex", SyncState.Same, "choosing this PC settles it");
            B();
            Is(sb, "sharex", SyncState.BackupNewer, "and the other PC is told");

            // A backup from before fingerprints.
            A();
            string old = P(root, "compare-old"), zip = NewEngine(sa).Backup(Plans(NewEngine(sa), "sharex"), old, Quiet).File;
            var m = Engine.ReadManifest(zip);
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Update))
            {
                m.Apps[0].Fingerprint = null;
                z.GetEntry("manifest.json").Delete();
                using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write(Json.Write(m));
            }
            folder = old;
            Is(sa, "sharex", SyncState.NoFingerprint, "old backups ask for a new one");
        }
        finally { Engine.WindowsId = null; }
    }

    static void CleaningUp()
    {
        string folder = P(root, "clean");
        UsePc("clean", "bob");
        Put(F("%DOCUMENTS%", "ShareX", "a.json"), "1");
        Put(F("%APPDATA%", "nomacs", "Image Lounge", "settings.ini"), "n");
        var s = new Settings();
        string Save(params string[] ids) { System.Threading.Thread.Sleep(20); return NewEngine(s).Backup(Plans(NewEngine(s), ids), folder, Quiet).File; }
        try
        {
            Engine.WindowsId = "OTHER";
            string other = Save("sharex");
            Engine.WindowsId = "ME";
            string only = Save("sharex", "nomacs"), old1 = Save("sharex"), old2 = Save("sharex"), keep1 = Save("sharex"), keep2 = Save("sharex");
            File.WriteAllText(P(folder, Engine.FilePrefix + "broken.zip"), "?");
            File.WriteAllText(P(folder, "holiday.zip"), "?");
            var gone = Cleanup.Find(folder, 2).Select(f => f.FullName).OrderBy(f => f).ToList();
            Check(gone.SequenceEqual(new[] { old1, old2 }.OrderBy(f => f)), "old ones go, but not an app's only backup, another PC's or unknown files");
            Check(Cleanup.Find(folder, 0).Count == 0 && Cleanup.Find(folder, 10).Count == 0 && Cleanup.Find(P(root, "nowhere"), 2).Count == 0, "nothing to clean up is fine");
            if (Windows)
            {
                Cleanup.Recycle(new[] { old1, old2 });
                Check(!File.Exists(old1) && !File.Exists(old2) && File.Exists(only) && File.Exists(other), "several files go to the Recycle Bin");
            }

            // Undo, on the same PC.
            string file = F("%DOCUMENTS%", "ShareX", "a.json");
            Check(NewEngine(s).UndoFile == null, "nothing to undo yet");
            Put(file, "before");
            NewEngine(s).Restore(keep2, new[] { "sharex" }, folder, Quiet);
            Check(File.ReadAllText(file) == "1" && NewEngine(s).UndoFile != null, "a restore can be undone");
            string undo = NewEngine(s).UndoFile;
            NewEngine(s).Restore(undo, Engine.ReadManifest(undo).Apps.Select(a => a.Id).ToList(), folder, Quiet);
            Check(File.ReadAllText(file) == "before" && NewEngine(s).UndoFile == null, "and only once");
        }
        finally { Engine.WindowsId = null; }
    }

    static void WhatChanged()
    {
        string folder = P(root, "changed");
        UsePc("changed", "bob");
        string x = F("%DOCUMENTS%", "ShareX");
        Put(P(x, "app.json"), "{\n  \"Theme\": \"Dark\",\n  \"UploadToken\": \"a\",\n  \"Left\": 10\n}");
        Put(P(x, "same.json"), "same");
        Put(P(x, "gone.json"), "gone");
        Put(P(x, "History.db"), "old");
        var e = NewEngine();
        e.Backup(Plans(e, "sharex"), folder, Quiet);
        var b = Engine.LastBackups(folder)["sharex"];
        Check(Engine.Changes(Plans(e, "sharex").Single(), b).Count == 0, "no differences right after a backup");
        Put(P(x, "app.json"), "{\n  \"Theme\": \"Dark\",\n  \"UploadToken\": \"SECRET\",\n  \"Left\": 99\n}");
        Put(P(x, "new.json"), "new");
        Put(P(x, "History.db"), "new");
        File.Delete(P(x, "gone.json"));
        var c = Engine.Changes(Plans(e, "sharex").Single(), b).ToDictionary(i => i.Name.Substring("ShareX\\".Length));
        Check(c.Count == 4 && c["new.json"].Kind == ChangeKind.OnlyHere && c["gone.json"].Kind == ChangeKind.OnlyInBackup && c["History.db"].Kind == ChangeKind.Different, "finds new, removed and different files");
        Check(c["app.json"].Lines.Contains("\"Left\": 99") && c["app.json"].Lines.Count == 2, "shows the lines that changed " + string.Join(" / ", c["app.json"].Lines));
        Check(!c["app.json"].Lines.Any(l => l.Contains("SECRET")), "but never logins");

        string Reg(string body) => "Windows Registry Editor Version 5.00\r\n\r\n" + body;
        var r = Engine.CompareRegistry(
            Reg("[HKEY_CURRENT_USER\\Software\\X]\r\n\"A\"=dword:1\r\n\"Long\"=hex:01,02,\\\r\n  03\r\n\r\n[HKEY_CURRENT_USER\\Software\\X\\Old]\r\n\r\n[HKEY_CURRENT_USER\\Software\\X\\Win]\r\n\"Pos\"=\"1\"\r\n"),
            Reg("[HKEY_CURRENT_USER\\Software\\X]\r\n\"A\"=dword:1\r\n\"Long\"=hex:01,02,\\\r\n  03\r\n\r\n[HKEY_CURRENT_USER\\Software\\X\\Win]\r\n\"Pos\"=\"2\"\r\n"), @"HKEY_CURRENT_USER\Software\X");
        Check(r.Count == 2 && r.Any(i => i.Name == @"Registry: Win" && i.Lines.Single() == "Pos = \"2\"") && r.Any(i => i.Name == "Registry: Old" && i.Kind == ChangeKind.OnlyInBackup), "compares registry exports by value");
    }

    static void ClosingApps()
    {
        var c = new AppCloser();
        Check(c.Close(new[] { "qab-not-a-program" }, 5).Count == 0 && c.ToReopen.Count == 0, "nothing running is nothing to do");
        if (!Windows) return;
        string exe = P(root, "qabping.exe");
        File.Copy(Tools.System32("ping.exe"), exe);
        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true }))
        {
            Check(c.Close(new[] { "qabping" }, 1).Single() == "qabping" && c.ToReopen.Count == 0, "a program without a window doesn't close by itself");
            Check(c.Force(new[] { "qabping" }, 10).Count == 0, "but can be ended");
            Check(string.Equals(Path.GetFileName(c.ToReopen.Single()), "qabping.exe", StringComparison.OrdinalIgnoreCase), "and is remembered for reopening");
        }
    }

    static void ListDetails()
    {
        var s = new Settings();
        FillOldPc(s);
        var e = NewEngine(s);
        string folder = P(root, "details");
        Check(Engine.LastBackups(folder).Count == 0, "no backup folder yet is fine");
        var xn = Plans(e, "xnconvert").Single();
        Check(Engine.Locations(xn).SequenceEqual(new[] { s.InstallDirs["xnconvert"], F("%APPDATA%", "XnConvert") }), "install folder first, then the rest " + string.Join(" | ", Engine.Locations(xn)));
        Check(Engine.Locations(Plans(e, "l13-cursor").Single()).Single() == F("%APPDATA%", "Cursor", "User", "globalStorage"), "a file shows its folder");
        var nested = new Plan { Parts = { new Part { Kind = "file", Source = P(root, "a", "x.ini") }, new Part { Kind = "folder", Source = P(root, "a", "b") }, new Part { Kind = "folder", Source = P(root, "ab") }, new Part { Kind = "file", Source = P(root, "a", "y.ini") } } };
        Check(Engine.Locations(nested).SequenceEqual(new[] { P(root, "a"), P(root, "ab") }), "no repeats or folders inside others");

        var first = e.Backup(Plans(e, "sharex", "xnconvert"), folder, Quiet);
        var second = e.Backup(Plans(e, "sharex"), folder, Quiet);
        File.SetLastWriteTimeUtc(second.File, File.GetLastWriteTimeUtc(first.File).AddSeconds(5));
        File.WriteAllText(P(folder, Engine.FilePrefix + "broken.zip"), "not a zip");
        var last = Engine.LastBackups(folder);
        Check(last.Count == 2 && last["sharex"].File == second.File && last["xnconvert"].File == first.File && last["sharex"].Bytes > 0, "newest backup of each app, broken files skipped");
        File.Delete(second.File);
        Check(Engine.LastBackups(folder)["sharex"].File == first.File, "deleted backups are forgotten");

        var saved = Engine.ReadManifest(first.File).Apps.Single(a => a.Id == "xnconvert");
        UsePc("details-new", "alice");
        saved.InstallDir = P(root, "gone");
        Check(NewEngine().RestoreLocations(saved).SequenceEqual(new[] { F("%APPDATA%", "XnConvert") }), "restore shows this PC's folders");
    }

    static void FolderGuess()
    {
        string apps = P(root, "guess", "Apps"), pf = P(root, "guess", "Program Files");
        foreach (var d in new[] { P(apps, "Fan Control"), P(apps, "Fan Control Old"), P(apps, "WinaeroTweaker_1.6"), P(pf, "XnConvert") }) Directory.CreateDirectory(d);
        string By(string name, string exe) => Path.GetFileName(Locator.ByName(new[] { apps, pf }, name, exe) ?? "none");
        Check(By("Fan Control", "FanControl.exe") == "Fan Control" && By("Winaero Tweaker", "WinaeroTweaker.exe") == "WinaeroTweaker_1.6" && By("XnConvert", "xnconvert.exe") == "XnConvert", "finds folders by app name");
        Check(By("MSI Afterburner", "MSIAfterburner.exe") == "none", "doesn't guess a different app");
        Check(Locator.Guess("Nothing Like It", "nothinglikeit.exe", P(apps, "Fan Control")) == P(apps, "Fan Control"), "starts where the app was before");
        Check(Locator.Guess("Nothing Like It", "nothinglikeit.exe", P(apps, "Gone")) == apps, "or next to where it was");
    }

    static void MoreApps()
    {
        UsePc("mold", "bob");
        Put(F("%APPDATA%", "nomacs", "Image Lounge", "settings.ini"), "n");
        Put(F("%LOCALAPPDATA%", "FlyPhotos", "usersettings.json"), "f");
        Put(F("%LOCALAPPDATA%", "FlyPhotos", "FlyPhotosCache_sqlite_2.db"), "CACHE");
        Put(F("%PROGRAMDATA%", "Windhawk", "ModsSource", "mod.wh.cpp"), "src");
        Put(F("%PROGRAMDATA%", "Windhawk", "Engine", "Mods", "64", "mod_1.dll"), "dll");
        Put(F("%PROGRAMDATA%", "Windhawk", "Engine", "Symbols", "big.pdb"), "CACHE");
        Put(F("%APPDATA%", "qBittorrent", "qBittorrent.ini"), "q");
        Put(F("%LOCALAPPDATA%", "qBittorrent", "BT_backup", "a.fastresume"), "t");
        Put(F("%LOCALAPPDATA%", "qBittorrent", "GeoDB", "x.mmdb"), "CACHE");
        Put(F("%APPDATA%", "PotPlayerMini64", "Playlist", "p.dpl"), "p");
        Put(F("%APPDATA%", "PotPlayerMini64", "WebView2", "x"), "CACHE");
        Put(F("%APPDATA%", "IDM", "Scheduler", "s"), "i");
        Put(F("%APPDATA%", "IDM", "DwnlData", "bob", "part"), "CACHE");
        Put(F("%APPDATA%", "OpenRGB", "OpenRGB.json"), "o");
        Put(F("%APPDATA%", "OpenRGB", "logs", "l"), "CACHE");
        string[] files = { "nomacs", "flyphotos", "windhawk", "qbittorrent", "potplayer", "idm", "openrgb" };
        var e = NewEngine();
        var plans = Plans(e, files);
        foreach (var p in plans) p.Parts.RemoveAll(x => x.Kind == "registry"); // don't read this PC's real settings
        var b = e.Backup(plans, P(root, "more"), Quiet);
        Check(b.Apps.Count == 7 && b.Apps.All(a => a.Outcome == Outcome.Done), "all seven are saved " + string.Join("; ", b.Apps.SelectMany(a => a.Problems)));
        using (var z = ZipFile.OpenRead(b.File))
            Check(!z.Entries.Any(x => { using (var r = new StreamReader(x.Open())) return r.ReadToEnd() == "CACHE"; }), "caches and partial downloads are left out");

        UsePc("mnew", "alice");
        var res = NewEngine().Restore(b.File, files.Where(f => f != "windhawk").ToList(), P(root, "safety"), Quiet);
        Check(res.Apps.All(a => a.Outcome == Outcome.Done) && File.ReadAllText(F("%LOCALAPPDATA%", "qBittorrent", "BT_backup", "a.fastresume")) == "t"
              && File.Exists(F("%LOCALAPPDATA%", "FlyPhotos", "usersettings.json")), "they restore for another user " + string.Join("; ", res.Apps.SelectMany(a => a.Problems)));
        if (Windows && Admin.IsAdmin)
        {
            res = NewEngine().Restore(b.File, new[] { "windhawk" }, P(root, "safety"), Quiet);
            Check(res.Apps[0].Outcome == Outcome.Done && File.ReadAllText(F("%PROGRAMDATA%", "Windhawk", "Engine", "Mods", "64", "mod_1.dll")) == "dll", "ProgramData is restored by the administrator step");
        }
    }

    static string OpenSshKey(string cipher, string type = "ssh-ed25519")
    {
        byte[] Str(string s) => new byte[] { 0, 0, 0, (byte)s.Length }.Concat(Encoding.ASCII.GetBytes(s)).ToArray();
        var data = Encoding.ASCII.GetBytes("openssh-key-v1\0").Concat(Str(cipher)).Concat(Str(cipher == "none" ? "none" : "bcrypt")).Concat(Str(type)).ToArray();
        return "-----BEGIN OPENSSH PRIVATE KEY-----\n" + Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks) + "\n-----END OPENSSH PRIVATE KEY-----\n";
    }

    static void MediaAndKeys()
    {
        Check(SshKeys.IsUnprotected(OpenSshKey("none")) && !SshKeys.IsUnprotected(OpenSshKey("aes256-ctr")), "knows if an OpenSSH key has a passphrase");
        Check(!SshKeys.IsUnprotected(OpenSshKey("none", "sk-ssh-ed25519@openssh.com")), "hardware keys are fine");
        Check(SshKeys.IsUnprotected("-----BEGIN RSA PRIVATE KEY-----\nMII\n") && !SshKeys.IsUnprotected("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n")
              && !SshKeys.IsUnprotected("-----BEGIN ENCRYPTED PRIVATE KEY-----\nMII\n"), "and older formats");
        Check(SshKeys.IsUnprotected("PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: none\r\n") && !SshKeys.IsUnprotected("PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: aes256-cbc\r\n"), "and PuTTY's");
        Check(!SshKeys.IsUnprotected("ssh-ed25519 AAAA me@pc") && !SshKeys.IsUnprotected(""), "public keys aren't private");

        UsePc("kold", "bob");
        string tmm = P(root, "kold", "Apps", "TMM"), every = P(root, "kold", "Apps", "Everything");
        Put(F("%APPDATA%", "MediaMonkey5", "MM5.DB"), "library");
        Put(F("%APPDATA%", "MediaMonkey5", "MediaMonkey.ini"), "ini");
        Put(F("%APPDATA%", "MediaMonkey5", "Thumbs", "62", "t.jpg"), "CACHE");
        Put(F("%APPDATA%", "MediaMonkey5", "MM_20261213211617.zip"), "CACHE");
        Put(P(tmm, "data", "movies.db"), "movies");
        Put(P(tmm, "cache", "image", "a.jpg"), "CACHE");
        Put(P(every, "Everything.ini"), "e");
        Put(P(every, "Run History.csv"), "r");
        foreach (var f in new[] { "Everything.backup.ini", "Run History.backup.csv", "Everything.db", "Session.json" }) Put(P(every, f), "CACHE");
        Put(F("%LOCALAPPDATA%", "UniGetUI", "Configuration", "IgnoredPackageUpdates.json"), "u");
        Put(F("%LOCALAPPDATA%", "UniGetUI", "Configuration", "TelemetryClientToken"), "CACHE");
        Put(F("%LOCALAPPDATA%", "UniGetUI", "CachedMetadata", "x"), "CACHE");
        string ssh = F("%USERPROFILE%", ".ssh");
        Put(P(ssh, "id_open"), OpenSshKey("none"));
        Put(P(ssh, "id_safe"), OpenSshKey("aes256-ctr"));
        Put(P(ssh, "id_open.pub"), "ssh-ed25519 AAAA");
        Put(F("%USERPROFILE%", ".gitconfig"), "[core]\n\texcludesfile = " + @"C:\Users\bob\.gitignore_global" + "\n");
        Put(F("%USERPROFILE%", ".gitignore_global"), "g");
        Put(F("%USERPROFILE%", ".git-credentials"), "CACHE");
        Put(F("%USERPROFILE%", ".config", "git", "credentials"), "CACHE");

        string[] ids = { "mediamonkey", "tinymediamanager", "everything", "unigetui", "ssh", "git" };
        var s = new Settings { InstallDirs = { ["tinymediamanager"] = tmm, ["everything"] = every } };
        var e = NewEngine(s);
        var plans = Plans(e, ids);
        Check(plans.Single(p => p.App.id == "ssh").OpenKeys.SequenceEqual(new[] { "id_open" }), "names the key without a passphrase");
        Check(plans.Where(p => p.App.id != "ssh").All(p => p.OpenKeys.Count == 0), "and nothing else");
        var b = e.Backup(plans, P(root, "keys"), Quiet);
        Check(b.Apps.Count == 6 && b.Apps.All(a => a.Outcome == Outcome.Done), "all six are saved " + string.Join("; ", b.Apps.SelectMany(a => a.Problems)));
        using (var z = ZipFile.OpenRead(b.File))
            Check(!z.Entries.Any(x => { using (var r = new StreamReader(x.Open())) return r.ReadToEnd() == "CACHE"; }), "without caches, old copies and sign-ins");

        var info = Engine.LastBackups(P(root, "keys"));
        Put(P(ssh, "id_open"), OpenSshKey("none", "ssh-rsa"));
        Put(F("%USERPROFILE%", ".gitconfig"), "[url \"https://bob:hunter2@example.com/\"]\n");
        var lines = Engine.Changes(Plans(e, "ssh").Single(), info["ssh"]).Concat(Engine.Changes(Plans(e, "git").Single(), info["git"])).SelectMany(c => c.Lines).ToList();
        Check(lines.Count == 2 && lines[0] == "A private key (hidden)" && !lines[1].Contains("hunter2"), "differences never show a key or login " + string.Join(" / ", lines));

        UsePc("knew", "alice");
        string tmm2 = P(root, "knew", "Tools", "TMM"), every2 = P(root, "knew", "Tools", "Everything");
        Directory.CreateDirectory(tmm2); Directory.CreateDirectory(every2);
        var res = NewEngine(new Settings { InstallDirs = { ["tinymediamanager"] = tmm2, ["everything"] = every2 } }).Restore(b.File, ids, P(root, "safety"), Quiet);
        Check(res.Apps.Count == 6 && res.Apps.All(a => a.Outcome == Outcome.Done), "they restore on another PC " + string.Join("; ", res.Apps.SelectMany(a => a.Problems)));
        Check(File.ReadAllText(P(tmm2, "data", "movies.db")) == "movies" && File.ReadAllText(P(every2, "Run History.csv")) == "r"
              && File.ReadAllText(F("%USERPROFILE%", ".ssh", "id_open")) == OpenSshKey("none") && File.Exists(F("%USERPROFILE%", ".gitignore_global")), "to the right places, keys unchanged");
        Check(PathFixer.IsText(F("%USERPROFILE%", ".gitconfig")) && PathFixer.IsText(".gitconfig-work"), "paths in .gitconfig are adjusted");
    }

    static void Scheduling()
    {
        var s = new ScheduleSettings();
        var wed = new DateTime(2026, 12, 23, 21, 0, 0);
        Check(ScheduledTask.NextRun(s, wed) == new DateTime(2026, 12, 24, 20, 0, 0) && ScheduledTask.NextRun(s, wed.AddHours(-2)) == new DateTime(2026, 12, 23, 20, 0, 0), "every day: today or tomorrow");
        s.Day = (int)DayOfWeek.Monday;
        Check(ScheduledTask.NextRun(s, wed) == new DateTime(2026, 12, 28, 20, 0, 0), "every Monday");
        string xml = ScheduledTask.Xml(s, @"D:\Apps\Q & A\QuickAppBackup.exe", "S-1-5-21-1", wed);
        Check(xml.Contains("<Monday />") && xml.Contains("<StartBoundary>2026-12-28T20:00:00</StartBoundary>") && xml.Contains("<StartWhenAvailable>true</StartWhenAvailable>")
              && xml.Contains(@"<Command>D:\Apps\Q &amp; A\QuickAppBackup.exe</Command>") && xml.Contains("<Arguments>--scheduled</Arguments>")
              && xml.Contains("<LogonType>InteractiveToken</LogonType>") && xml.Contains("<RunLevel>LeastPrivilege</RunLevel>"), "task: as the user, catches up, starts the exe");
        Check(Json.Read<Settings>("{}").Schedule.OnlyChanged && Json.Read<Settings>("{}").Schedule.Hour == 20, "old settings files get the defaults");

        UsePc("sched", "bob");
        Engine.WindowsId = "ME";
        try
        {
            string sharex = F("%DOCUMENTS%", "ShareX", "a.json"), nomacs = F("%APPDATA%", "nomacs", "Image Lounge", "settings.ini");
            Put(sharex, "1");
            Put(nomacs, "n");
            string folder = P(root, "scheduled");
            var set = new Settings { BackupFolder = folder };
            var e = NewEngine(set);
            set.Schedule.Unticked = e.AllApps().Select(a => a.id).Where(id => id != "sharex" && id != "nomacs" && id != "firewall").ToList();
            var r = e.RunScheduled(Quiet);
            Check(r.Result == ScheduleRun.Done && Engine.ReadManifest(r.File).Apps.Count == 2, "saves the ticked apps, never the firewall " + r.Summary + string.Join("; ", r.Problems));
            r = e.RunScheduled(Quiet);
            Check(r.Result == ScheduleRun.Nothing && r.File == null, "no new file when nothing changed: " + r.Summary);
            Put(nomacs, "m");
            r = e.RunScheduled(Quiet);
            Check(r.Result == ScheduleRun.Done && Engine.ReadManifest(r.File).Apps.Single().Id == "nomacs", "only what changed");
            set.Schedule.OnlyChanged = false;
            r = e.RunScheduled(Quiet);
            Check(Engine.ReadManifest(r.File).Apps.Count == 2, "or everything, if wanted");

            Engine.WindowsId = "OTHER";
            Put(sharex, "2");
            e.Backup(Plans(e, "sharex"), folder, Quiet);
            Engine.WindowsId = "ME";
            Put(sharex, "1");
            set.Schedule.OnlyChanged = true;
            r = e.RunScheduled(Quiet);
            Check(r.Result == ScheduleRun.Warning && r.File == null && r.Problems.Single().StartsWith("ShareX: skipped"), "doesn't bury a newer backup from another PC " + string.Join("; ", r.Problems));

            var gone = NewEngine(new Settings { BackupFolder = P(root, "unplugged", "Backups"), Schedule = set.Schedule }).RunScheduled(Quiet);
            Check(gone.Result == ScheduleRun.Failed && gone.Summary.Contains("isn't there"), "a missing drive fails clearly");
            Check(Json.Read<List<ScheduleRun>>(Json.Write(new List<ScheduleRun> { r })).Single().Problems.Count == 1, "runs are kept as JSON");
        }
        finally { Engine.WindowsId = null; }
    }

    static void TwoPcs()
    {
        string folder = P(root, "drive");
        string Hotkeys() => F("%DOCUMENTS%", "ShareX", "HotkeysConfig.json");
        string Fans() => F("%APPDATA%", "OpenRGB", "OpenRGB.json");
        void Main() { UsePc("pcMain", "bob"); Engine.PcName = "ROG-PC"; Engine.WindowsId = "MAIN"; }
        void Deck() { UsePc("pcDeck", "bob"); Engine.PcName = "WindowsDeck"; Engine.WindowsId = "DECK"; }
        try
        {
            Main();
            Put(Hotkeys(), "main"); Put(Fans(), "main rgb");
            var e = NewEngine();
            e.Backup(Plans(e, "sharex", "openrgb"), folder, Quiet);
            Deck();
            Put(Hotkeys(), "deck"); Put(Fans(), "deck rgb");
            e = NewEngine();
            e.Backup(Plans(e, "sharex", "openrgb"), folder, Quiet);

            Main();
            e = NewEngine();
            var plan = Plans(e, "sharex").Single();
            var own = Engine.LastBackups(folder, pc: Engine.PcName);
            var mine = Engine.LastBackups(folder, true);
            Check(own["sharex"].Machine == "ROG-PC" && e.Compare(plan, own["sharex"], mine["sharex"]) == SyncState.Same,
                  "a newer backup from the other PC doesn't make this one look out of date");
            var deck = Engine.LastBackups(folder, pc: "WindowsDeck");
            Check(deck["sharex"].Machine == "WindowsDeck" && !deck["sharex"].ThisPc && e.Compare(plan, deck["sharex"], mine["sharex"]) == SyncState.BackupNewer,
                  "but restoring from it is still offered on purpose");
            Check(Engine.LastBackups(folder)["sharex"].Machine == "WindowsDeck", "and 'any PC' still means the newest");
            var pcs = Engine.Pcs(folder);
            Check(pcs.Count == 2 && pcs[0].Name == "ROG-PC" && pcs[0].This && !pcs[1].This, "lists this PC first");
            Check(e.AllApps().Single(a => a.id == "openrgb").pcSpecific != null && e.AllApps().Single(a => a.id == "syncthing").pcSpecific != null
                  && e.AllApps().Single(a => a.id == "sharex").pcSpecific == null, "knows which settings belong to one PC");

            Put(Hotkeys(), "main 2");
            var s = new Settings { BackupFolder = folder };
            s.Schedule.Unticked = e.AllApps().Select(a => a.id).Where(id => id != "sharex").ToList();
            var r = NewEngine(s).RunScheduled(Quiet);
            Check(r.Result == ScheduleRun.Done && r.Problems.Count == 0, "scheduled backups aren't held up by the other PC " + string.Join("; ", r.Problems));

            // Windows reinstalled: same name, new installation, default settings.
            Engine.WindowsId = "MAIN2";
            Put(Hotkeys(), "defaults");
            e = NewEngine();
            own = Engine.LastBackups(folder, pc: Engine.PcName);
            Check(own["sharex"].ThisPc && !own["sharex"].Mine && e.Compare(Plans(e, "sharex").Single(), own["sharex"], null) == SyncState.BackupNewer,
                  "after a clean install it still suggests this PC's own backup");
            Check(Engine.Pcs(folder)[0].Name == "ROG-PC", "and it's still this PC");
        }
        finally { Engine.WindowsId = null; Engine.PcName = null; }
    }

    static void RegistryAndCustom()
    {
        UsePc("old", "bob");
        Put(F("%APPDATA%", "MyApp", "conf.ini"), "x=1");
        Put(F("%APPDATA%", "MyApp", "cache", "c.bin"), "c");
        var def = new AppDef
        {
            id = "custom-1", name = "My App", custom = true, processes = new List<string>(),
            items = new List<ItemDef> { new ItemDef { kind = "folder", path = @"%APPDATA%\MyApp", exclude = new List<string> { "cache" } } },
        };
        const string key = @"Software\QuickAppBackupTests";
        if (Windows)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(key)) k.SetValue("v", "before");
            def.items.Add(new ItemDef { kind = "registry", path = @"HKEY_CURRENT_USER\" + key });
        }
        try
        {
            var s = Json.Read<Settings>(Json.Write(new Settings { CustomApps = { def } }));
            var e = NewEngine(s);
            var b = e.Backup(Plans(e, "custom-1"), P(root, "custom"), Quiet);
            Check(b.Apps.Single().Outcome == Outcome.Done, "custom app saved " + string.Join("; ", b.Apps[0].Problems));
            if (Windows) using (var k = Registry.CurrentUser.CreateSubKey(key)) k.SetValue("v", "after");

            UsePc("new", "alice");
            var r = NewEngine().Restore(b.File, new[] { "custom-1" }, P(root, "safety"), Quiet);
            Check(r.Apps[0].Outcome == Outcome.Done && File.ReadAllText(F("%APPDATA%", "MyApp", "conf.ini")) == "x=1", "custom app restores without being in the list");
            Check(!Directory.Exists(F("%APPDATA%", "MyApp", "cache")), "its exclusions work");
            Check(Engine.ReadManifest(b.File).Apps[0].Custom?.items[0].path == @"%APPDATA%\MyApp", "its definition travels in the backup");
            if (Windows) using (var k = Registry.CurrentUser.OpenSubKey(key)) Check((string)k.GetValue("v") == "before", "registry restored");
        }
        finally { if (Windows) Registry.CurrentUser.DeleteSubKeyTree(key, false); }
    }
}
