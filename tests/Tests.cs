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
            ["%USERPROFILE%"] = u, ["%PROGRAMFILES(X86)%"] = P(root, pc, "PF86"), ["%PROGRAMFILES%"] = P(root, pc, "PF"),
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
            foreach (var t in new Action[] { AppList, JsonFormat, PathRewriting, RoundTrip, SafetyNet, DamagedBackups, RegistryAndCustom })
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
