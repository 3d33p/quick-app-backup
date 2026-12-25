using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace QuickAppBackup.Core
{
    /// <summary>What would be saved for an app on this PC right now.</summary>
    public sealed class Plan
    {
        public AppDef App;
        public string InstallDir;
        public List<Part> Parts = new List<Part>();
        public long Bytes;
        /// <summary>Help text of an export the user still has to make by hand, or null.</summary>
        public string NeedsExport;
        /// <summary>When the export file that would be used was made.</summary>
        public DateTime? ExportDate;
        /// <summary>Private keys that anyone with the backup could use.</summary>
        public List<string> OpenKeys = new List<string>();
        public bool Found => Parts.Count > 0;
    }

    public enum Outcome { Done, Partly, Failed }

    /// <summary>The newest backup that has an app in it.</summary>
    public sealed class BackupInfo
    {
        public string File, Machine;
        public DateTime Created, TimeUtc;
        public long Bytes;
        /// <summary>Identifies the backup, wherever its file is.</summary>
        public string Key;
        public string Fingerprint;
        /// <summary>Made on this Windows installation.</summary>
        public bool Mine;
        public BackedUpApp App;
        /// <summary>Made on this PC, now or before Windows was reinstalled. Goes by the PC's name.</summary>
        public bool ThisPc => Mine || Engine.SamePc(Machine);
    }

    /// <summary>A PC that saves backups to the folder.</summary>
    public sealed class PcInfo
    {
        public string Name;
        public DateTime LastUtc;
        public bool This;
    }

    public sealed class OpenPage { public string Title, Exe, Args; }

    public sealed class AppResult
    {
        public string Id, Name;
        public bool DidSomething;
        /// <summary>A page that helps to finish, if there is one.</summary>
        public OpenPage Open;
        public List<string> Problems = new List<string>();
        public List<string> Notes = new List<string>();
        public Outcome Outcome => Problems.Count == 0 ? Outcome.Done : DidSomething ? Outcome.Partly : Outcome.Failed;
    }

    public sealed class RunResult
    {
        public string File;
        public string SafetyFile;
        public List<AppResult> Apps = new List<AppResult>();
    }

    public sealed partial class Engine
    {
        public const string FilePrefix = "AppBackup_";
        public const string SafetyPrefix = "BeforeRestore_";
        public const string FirewallPrefix = "FirewallBeforeRestore_";
        const string ManifestName = "manifest.json";

        readonly Settings settings;
        public Engine(Settings settings) { this.settings = settings; }

        // ------------------------------------------------------------------ app list

        public static List<AppDef> BuiltIn()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("QuickAppBackup.apps.json"))
            using (var r = new StreamReader(s, Encoding.UTF8))
                return Json.Read<List<AppDef>>(r.ReadToEnd());
        }

        public List<AppDef> AllApps() => BuiltIn().Concat(BrowserProfiles.Find()).Concat(FirefoxProfile.Find()).Concat(settings.CustomApps).ToList();

        // ------------------------------------------------------------------ planning

        public string InstallDirFor(string id, string exe, IEnumerable<string> wanted)
        {
            if (settings.InstallDirs.TryGetValue(id, out var picked) && Directory.Exists(picked)) return picked;
            if (string.IsNullOrEmpty(exe)) return null;
            var all = Locator.Find(exe);
            // With several copies installed, use the one that actually has the data.
            return all.FirstOrDefault(d => wanted.Any(w => Directory.Exists(Folders.Expand(w, d)) || File.Exists(Folders.Expand(w, d))))
                   ?? all.FirstOrDefault();
        }

        static IEnumerable<string> InInstall(IEnumerable<string> paths) =>
            paths.Where(p => p != null && p.StartsWith(Folders.Install, StringComparison.OrdinalIgnoreCase)).ToList();

        public Plan MakePlan(AppDef app)
        {
            var plan = new Plan { App = app };
            plan.InstallDir = InstallDirFor(app.id, app.exe, InInstall(app.items.Select(i => i.path)));
            foreach (var item in app.items) PlanItem(plan, item);
            foreach (var p in plan.Parts) Measure(p);
            plan.Parts.RemoveAll(p => p.Kind == "folder" && p.Files == 0);
            plan.Bytes = plan.Parts.Sum(p => p.Bytes);
            return plan;
        }

        void PlanItem(Plan plan, ItemDef item)
        {
            string path = Folders.Expand(item.path, plan.InstallDir);
            switch (item.kind)
            {
                case "folder":
                    foreach (var dir in MatchDirs(path))
                        plan.Parts.Add(new Part
                        {
                            Kind = "folder", Source = dir, Target = Folders.Tokenize(dir, plan.InstallDir),
                            Exclude = item.exclude, Replace = item.replace,
                        });
                    if (item.keys && Directory.Exists(path)) plan.OpenKeys.AddRange(SshKeys.Unprotected(path, item.exclude));
                    break;

                case "file":
                    foreach (var f in MatchFiles(path, item.exclude))
                        plan.Parts.Add(new Part { Kind = "file", Source = f, Target = Folders.Tokenize(f, plan.InstallDir) });
                    break;

                case "registry":
                    if (RegistryKeyExists(item.path)) plan.Parts.Add(new Part { Kind = "registry", Target = item.path });
                    break;

                case "firewall":
                    plan.Parts.Add(new Part { Kind = "firewall" });
                    break;

                case "extensions":
                    if (path != null && File.Exists(path) && ReadExtensions(path).Count > 0)
                        plan.Parts.Add(new Part { Kind = "extensions", Source = path, Target = item.path, Cli = item.cli });
                    break;

                case "vscode-state":
                    try
                    {
                        if (path != null && StateDb.Read(path, item.key) != null)
                            plan.Parts.Add(new Part { Kind = "vscode-state", Source = path, Target = item.path, Key = item.key });
                    }
                    catch (IOException) { /* locked or not a state file: nothing to save */ }
                    break;

                case "browser-extension":
                    foreach (var dir in BrowserExtensionDirs(item.ids))
                        plan.Parts.Add(new Part { Kind = "folder", Source = dir, Target = Folders.Tokenize(dir, null), Replace = true });
                    break;

                case BrowserProfiles.Kind:
                    if (BrowserProfiles.Exists(path))
                        plan.Parts.Add(new Part { Kind = item.kind, Source = path, Target = item.path, Key = item.key });
                    break;

                case FirefoxProfile.Kind:
                    if (FirefoxProfile.Exists(path)) plan.Parts.Add(new Part { Kind = item.kind, Source = path, Target = item.path });
                    break;

                case "export":
                    var file = FindExport(plan, item);
                    if (file != null)
                    {
                        plan.ExportDate = File.GetLastWriteTime(file);
                        plan.Parts.Add(new Part { Kind = "export", Source = file, Target = Path.GetFileName(file), Help = item.help, Optional = item.optional });
                    }
                    else if (!item.optional) plan.NeedsExport = item.help;
                    break;
            }
        }

        /// <summary>A wildcard is allowed in the last folder name.</summary>
        static IEnumerable<string> MatchDirs(string path)
        {
            if (path == null) return new string[0];
            string name = Path.GetFileName(path);
            if (name.IndexOfAny(new[] { '*', '?' }) < 0) return Directory.Exists(path) ? new[] { path } : new string[0];
            string parent = Path.GetDirectoryName(path);
            return Directory.Exists(parent)
                ? Directory.GetDirectories(parent).Where(d => Folders.Wild(Path.GetFileName(d), name)).ToArray()
                : new string[0];
        }

        /// <summary>The same for file names.</summary>
        static IEnumerable<string> MatchFiles(string path, List<string> exclude)
        {
            if (path == null) return new string[0];
            string name = Path.GetFileName(path), parent = Path.GetDirectoryName(path);
            if (name.IndexOfAny(new[] { '*', '?' }) < 0) return File.Exists(path) ? new[] { path } : new string[0];
            return Directory.Exists(parent)
                ? Directory.GetFiles(parent).Where(f => Folders.Wild(Path.GetFileName(f), name) && !Folders.Excluded(Path.GetFileName(f), exclude))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray()
                : new string[0];
        }

        /// <summary>Profile folder -> process name.</summary>
        static readonly Dictionary<string, string> Browsers = new Dictionary<string, string>
        {
            [@"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\User Data"] = "brave",
            [@"%LOCALAPPDATA%\BraveSoftware\Brave-Origin\User Data"] = "brave",
            [@"%LOCALAPPDATA%\Google\Chrome\User Data"] = "chrome",
            [@"%LOCALAPPDATA%\Microsoft\Edge\User Data"] = "msedge",
            [@"%LOCALAPPDATA%\Vivaldi\User Data"] = "vivaldi",
        };

        static string BrowserProcess(string target) =>
            Browsers.Where(b => target != null && target.StartsWith(b.Key + "\\", StringComparison.OrdinalIgnoreCase))
                    .Select(b => b.Value).FirstOrDefault();

        static IEnumerable<string> BrowserExtensionDirs(List<string> ids)
        {
            foreach (var b in Browsers.Keys.Select(b => Folders.Expand(b, null)).Where(Directory.Exists))
                foreach (var profile in Directory.GetDirectories(b)
                             .Where(d => Path.GetFileName(d) == "Default" || Path.GetFileName(d).StartsWith("Profile ")))
                    foreach (var store in new[] { "Local Extension Settings", "Sync Extension Settings" })
                        foreach (var id in ids)
                        {
                            string dir = Path.Combine(profile, store, id);
                            if (Directory.Exists(dir)) yield return dir;
                        }
        }

        string FindExport(Plan plan, ItemDef item)
        {
            if (settings.ExportFiles.TryGetValue(plan.App.id, out var picked) && File.Exists(picked)) return picked;
            return item.folders.Select(f => Folders.Expand(f, plan.InstallDir)).Where(d => d != null && Directory.Exists(d))
                .SelectMany(d => item.patterns.SelectMany(p => { try { return Directory.GetFiles(d, p); } catch { return new string[0]; } }))
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }

        static void Measure(Part p)
        {
            if (p.Kind == "folder")
            {
                p.Files = 0; p.Bytes = 0;
                foreach (var f in Walk(p.Source, p.Exclude))
                {
                    p.Files++;
                    try { p.Bytes += new FileInfo(Tools.Long(Path.Combine(p.Source, f))).Length; } catch { }
                }
            }
            else if (p.Kind == BrowserProfiles.Kind) { p.Files = 1; p.Bytes = BrowserProfiles.Size(p.Source); }
            else if (p.Kind == FirefoxProfile.Kind) { p.Files = 1; p.Bytes = FirefoxProfile.Size(p.Source); }
            else
            {
                p.Files = 1;
                if (p.Source != null && p.Kind != "vscode-state") p.Bytes = new FileInfo(p.Source).Length;
            }
        }

        /// <summary>Relative paths of all files. Skips links, excluded names and LevelDB's LOCK files.</summary>
        public static IEnumerable<string> Walk(string root, List<string> exclude)
        {
            root = Tools.Long(root);
            var todo = new Stack<string>();
            todo.Push("");
            while (todo.Count > 0)
            {
                string rel = todo.Pop();
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(Path.Combine(root, rel)).GetFileSystemInfos(); } catch { continue; }
                foreach (var e in entries.OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    string r = rel.Length == 0 ? e.Name : Path.Combine(rel, e.Name);
                    if (Folders.Excluded(r, exclude) || (e.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (e is DirectoryInfo) todo.Push(r);
                    else if (e.Name != "LOCK") yield return r;
                }
            }
        }

        // ------------------------------------------------------------------ details for the list

        /// <summary>Folders and registry keys an app's settings are in, starting with where it's installed. Folders inside another one are left out.</summary>
        public static List<string> Locations(Plan plan) =>
            Locations(plan.Parts.Select(p => new KeyValuePair<Part, string>(p, p.Source ?? p.Target)), plan.InstallDir);

        /// <summary>Where a saved app would go on this PC. A part is missing if its app isn't installed yet.</summary>
        public List<string> RestoreLocations(BackedUpApp app)
        {
            string install = InstallDirForRestore(app);
            return Locations(app.Parts.Where(p => p.Kind != "export").Select(p => new KeyValuePair<Part, string>(p,
                p.Kind == BrowserProfiles.Kind ? BrowserProfiles.TargetDir(p) :
                p.Kind == "registry" ? p.Target : Folders.Expand(p.Target, install))), install);
        }

        static List<string> Locations(IEnumerable<KeyValuePair<Part, string>> parts, string install)
        {
            var dirs = new List<string>();
            if (!string.IsNullOrEmpty(install)) dirs.Add(install);
            foreach (var kv in parts)
            {
                var p = kv.Key;
                if (string.IsNullOrEmpty(kv.Value) || p.Optional) continue;
                bool file = p.Kind == "file" || p.Kind == "export" || p.Kind == "extensions" || p.Kind == "vscode-state";
                dirs.Add(file ? Path.GetDirectoryName(kv.Value) : kv.Value);
            }
            return dirs.Where((d, i) => !dirs.Where((o, n) => n != i && Folders.Inside(d, o) && (o.Length < d.Length || n < i)).Any()).ToList();
        }

        static readonly Dictionary<string, Manifest> manifests = new Dictionary<string, Manifest>(StringComparer.OrdinalIgnoreCase);

        static string pcName;

        /// <summary>This PC's name. It usually stays the same after a clean install, unlike WindowsId.</summary>
        public static string PcName
        {
            get => pcName ?? Environment.MachineName;
            set { pcName = value; } // for the tests
        }

        public static bool SamePc(string machine) => string.Equals(machine, PcName, StringComparison.OrdinalIgnoreCase);

        /// <summary>App id -> its newest backup in a folder. Files that can't be read are skipped.</summary>
        /// <param name="mineOnly">Only backups made on this Windows installation.</param>
        /// <param name="pc">Only backups made on this PC, by name. Null for any PC.</param>
        public static Dictionary<string, BackupInfo> LastBackups(string folder, bool mineOnly = false, string pc = null)
        {
            bool Wanted(BackupInfo b) => (b.Mine || !mineOnly) &&
                (pc == null || (SamePc(pc) ? b.ThisPc : !b.Mine && string.Equals(b.Machine, pc, StringComparison.OrdinalIgnoreCase)));
            var last = new Dictionary<string, BackupInfo>();
            foreach (var f in ReadFolder(folder, FilePrefix))
                foreach (var b in Infos(f.Value, f.Key.FullName))
                    if (Wanted(b) && (!last.TryGetValue(b.App.Id, out var seen) || b.TimeUtc > seen.TimeUtc)) last[b.App.Id] = b;
            return last;
        }

        /// <summary>The PCs that saved backups to a folder: this one first, then the most recent.</summary>
        public static List<PcInfo> Pcs(string folder) =>
            ReadFolder(folder, FilePrefix)
                .Select(f => new { utc = TimeOf(f.Value, f.Key.FullName), m = f.Value })
                .GroupBy(x => IsMine(x.m, x.utc) ? PcName : x.m.Machine ?? "Unknown PC", StringComparer.OrdinalIgnoreCase)
                .Select(g => new PcInfo { Name = g.Key, LastUtc = g.Max(x => x.utc), This = SamePc(g.Key) })
                .OrderByDescending(p => p.This).ThenByDescending(p => p.LastUtc).ToList();

        /// <summary>All backups in a folder that can be read. Only opens files that are new or changed since the last time.</summary>
        public static List<KeyValuePair<FileInfo, Manifest>> ReadFolder(string folder, string prefix)
        {
            var list = new List<KeyValuePair<FileInfo, Manifest>>();
            FileInfo[] files;
            try { files = new DirectoryInfo(folder).GetFiles(prefix + "*.zip"); } catch { return list; }
            foreach (var f in files)
            {
                Manifest m;
                string key = f.FullName + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks;
                lock (manifests)
                    if (!manifests.TryGetValue(key, out m))
                    {
                        try { m = ReadManifest(f.FullName); } catch { m = null; }
                        manifests[key] = m;
                    }
                if (m != null) list.Add(new KeyValuePair<FileInfo, Manifest>(f, m));
            }
            return list;
        }

        /// <summary>When a backup was made.</summary>
        public static DateTime TimeOf(Manifest m, string file)
        {
            var utc = Utc(m.CreatedUtc);
            return utc != DateTime.MinValue ? utc : LocalTimeOf(m, file).ToUniversalTime();
        }

        static DateTime LocalTimeOf(Manifest m, string file) =>
            DateTime.TryParseExact(m.Created, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : File.GetLastWriteTime(file);

        /// <summary>Every app in one backup.</summary>
        public static List<BackupInfo> Infos(Manifest m, string file)
        {
            DateTime made = LocalTimeOf(m, file), utc = TimeOf(m, file);
            bool mine = IsMine(m, utc);
            return m.Apps.Select(a => new BackupInfo
            {
                File = file, Machine = m.Machine, Created = made, TimeUtc = utc, Bytes = a.Bytes, Key = KeyOf(m), Fingerprint = a.Fingerprint, Mine = mine, App = a,
            }).ToList();
        }

        static string KeyOf(Manifest m) => m.Machine + "|" + (m.CreatedUtc ?? m.Created);

        // ------------------------------------------------------------------ what's in the way

        /// <summary>Names of programs that should be closed first.</summary>
        public static List<string> Running(IEnumerable<string> processes) =>
            (processes ?? new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).Where(AppCloser.IsRunning).ToList();

        /// <summary>Chromium databases hold a LOCK file open while their program runs; a copy taken then can be broken.</summary>
        public static bool DatabaseInUse(string dir)
        {
            dir = Tools.Long(dir);
            if (dir == null || !Directory.Exists(dir)) return false;
            string[] locks;
            try { locks = Directory.GetFiles(dir, "LOCK", SearchOption.AllDirectories); } catch { return false; }
            foreach (var l in locks)
                try { using (new FileStream(l, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                catch (FileNotFoundException) { }
                catch { return true; }
            return false;
        }

        public static bool BackupBlocked(Plan plan) => plan.App.closeFirst && Running(plan.App.processes).Count > 0 || plan.Parts.Any(p =>
            p.Replace && DatabaseInUse(p.Source) ||
            p.Kind == BrowserProfiles.Kind && Running(new[] { BrowserProfiles.ProcessOf(p.Target) }).Count > 0 ||
            p.Kind == FirefoxProfile.Kind && Running(new[] { "firefox" }).Count > 0);

        /// <summary>Programs to close before backing up. An app's own name if it isn't clear which program it is.</summary>
        public static List<string> BackupBlockers(Plan plan)
        {
            if (!BackupBlocked(plan)) return new List<string>();
            var list = Running((plan.App.processes ?? new List<string>()).Concat(plan.Parts.Select(p =>
                p.Kind == BrowserProfiles.Kind ? BrowserProfiles.ProcessOf(p.Target) : BrowserProcess(p.Target)).Where(n => n != null)));
            if (list.Count == 0) list.Add(plan.App.name);
            return list;
        }

        public List<string> RestoreBlockers(BackedUpApp app)
        {
            var list = Running((app.Processes ?? new List<string>())
                .Concat(app.Parts.Select(p => BrowserProcess(p.Target)).Where(n => n != null)));
            if (list.Count == 0 && app.Parts.Any(p => p.Replace && DatabaseInUse(Folders.Expand(p.Target, null)))) list.Add(app.Name);
            return list;
        }

        // ------------------------------------------------------------------ backup

        public RunResult Backup(IEnumerable<Plan> plans, string folder, Action<string> log)
        {
            var apps = plans.Select(p => new BackedUpApp
            {
                Id = p.App.id, Name = p.App.name, Exe = p.App.exe, Processes = p.App.processes, RestoreNote = p.App.restoreNote,
                InstallDir = p.InstallDir, Custom = p.App.custom ? p.App : null, Parts = p.Parts,
                // Before reading the files: a change while saving then shows as changed, instead of being missed.
                Fingerprint = Fingerprint(p),
            }).ToList();
            return WriteZip(apps, folder, FilePrefix, log);
        }

        RunResult WriteZip(List<BackedUpApp> apps, string folder, string prefix, Action<string> log)
        {
            Directory.CreateDirectory(folder);
            string name = prefix + Regex.Replace(PcName, @"[^\w\-]", "_") + "_" +
                          DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
            string final = Path.Combine(folder, name + ".zip");
            for (int n = 2; File.Exists(final); n++) final = Path.Combine(folder, name + "_" + n + ".zip");
            string partial = final + ".partial";
            string temp = Tools.NewTempDir();
            var result = new RunResult { File = final };
            try
            {
                // The firewall is the only thing that needs administrator rights to read.
                string fw = Path.Combine(temp, "firewall.wfw");
                string fwError = null;
                if (apps.Any(a => a.Parts.Any(p => p.Kind == "firewall")))
                {
                    log("Exporting firewall rules...");
                    var step = new AdminStep { Op = "fw-export", B = fw };
                    Admin.Run(new List<AdminStep> { step });
                    fwError = step.Error;
                }

                using (var zip = new ZipArchive(new FileStream(partial, FileMode.Create), ZipArchiveMode.Create))
                {
                    var manifest = new Manifest
                    {
                        Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        CreatedUtc = Utc(DateTime.UtcNow),
                        Machine = PcName,
                        Windows = WindowsId,
                        Folders = new Dictionary<string, string>(Folders.Known),
                    };
                    foreach (var app in apps)
                    {
                        log("Saving " + app.Name + "...");
                        var r = new AppResult { Id = app.Id, Name = app.Name };
                        var saved = new List<Part>();
                        for (int i = 0; i < app.Parts.Count; i++)
                        {
                            var part = app.Parts[i];
                            try
                            {
                                if (part.Kind == "firewall")
                                {
                                    if (fwError != null) throw new IOException(fwError);
                                    part.Source = fw;
                                }
                                SavePart(zip, part, "data/" + Regex.Replace(app.Id, @"[^\w\-]", "_") + "/" + i, temp, r);
                                if (part.Files > 0) { saved.Add(part); r.DidSomething = true; }
                            }
                            catch (Exception ex) { r.Problems.Add(Describe(part) + ": " + ex.Message); }
                        }
                        app.Parts = saved;
                        if (r.Problems.Count > 0) app.Fingerprint = null;
                        if (saved.Count > 0) manifest.Apps.Add(app);
                        result.Apps.Add(r);
                    }
                    using (var w = new StreamWriter(zip.CreateEntry(ManifestName).Open(), new UTF8Encoding(false)))
                        w.Write(Json.Write(manifest));
                    if (manifest.Apps.Count == 0) throw new IOException("Nothing could be saved. " +
                        string.Join(" ", result.Apps.SelectMany(a => a.Problems)));
                }

                log("Checking the backup...");
                Verify(partial);
                File.Move(partial, final);
                return result;
            }
            finally
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                Tools.TryDeleteDir(temp);
            }
        }

        static void SavePart(ZipArchive zip, Part part, string at, string temp, AppResult r)
        {
            switch (part.Kind)
            {
                case "folder":
                    part.Zip = at + "/";
                    part.Files = 0; part.Bytes = 0;
                    foreach (var rel in Walk(part.Source, part.Exclude))
                        try
                        {
                            part.Bytes += AddFile(zip, Path.Combine(part.Source, rel), part.Zip + rel.Replace('\\', '/'), out bool complete);
                            part.Files++;
                            if (!complete)
                            {
                                (part.Skip = part.Skip ?? new List<string>()).Add(rel.Replace('\\', '/'));
                                r.Problems.Add(rel + " was in use and couldn't be read.");
                            }
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            r.Problems.Add(rel + ": " + ex.Message);
                        }
                    break;

                case BrowserProfiles.Kind:
                case FirefoxProfile.Kind:
                    string copy = Path.Combine(temp, Guid.NewGuid().ToString("N"));
                    if (part.Kind == FirefoxProfile.Kind) FirefoxProfile.Collect(part.Source, copy, r.Problems);
                    else BrowserProfiles.Collect(part.Source, copy, r.Problems);
                    part.Zip = at + "/";
                    part.Files = 0; part.Bytes = 0;
                    foreach (var rel in Walk(copy, null))
                    {
                        part.Bytes += AddFile(zip, Path.Combine(copy, rel), part.Zip + rel.Replace('\\', '/'), out _);
                        part.Files++;
                    }
                    Tools.TryDeleteDir(copy);
                    break;

                case "registry":
                    string reg = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".reg");
                    Tools.Exec(Tools.System32("reg.exe"), $"export \"{part.Target}\" \"{reg}\" /y", 60);
                    Single(zip, part, reg, at + ".reg");
                    break;

                case "extensions":
                    string list = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllLines(list, ReadExtensions(part.Source));
                    Single(zip, part, list, at + ".txt");
                    break;

                case "vscode-state":
                    var kv = StateDb.Read(part.Source, part.Key);
                    if (kv == null) { part.Files = 0; break; }
                    string state = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".json");
                    File.WriteAllText(state, kv[1], new UTF8Encoding(false));
                    part.Key = kv[0];
                    Single(zip, part, state, at + ".json");
                    break;

                default: // file, export, firewall
                    Single(zip, part, part.Source, at + "/" + Path.GetFileName(part.Source));
                    break;
            }
        }

        static void Single(ZipArchive zip, Part part, string file, string entry)
        {
            part.Zip = entry;
            part.Bytes = AddFile(zip, file, entry, out bool complete);
            part.Files = complete ? 1 : 0;
            if (!complete) throw new IOException("The file was in use and couldn't be read.");
        }

        /// <summary>Opens files the way backup tools do, so a running app doesn't block reading.</summary>
        static long AddFile(ZipArchive zip, string file, string entry, out bool complete)
        {
            complete = true;
            file = Tools.Long(file);
            using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var e = zip.CreateEntry(entry, CompressionLevel.Optimal);
                var time = File.GetLastWriteTime(file);
                if (time.Year >= 1980 && time.Year < 2108) e.LastWriteTime = time;
                using (var dst = e.Open())
                {
                    var buf = new byte[81920];
                    long total = 0;
                    while (true)
                    {
                        int n;
                        try { n = src.Read(buf, 0, buf.Length); }
                        catch (IOException) { complete = false; return total; } // another program locked part of it
                        if (n == 0) return total;
                        dst.Write(buf, 0, n);
                        total += n;
                    }
                }
            }
        }

        /// <summary>Reads every file back and compares the sizes and the manifest.</summary>
        static void Verify(string file)
        {
            using (var zip = ZipFile.OpenRead(file))
            {
                var m = ReadManifest(zip);
                var buf = new byte[81920];
                foreach (var e in zip.Entries)
                    using (var s = e.Open())
                    {
                        long n = 0; int k;
                        while ((k = s.Read(buf, 0, buf.Length)) > 0) n += k;
                        if (n != e.Length) throw new InvalidDataException("The backup file is damaged (" + e.FullName + ").");
                    }
                foreach (var p in m.Apps.SelectMany(a => a.Parts))
                    if (Entries(zip, p).Count != p.Files) throw new InvalidDataException("The backup file is incomplete (" + p.Target + ").");
            }
        }

        // ------------------------------------------------------------------ restore

        public static Manifest ReadManifest(string file)
        {
            using (var zip = ZipFile.OpenRead(file)) return ReadManifest(zip);
        }

        static Manifest ReadManifest(ZipArchive zip)
        {
            var e = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("This zip wasn't made by Quick App Backup.");
            using (var r = new StreamReader(e.Open(), Encoding.UTF8))
            {
                var m = Json.Read<Manifest>(r.ReadToEnd());
                if (m.Format > Manifest.CurrentFormat)
                    throw new InvalidDataException("This backup was made by a newer version of Quick App Backup.");
                return m;
            }
        }

        static List<ZipArchiveEntry> Entries(ZipArchive zip, Part p) =>
            zip.Entries.Where(e => p.Zip.EndsWith("/") ? e.FullName.StartsWith(p.Zip, StringComparison.Ordinal) && !e.FullName.EndsWith("/")
                                                       : e.FullName == p.Zip).ToList();

        /// <summary>
        /// Restores the given apps. The current settings of those apps are saved to a BeforeRestore_ backup first;
        /// if that fails, nothing is changed.
        /// </summary>
        public RunResult Restore(string file, ICollection<string> ids, string safetyFolder, Action<string> log) =>
            Restore(ids.ToDictionary(i => i, i => file), safetyFolder, log);

        /// <param name="files">App id -> backup to take it from.</param>
        public RunResult Restore(IDictionary<string, string> files, string safetyFolder, Action<string> log)
        {
            string temp = Tools.NewTempDir();
            var zips = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Directory.CreateDirectory(safetyFolder);
                var manifests = new Dictionary<string, Manifest>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files.Values.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    zips[f] = ZipFile.OpenRead(f);
                    manifests[f] = ReadManifest(zips[f]);
                }
                var apps = files.SelectMany(f => manifests[f.Value].Apps.Where(a => a.Id == f.Key)).ToList();
                var result = new RunResult();
                var installs = apps.ToDictionary(a => a.Id, InstallDirForRestore);

                result.SafetyFile = SaveCurrent(apps, installs, safetyFolder, log);

                var admin = new List<AdminStep>();
                var adminOwner = new List<AppResult>();
                foreach (var app in apps)
                {
                    log("Restoring " + app.Name + "...");
                    var r = new AppResult { Id = app.Id, Name = app.Name };
                    var fixer = new PathFixer(manifests[files[app.Id]].Folders, app.InstallDir, installs[app.Id]);
                    foreach (var part in app.Parts)
                        try
                        {
                            var step = RestorePart(zips[files[app.Id]], app, part, installs[app.Id], fixer, temp, safetyFolder, r, log);
                            if (step != null) { admin.Add(step); adminOwner.Add(r); }
                        }
                        catch (Exception ex) { r.Problems.Add(Describe(part) + ": " + ex.Message); }
                    result.Apps.Add(r);
                }

                if (admin.Count > 0)
                {
                    log("Waiting for administrator permission...");
                    Admin.Run(admin);
                    for (int i = 0; i < admin.Count; i++)
                    {
                        if (admin[i].Error != null) adminOwner[i].Problems.Add(admin[i].Error);
                        else
                        {
                            adminOwner[i].DidSomething = true;
                            if (admin[i].Op == "fw-import") adminOwner[i].Notes.Add("Your previous rules are in " + admin[i].B);
                        }
                    }
                }
                log("Finishing...");
                // After undoing, there's nothing left to undo. Otherwise the button would put the undone settings back.
                bool undoing = settings.Undo.TryGetValue(WindowsId, out var undo) && files.Values.All(f => string.Equals(f, undo, StringComparison.OrdinalIgnoreCase));
                if (undoing || result.SafetyFile == null) settings.Undo.Remove(WindowsId); else settings.Undo[WindowsId] = result.SafetyFile;
                foreach (var app in apps)
                {
                    var r = result.Apps.First(a => a.Id == app.Id);
                    if (!string.IsNullOrEmpty(app.RestoreNote)) r.Notes.Add(app.RestoreNote);
                    if (r.Outcome == Outcome.Done) RememberRestore(app, KeyOf(manifests[files[app.Id]]));
                }
                return result;
            }
            finally
            {
                foreach (var z in zips.Values) z.Dispose();
                Tools.TryDeleteDir(temp);
            }
        }

        public string InstallDirForRestore(BackedUpApp app)
        {
            var dir = InstallDirFor(app.Id, app.Exe, InInstall(app.Parts.Select(p => p.Target)));
            // A portable app on another drive is usually still where it was.
            return dir ?? (Directory.Exists(app.InstallDir) ? app.InstallDir : null);
        }

        /// <summary>Returns the safety backup's path, or null if there was nothing to save.</summary>
        string SaveCurrent(List<BackedUpApp> apps, Dictionary<string, string> installs, string folder, Action<string> log)
        {
            var now = new List<BackedUpApp>();
            foreach (var a in apps)
            {
                var copy = new BackedUpApp
                {
                    Id = a.Id, Name = a.Name, Exe = a.Exe, Processes = a.Processes, RestoreNote = a.RestoreNote,
                    Custom = a.Custom, InstallDir = installs[a.Id],
                };
                foreach (var p in a.Parts)
                {
                    if (p.Kind == BrowserProfiles.Kind)
                    {
                        string dir = BrowserProfiles.TargetDir(p);
                        if (BrowserProfiles.Exists(dir))
                            copy.Parts.Add(new Part { Kind = p.Kind, Source = dir, Target = Folders.Tokenize(dir, null), Key = BrowserProfiles.NameOf(dir) });
                        continue;
                    }
                    string path = Folders.Expand(p.Target, installs[a.Id]);
                    bool exists = p.Kind == "folder" ? Directory.Exists(path) :
                                  p.Kind == "file" ? File.Exists(path) :
                                  p.Kind == FirefoxProfile.Kind ? FirefoxProfile.Exists(path) :
                                  p.Kind == "registry" ? RegistryKeyExists(p.Target) :
                                  p.Kind == "vscode-state" && StateDb.Read(path, p.Key) != null;
                    if (exists) copy.Parts.Add(new Part
                    {
                        Kind = p.Kind, Source = path, Target = p.Target, Exclude = p.Exclude, Replace = p.Replace, Key = p.Key,
                    });
                }
                copy.Parts.RemoveAll(p => p.Kind == "folder" && !Walk(p.Source, p.Exclude).Any());
                if (copy.Parts.Count > 0) now.Add(copy);
            }
            if (now.Count == 0) return null;
            log("Saving your current settings first...");
            var r = WriteZip(now, folder, SafetyPrefix, s => { });
            var bad = r.Apps.Where(a => a.Problems.Count > 0).ToList();
            if (bad.Count > 0)
                throw new IOException("Nothing was restored, because the current settings couldn't be saved first. " +
                                      string.Join(" ", bad.Select(b => b.Name + ": " + b.Problems[0])));
            return r.File;
        }

        AdminStep RestorePart(ZipArchive zip, BackedUpApp app, Part part, string install, PathFixer fixer, string temp,
                              string safetyFolder, AppResult r, Action<string> log)
        {
            string staged = Path.Combine(temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staged);
            string target = Folders.Expand(part.Target, install);

            switch (part.Kind)
            {
                case "folder":
                case "file":
                    if (target == null) throw new IOException($"{app.Name} wasn't found on this PC. Install it (or use \"Set folder\"), then restore again.");
                    if (part.Target.Contains("Extension Settings"))
                    {
                        string profile = Path.GetDirectoryName(Path.GetDirectoryName(target));
                        if (!Directory.Exists(profile)) throw new IOException("Open the browser once so it creates its profile, then restore again.");
                    }
                    Extract(zip, part, staged, part.Replace ? null : fixer);
                    string dir = part.Kind == "file" ? Path.GetDirectoryName(target) : target;
                    if (part.Kind == "file")
                    {
                        // Use the target's name, not the zip's.
                        string f = Directory.GetFiles(staged).Single(), want = Path.Combine(staged, Path.GetFileName(target));
                        if (f != want) File.Move(f, want);
                    }
                    // Programs running as administrator load files from ProgramData. Copied as administrator, they get
                    // that folder's protection; copied as the user, any program could change them afterwards.
                    if (part.Target.StartsWith("%PROGRAMDATA%", StringComparison.OrdinalIgnoreCase) || !Tools.CanWrite(dir)) return new AdminStep { Op = "copy", A = staged, B = dir };
                    if (part.Replace) Tools.Swap(staged, target); else Tools.CopyDir(staged, dir);
                    break;

                case BrowserProfiles.Kind:
                    Extract(zip, part, staged, fixer);
                    BrowserProfiles.Restore(part, staged, r);
                    break;

                case FirefoxProfile.Kind:
                    Extract(zip, part, staged, fixer);
                    FirefoxProfile.Restore(part, staged, r);
                    break;

                case "registry":
                    Extract(zip, part, staged, fixer);
                    if (part.Target.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
                        return new AdminStep { Op = "reg-import", A = Directory.GetFiles(staged).Single() };
                    Tools.Exec(Tools.System32("reg.exe"), $"import \"{Directory.GetFiles(staged).Single()}\"", 60);
                    break;

                case "firewall":
                    Extract(zip, part, staged, null);
                    return new AdminStep
                    {
                        Op = "fw-import", A = Directory.GetFiles(staged).Single(),
                        B = Path.Combine(safetyFolder, FirewallPrefix + DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture) + ".wfw"),
                    };

                case "vscode-state":
                    Extract(zip, part, staged, fixer);
                    StateDb.Write(target, part.Key, File.ReadAllText(Directory.GetFiles(staged).Single(), Encoding.UTF8));
                    break;

                case "extensions":
                    Extract(zip, part, staged, null);
                    InstallExtensions(File.ReadAllLines(Directory.GetFiles(staged).Single()), target, part.Cli, r, log);
                    return null;

                case "export":
                    Extract(zip, part, staged, null);
                    string byHand = Path.Combine(Folders.Known["%DESKTOP%"], "Import by hand");
                    Tools.CopyDir(staged, byHand);
                    r.Notes.Add(part.Optional
                        ? $"If its settings don't show up, use {part.Help} and pick \"{part.Target}\" from \"Import by hand\" on your desktop."
                        : $"To finish, open {app.Name}, use {part.Help} and pick \"{part.Target}\" from \"Import by hand\" on your desktop.");
                    break;

                default: throw new IOException("This version can't restore \"" + part.Kind + "\".");
            }
            r.DidSomething = true;
            return null;
        }

        static void Extract(ZipArchive zip, Part part, string to, PathFixer fixer)
        {
            var entries = Entries(zip, part);
            if (entries.Count == 0) throw new InvalidDataException("It's missing from the backup file.");
            foreach (var e in entries)
            {
                string rel = part.Zip.EndsWith("/") ? e.FullName.Substring(part.Zip.Length) : e.Name;
                if (part.Skip != null && part.Skip.Contains(rel)) continue;
                if (rel.Split('/', '\\').Any(s => s.Length == 0 || s == "." || s == ".." || s.Contains(":")))
                    throw new InvalidDataException("The backup file has an unsafe path.");
                string file = Tools.Long(Path.Combine(to, rel.Replace('/', Path.DirectorySeparatorChar)));
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var s = e.Open())
                {
                    if (fixer != null && fixer.Needed && PathFixer.IsText(file))
                    {
                        var ms = new MemoryStream();
                        s.CopyTo(ms);
                        File.WriteAllBytes(file, fixer.Fix(ms.ToArray()));
                    }
                    else using (var d = File.Create(file)) s.CopyTo(d);
                }
                File.SetLastWriteTime(file, e.LastWriteTime.DateTime);
            }
        }

        // ------------------------------------------------------------------ editor extensions

        static readonly Regex ExtensionId = new Regex(@"^[A-Za-z0-9][\w\-]*\.[\w\-.]+$");

        static List<string> ReadExtensions(string file)
        {
            var ids = new List<string>();
            try
            {
                if (Json.ReadAny(File.ReadAllText(file)) is object[] list)
                    foreach (var o in list.OfType<Dictionary<string, object>>())
                        if (o.TryGetValue("identifier", out var i) && i is Dictionary<string, object> d && d.TryGetValue("id", out var id) && id is string s)
                            ids.Add(s);
            }
            catch { }
            return ids.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(i => i, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static void InstallExtensions(string[] wanted, string listFile, List<string> cli, AppResult r, Action<string> log)
        {
            string cmd = (cli ?? new List<string>()).Select(c => Folders.Expand(c, null)).FirstOrDefault(File.Exists);
            if (cmd == null) { r.Problems.Add("Extensions weren't installed because the editor isn't. Install it, then restore again."); return; }
            var have = new HashSet<string>(File.Exists(listFile) ? ReadExtensions(listFile) : new List<string>(), StringComparer.OrdinalIgnoreCase);
            // Ids go on a command line, so anything that isn't a plain id is ignored.
            var todo = wanted.Select(w => w.Trim()).Where(w => ExtensionId.IsMatch(w) && !have.Contains(w)).ToList();
            var failed = new List<string>();
            for (int i = 0; i < todo.Count; i++)
            {
                log($"Installing extension {i + 1} of {todo.Count}: {todo[i]}");
                try { Tools.Exec(Tools.System32("cmd.exe"), $"/d /s /c \"\"{cmd}\" --install-extension {todo[i]}\"", 180); }
                catch { failed.Add(todo[i]); }
            }
            if (failed.Count < todo.Count || todo.Count == 0) r.DidSomething = true;
            if (failed.Count > 0) r.Problems.Add("Couldn't install these extensions: " + string.Join(", ", failed));
        }

        // ------------------------------------------------------------------ registry

        static bool RegistryKeyExists(string path)
        {
            try
            {
                int i = path.IndexOf('\\');
                string hive = i < 0 ? path : path.Substring(0, i), sub = i < 0 ? "" : path.Substring(i + 1);
                var h = hive.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) || hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
                    ? RegistryHive.CurrentUser
                    : hive.Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) || hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                        ? RegistryHive.LocalMachine : throw new ArgumentException("hive");
                using (var root = RegistryKey.OpenBaseKey(h, RegistryView.Registry64))
                using (var k = root.OpenSubKey(sub)) return k != null;
            }
            catch { return false; }
        }

        static string Describe(Part p) =>
            p.Kind == "firewall" ? "Firewall" : p.Kind == "extensions" ? "Extensions" : p.Kind == "vscode-state" ? "Saved projects" : p.Target;
    }
}
