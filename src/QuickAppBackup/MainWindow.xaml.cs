using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QuickAppBackup.Core;
using QuickAppBackup.UI;

namespace QuickAppBackup
{
    /// <summary>One line in the list, for either tab.</summary>
    public sealed class AppRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        bool isChecked;

        public string Id { get; set; }
        public string Name { get; set; }
        public string Detail { get; set; }
        /// <summary>"", "Warning" or "Danger": the color of Detail.</summary>
        public string Level { get; set; } = "";
        public string Size { get; set; }
        public string Location { get; set; } = "";
        public string LocationTip { get; set; }
        public string Backup { get; set; } = "";
        public string BackupTip { get; set; }
        /// <summary>The comparison in words, and "Good", "Accent", "Warning" or "Danger" for its color.</summary>
        public string State { get; set; } = "";
        public string StateLevel { get; set; } = "";
        public SyncState Sync;
        public bool SuggestBackup => Sync == SyncState.NotBackedUp || Sync == SyncState.PcNewer || Sync == SyncState.NoFingerprint;
        public bool SuggestRestore => Sync == SyncState.BackupNewer || Sync == SyncState.Missing;
        /// <summary>The backup to restore from.</summary>
        public string File;
        public bool Available { get; set; }
        public AppDef Def;
        public Plan Plan;
        public BackedUpApp Saved;

        public void SetLocations(List<string> all)
        {
            if (all.Count == 0) return;
            Location = string.Join("   |   ", all);
            LocationTip = string.Join("\r\n", all);
        }

        public void SetBackup(BackupInfo b, SyncState state)
        {
            Sync = state;
            if (b != null)
            {
                Backup = $"Backed up {b.Created:d MMM yyyy, HH:mm}" + (b.Mine ? "" : " on " + b.Machine);
                BackupTip = $"{b.File}\r\n{Fmt.Size(b.Bytes)}, made on {b.Machine}";
            }
            switch (state)
            {
                case SyncState.NotBackedUp: State = "Not backed up yet"; StateLevel = "Warning"; break;
                case SyncState.Same: State = "Up to date"; StateLevel = "Good"; break;
                case SyncState.PcNewer: State = "Changed on this PC"; StateLevel = "Warning"; break;
                case SyncState.BackupNewer: State = "Backup is newer"; StateLevel = "Accent"; break;
                case SyncState.Missing: State = "Can be restored"; StateLevel = "Accent"; break;
                case SyncState.Conflict: State = "Changed here and in the backup"; StateLevel = "Danger"; break;
                case SyncState.NoFingerprint: State = "Back up again to compare"; StateLevel = "Warning"; break;
                case SyncState.Unknown: State = "Can't compare"; break;
            }
        }

        public bool Checked
        {
            get => isChecked;
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
            }
        }
    }

    public partial class MainWindow : Window
    {
        readonly Settings settings = SettingsStore.Load();
        readonly Engine engine;
        readonly ObservableCollection<AppRow> rows = new ObservableCollection<AppRow>();
        string restoreFile;
        bool busy;
        UpdateInfo update;
        /// <summary>Set while ticks come from a suggestion, so they aren't saved as the user's own choice.</summary>
        bool suggesting;
        /// <summary>The tab the rows in the list belong to.</summary>
        bool rowsAreRestore;

        bool Restoring => TabRestore.IsChecked == true;
        AppRow Selected => AppList.SelectedItem as AppRow;

        public MainWindow()
        {
            engine = new Engine(settings);
            InitializeComponent();
            FitToScreen();
            ThemeManager.Attach(this);
            AppList.ItemsSource = rows;
            PreviewKeyDown += async (s, e) => { if (e.Key == Key.F5) { e.Handled = true; await Reload(); } };
            Loaded += async (s, e) =>
            {
                var check = Task.Run(() => UpdateChecker.CheckAsync());
                await Reload();
                update = await check;
                if (update == null) return;
                UpdateText.Text = $"{update.Tag} available";
                UpdateLink.ToolTip = $"You have {UpdateChecker.CurrentVersion}. Open the release page to download {update.Tag}.";
                UpdateLink.Visibility = Visibility.Visible;
            };
            Closing += (s, e) =>
            {
                if (!busy) return;
                e.Cancel = true;
                StatusText.Text = "Please wait until this is finished.";
            };
        }

        /// <summary>The default size is for a large monitor, so make it smaller on one where it doesn't fit. Windows opens on the one with the mouse.</summary>
        void FitToScreen()
        {
            double scale = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width / SystemParameters.PrimaryScreenWidth;
            var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
            Width = Math.Max(MinWidth, Math.Min(Width, area.Width / scale - 40));
            Height = Math.Max(MinHeight, Math.Min(Height, area.Height / scale - 40));
        }

        // ------------------------------------------------------------------ loading

        /// <param name="status">Shown at the bottom afterwards, instead of how many apps were found.</param>
        async Task Reload(string status = null)
        {
            if (busy) return;
            string keep = Selected?.Id, error = null;
            SetBusy(true, Restoring ? "Reading backup..." : "Looking for your apps...");
            try
            {
                // On the same tab the old list stays until the new one is ready, so nothing flashes.
                if (rowsAreRestore != Restoring) { rows.Clear(); UpdateUi(); }
                rowsAreRestore = Restoring;
                var list = Restoring ? await LoadBackup() : await Task.Run(() => ScanApps());
                rows.Clear();
                foreach (var r in list)
                {
                    r.PropertyChanged += Row_Changed;
                    rows.Add(r);
                }
                AppList.SelectedItem = rows.FirstOrDefault(r => r.Id == keep);
                StatusText.Text = status ?? (Restoring ? "" : $"{rows.Count(r => r.Available)} of {rows.Count} apps found on this PC.");
            }
            catch (Exception ex)
            {
                StatusText.Text = "";
                rows.Clear();
                error = ex.Message;
            }
            finally { SetBusy(false); }
            if (error != null) ShowEmpty(error); // after SetBusy, which puts the standard text there
        }

        List<AppRow> ScanApps()
        {
            var apps = engine.AllApps();
            var list = new AppRow[apps.Count];
            var last = Engine.LastBackups(settings.BackupFolder);
            var mine = Engine.LastBackups(settings.BackupFolder, true);
            Parallel.For(0, apps.Count, i =>
            {
                string id = apps[i].id;
                last.TryGetValue(id, out var b);
                mine.TryGetValue(id, out var own);
                try
                {
                    list[i] = BackupRow(engine.MakePlan(apps[i]));
                    list[i].SetBackup(b, engine.Compare(list[i].Plan, b, own));
                    // Saving these would turn this PC's settings into the newest backup and hide the one worth restoring.
                    if (list[i].Sync == SyncState.BackupNewer || list[i].Sync == SyncState.Conflict) list[i].Checked = false;
                }
                catch (Exception ex) { list[i] = new AppRow { Id = apps[i].id, Name = apps[i].name, Def = apps[i], Detail = ex.Message, Level = "Danger" }; }
            });
            return list.ToList();
        }

        AppRow BackupRow(Plan plan)
        {
            var row = new AppRow
            {
                Id = plan.App.id, Name = plan.App.name, Def = plan.App, Plan = plan, Available = plan.Found,
                Size = plan.Found && plan.Bytes > 0 ? Fmt.Size(plan.Bytes) : "",
            };
            row.SetLocations(Engine.Locations(plan));
            row.Checked = plan.Found && !settings.Unticked.Contains(row.Id);
            if (plan.NeedsExport != null)
            {
                row.Detail = $"Needs a file only the app can make. In {row.Name}, use {plan.NeedsExport}, save to Documents, then refresh.";
                row.Level = "Warning";
            }
            else if (!plan.Found) row.Detail = plan.App.exe != null && plan.InstallDir == null ? "Not found. Use Set folder if it's installed." : "Nothing to save on this PC.";
            else if (plan.Parts.All(p => p.Kind == "export"))
            {
                row.Detail = $"{Path.GetFileName(plan.Parts[0].Source)}, exported {plan.ExportDate:d MMM yyyy}. Export again if you've changed things since.";
                if (DateTime.Now - plan.ExportDate > TimeSpan.FromDays(30)) row.Level = "Warning";
            }
            else row.Detail = string.Join(", ", plan.Parts.Where(p => p.Kind != "export" || plan.Parts.Count == 1).Select(Short).Distinct());
            return row;
        }

        static string Short(Part p)
        {
            switch (p.Kind)
            {
                case "firewall": return "All inbound and outbound rules (asks for administrator permission)";
                case "extensions": return "extension list";
                case BrowserProfiles.Kind: return "Bookmarks, history, settings and extension data. No passwords, cookies or cache";
                case FirefoxProfile.Kind: return "Extensions, bookmarks, history, search engines and all settings. No passwords, cookies or cache";
                case "vscode-state": return "Favorites, tags and groups";
                case "registry": return "registry settings";
                default:
                    if (p.Target.Contains("Extension Settings")) return "Settings in " + BrowserName(p.Target);
                    return Path.GetFileName(p.Target.TrimEnd('\\'));
            }
        }

        static string BrowserName(string t) =>
            t.Contains("Brave") ? "Brave" : t.Contains("Edge") ? "Edge" : t.Contains("Vivaldi") ? "Vivaldi" : "Chrome";

        /// <summary>The chosen backup file, or else the newest backup of each app in the folder.</summary>
        async Task<List<AppRow>> LoadBackup()
        {
            if (restoreFile != null && !File.Exists(restoreFile)) restoreFile = null;
            string file = restoreFile;
            var list = await Task.Run(() =>
            {
                var order = engine.AllApps().Select(a => a.id).ToList();
                var found = file != null ? Engine.Infos(Engine.ReadManifest(file), file)
                    : Engine.LastBackups(settings.BackupFolder).Values.OrderBy(b => order.IndexOf(b.App.Id) < 0 ? int.MaxValue : order.IndexOf(b.App.Id)).ToList();
                var mine = Engine.LastBackups(settings.BackupFolder, true);
                return found.AsParallel().AsOrdered().Select(b => RestoreRow(b, mine.TryGetValue(b.App.Id, out var own) ? own : null)).ToList();
            });
            int files = list.Select(r => r.File).Distinct().Count();
            SideInfo.Text = list.Count == 0 ? "" : file == null
                ? $"Taken from {files} {(files == 1 ? "backup" : "backups")} in {settings.BackupFolder}."
                : list[0].Backup.Replace("Backed up", "Made") + ".";
            return list;
        }

        AppRow RestoreRow(BackupInfo b, BackupInfo mine)
        {
            var a = b.App;
            var row = new AppRow
            {
                Id = a.Id, Name = a.Name, Saved = a, File = b.File, Available = true, Size = Fmt.Size(a.Bytes),
                Detail = string.IsNullOrEmpty(a.RestoreNote) ? string.Join(", ", a.Parts.Where(p => p.Kind != "export" || a.Parts.Count == 1).Select(Short).Distinct()) : a.RestoreNote,
            };
            row.SetLocations(engine.RestoreLocations(a));
            var state = SyncState.Unknown;
            try
            {
                var def = engine.FindApp(a);
                // Not in the list here: a browser profile that doesn't exist on this PC, for example.
                state = def == null ? SyncState.Missing : engine.Compare(engine.MakePlan(def), b, mine);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            row.SetBackup(b, state);
            bool firewall = a.Parts.Any(p => p.Kind == "firewall");
            // With a file picked by hand, the user wants what's in it. Firewall rules replace everything, so they're always a deliberate choice.
            row.Checked = !firewall && (row.SuggestRestore || restoreFile != null && state != SyncState.Same);
            if (a.Parts.Any(p => p.Target != null && p.Target.StartsWith(Folders.Install, StringComparison.OrdinalIgnoreCase)) && engine.InstallDirForRestore(a) == null)
            {
                row.Detail = $"{row.Name} wasn't found on this PC. Install it first, or use Set folder.";
                row.Level = "Warning";
            }
            return row;
        }

        // ------------------------------------------------------------------ screen state

        void Row_Changed(object sender, PropertyChangedEventArgs e)
        {
            var r = (AppRow)sender;
            if (!Restoring && r.Available && !suggesting)
            {
                settings.Unticked.Remove(r.Id);
                if (!r.Checked) settings.Unticked.Add(r.Id);
                Save();
            }
            UpdateUi();
        }

        void Save()
        {
            try { SettingsStore.Save(settings); }
            catch (Exception ex) { StatusText.Text = "Couldn't save settings: " + ex.Message; }
        }

        void SetBusy(bool on, string status = null)
        {
            busy = on;
            Busy.Visibility = on ? Visibility.Visible : Visibility.Hidden;
            if (status != null) StatusText.Text = status;
            UpdateUi();
        }

        void ShowEmpty(string text)
        {
            ListEmpty.Text = text ?? "";
            ListEmpty.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateUi()
        {
            if (BtnGo == null) return; // still loading the window
            bool restore = Restoring;
            int n = rows.Count(r => r.Checked && r.Available);
            var vis = restore ? Visibility.Collapsed : Visibility.Visible;

            SideTitle.Text = restore ? "Restore from" : "Save to";
            PathBox.Text = restore ? restoreFile ?? "Newest backup of each app" : settings.BackupFolder ?? "";
            BtnNewest.Visibility = restore && restoreFile != null ? Visibility.Visible : Visibility.Collapsed;
            BtnBrowse.Content = restore ? "Choose file..." : "Change...";
            BtnGo.Content = restore ? (n == 1 ? "Restore 1 app" : $"Restore {n} apps") : (n == 1 ? "Back up 1 app" : $"Back up {n} apps");
            if (!restore) SideInfo.Text = "Everything goes into one zip file. It can contain private data such as your Syncthing key and ShareX logins, so keep it somewhere safe.";
            SideWarning.Text = !restore && OnSystemDrive(settings.BackupFolder)
                ? "This folder is on your Windows drive. A clean install will erase it, so copy the backup somewhere else or change the folder." : "";

            if (!busy) ShowEmpty(restore && rows.Count == 0 ? $"No backups in {settings.BackupFolder}. Use Choose file, or set the folder with your backups on the Back up tab." : null);
            else ShowEmpty(rows.Count > 0 ? null : restore ? "Reading backup..." : "Looking for your apps...");

            var sel = restore ? null : Selected;
            BtnAdd.Visibility = vis;
            BtnEdit.Visibility = BtnRemove.Visibility = sel?.Def?.custom == true ? Visibility.Visible : Visibility.Collapsed;
            BtnExport.Visibility = sel?.Def?.items.Any(i => i.kind == "export") == true ? Visibility.Visible : Visibility.Collapsed;
            BtnFolder.Visibility = (restore ? Selected?.Saved?.Exe : sel?.Def?.exe) != null ? Visibility.Visible : Visibility.Collapsed;

            foreach (var b in new UIElement[] { BtnRefresh, TabBackup, TabRestore, BtnAll, BtnNone, BtnAdd, BtnEdit, BtnRemove, BtnExport, BtnFolder, BtnBrowse, BtnNewest, BtnTipSelect, BtnTipRestore })
                b.IsEnabled = !busy;
            AppList.Tag = !busy; // the list can still be read and scrolled while busy, only its checkboxes are locked
            BtnGo.IsEnabled = !busy && n > 0;
            if (!busy) UpdateTip();
            else if (rows.Count == 0) TipBar.Visibility = Visibility.Collapsed;
        }

        /// <summary>Sums up the comparison and offers the next step.</summary>
        void UpdateTip()
        {
            string Apps(int n, string one, string many) => n == 1 ? "1 app " + one : $"{n} apps {many}";
            int fresh = rows.Count(r => r.Sync == SyncState.NotBackedUp), changed = rows.Count(r => r.Sync == SyncState.PcNewer);
            int newer = rows.Count(r => r.SuggestRestore), both = rows.Count(r => r.Sync == SyncState.Conflict);
            var say = new List<string>();
            if (newer > 0) say.Add(Apps(newer, "has settings in a backup that aren't on this PC.", "have settings in a backup that aren't on this PC."));
            if (changed > 0) say.Add(Apps(changed, "changed on this PC since the last backup.", "changed on this PC since their last backup."));
            if (fresh > 0) say.Add(Apps(fresh, "isn't backed up yet.", "aren't backed up yet."));
            int again = rows.Count(r => r.Sync == SyncState.NoFingerprint);
            if (again > 0) say.Add(Apps(again, "needs one new backup before it can be compared.", "need one new backup before they can be compared."));
            if (both > 0) say.Add(Apps(both, "changed here and in a newer backup, so you have to choose which to keep.", "changed here and in a newer backup, so you have to choose which to keep."));
            if (say.Count == 0 && rows.Any(r => r.Sync == SyncState.Same)) say.Add("Everything that can be compared is up to date.");
            TipText.Text = string.Join(" ", say);
            TipBar.Visibility = say.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            int pick = rows.Count(Suggested);
            BtnTipSelect.Content = Restoring ? "Select what to restore" : "Select what to back up";
            BtnTipSelect.Visibility = pick > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnTipRestore.Visibility = !Restoring && newer + both > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        bool Suggested(AppRow r) => r.Available && (Restoring ? r.SuggestRestore && r.Saved.Parts.All(p => p.Kind != "firewall") : r.SuggestBackup);

        void TipSelect_Click(object sender, RoutedEventArgs e)
        {
            suggesting = true;
            foreach (var r in rows) r.Checked = Suggested(r);
            suggesting = false;
        }

        void TipRestore_Click(object sender, RoutedEventArgs e)
        {
            restoreFile = null;
            TabRestore.IsChecked = true;
        }

        async void Newest_Click(object sender, RoutedEventArgs e)
        {
            restoreFile = null;
            await Reload();
        }

        static bool OnSystemDrive(string folder)
        {
            try
            {
                return string.Equals(Path.GetPathRoot(Path.GetFullPath(folder)),
                    Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        void Log(string text, string color = "SubText", bool bold = false)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, bold ? 6 : 0, 4, 4) };
            if (bold) t.FontWeight = FontWeights.SemiBold;
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
            LogPanel.Children.Add(t);
            LogScroll.ScrollToEnd();
        }

        void ShowResult(RunResult r, string verb)
        {
            LogPanel.Children.Clear();
            int ok = r.Apps.Count(a => a.Outcome == Outcome.Done);
            Log(ok == r.Apps.Count ? $"{verb} {ok} {(ok == 1 ? "app" : "apps")}." : $"{verb} {ok} of {r.Apps.Count} apps completely.",
                ok == r.Apps.Count ? "Text" : "Warning", true);
            foreach (var a in r.Apps.OrderBy(a => a.Outcome == Outcome.Done))
            {
                Log(a.Name + (a.Outcome == Outcome.Done ? "" : a.Outcome == Outcome.Partly ? " (partly)" : " (failed)"),
                    a.Outcome == Outcome.Done ? "Text" : a.Outcome == Outcome.Partly ? "Warning" : "Danger", true);
                foreach (var p in a.Problems.Take(6)) Log(p, "Warning");
                if (a.Problems.Count > 6) Log($"...and {a.Problems.Count - 6} more.", "Warning");
                foreach (var n in a.Notes) Log(n);
            }
            LogScroll.ScrollToTop();
        }

        // ------------------------------------------------------------------ events

        async void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            LogPanel.Children.Clear();
            await Reload();
        }

        void Update_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(update?.Url ?? UpdateChecker.ReleasesUrl) { UseShellExecute = true }); } catch { }
        }

        async void Refresh_Click(object sender, RoutedEventArgs e) => await Reload();
        void AppList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateUi();

        void AppList_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space || busy || Selected == null || !Selected.Available) return;
            Selected.Checked = !Selected.Checked;
            e.Handled = true;
        }

        void All_Click(object sender, RoutedEventArgs e) { foreach (var r in rows.Where(r => r.Available)) r.Checked = true; }
        void None_Click(object sender, RoutedEventArgs e) { foreach (var r in rows) r.Checked = false; }

        async void Add_Click(object sender, RoutedEventArgs e)
        {
            var def = Dialogs.EditApp(this, null);
            if (def == null) return;
            settings.CustomApps.Add(def);
            Save();
            await Reload();
        }

        async void Edit_Click(object sender, RoutedEventArgs e)
        {
            int i = settings.CustomApps.FindIndex(a => a.id == Selected?.Id);
            if (i < 0) return;
            var def = Dialogs.EditApp(this, settings.CustomApps[i]);
            if (def == null) return;
            settings.CustomApps[i] = def;
            Save();
            await Reload();
        }

        async void Remove_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (row == null || !Dialogs.Confirm(this, "Remove app", $"Remove {row.Name} from the list? Its settings and existing backups stay as they are.", "Remove", true)) return;
            settings.CustomApps.RemoveAll(a => a.id == row.Id);
            Save();
            await Reload();
        }

        async void Folder_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (row == null) return;
            string exe = row.Saved?.Exe ?? row.Def?.exe;
            string dir = Dialogs.PickFolder(this, $"Choose the folder that contains {exe}", row.Plan?.InstallDir ?? Locator.Guess(row.Name, exe, settings.InstallDirs.TryGetValue(row.Id, out var old) ? old : row.Saved?.InstallDir));
            if (dir == null) return;
            if (!File.Exists(Path.Combine(dir, exe)))
            {
                Dialogs.Info(this, "Wrong folder", $"{exe} isn't in {dir}.");
                return;
            }
            settings.InstallDirs[row.Id] = dir;
            Save();
            await Reload();
        }

        async void Export_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (row == null) return;
            string f = Dialogs.PickFile(this, "Choose the file exported from " + row.Name, "All files|*.*",
                Path.GetDirectoryName(row.Plan?.Parts.FirstOrDefault(p => p.Kind == "export")?.Source) ?? Folders.Known["%DOCUMENTS%"]);
            if (f == null) return;
            settings.ExportFiles[row.Id] = f;
            Save();
            await Reload();
        }

        async void Browse_Click(object sender, RoutedEventArgs e)
        {
            if (Restoring)
            {
                string f = Dialogs.PickFile(this, "Choose a backup", "App backups|*.zip", settings.BackupFolder);
                if (f == null) return;
                restoreFile = f;
                await Reload();
            }
            else
            {
                string d = Dialogs.PickFolder(this, "Where should backups go?", settings.BackupFolder);
                if (d == null) return;
                settings.BackupFolder = d;
                Save();
                await Reload();
            }
        }

        void Open_Click(object sender, RoutedEventArgs e)
        {
            string dir = Restoring && restoreFile != null ? Path.GetDirectoryName(restoreFile) : settings.BackupFolder;
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex) { Dialogs.Info(this, "Couldn't open the folder", ex.Message); }
        }

        async void Go_Click(object sender, RoutedEventArgs e)
        {
            var chosen = rows.Where(r => r.Checked && r.Available).ToList();
            if (chosen.Count == 0) return;
            if (Restoring) await RunRestore(chosen); else await RunBackup(chosen);
        }

        /// <summary>Asks the user to close programs until none are left. Returns false if they give up.</summary>
        bool WaitForClosed(Func<List<string>> blockers, string why)
        {
            while (true)
            {
                var list = blockers();
                if (list.Count == 0) return true;
                if (!Dialogs.Confirm(this, "Close these first",
                    $"{why}\r\n\r\n{string.Join("\r\n", list)}\r\n\r\nCheck the icons next to the clock too.", "I've closed them"))
                    return false;
            }
        }

        async Task RunBackup(List<AppRow> chosen)
        {
            var older = chosen.Where(r => r.Sync == SyncState.BackupNewer || r.Sync == SyncState.Conflict).Select(r => r.Name).ToList();
            if (older.Count > 0 && !Dialogs.Confirm(this, "A backup is newer",
                $"There's a backup with settings that aren't on this PC for: {string.Join(", ", older)}.\r\n\r\n" +
                "Backing up now makes this PC's settings the newest. The other backup isn't deleted, but you'd have to pick its file by hand to restore it.", "Back up anyway", true)) return;
            if (!WaitForClosed(() => chosen.Where(r => Engine.BackupBlocked(r.Plan))
                                           .Select(r => r.Id == "bonjourr" || r.Id.StartsWith("browser-") ? r.Name + " (close your browser)" : r.Name).ToList(),
                               "These keep their data in a database that can't be copied while they're open:")) return;
            await Work("Backing up...", async log =>
            {
                // Plans are made again so nothing that changed since the last refresh is missed.
                var defs = chosen.Select(r => r.Def).ToList();
                string folder = settings.BackupFolder;
                var r2 = await Task.Run(() => engine.Backup(defs.Select(engine.MakePlan).Where(p => p.Found).ToList(), folder, log));
                ShowResult(r2, "Backed up");
                StatusText.Text = $"Saved {Path.GetFileName(r2.File)} ({Fmt.Size(new FileInfo(r2.File).Length)})";
                restoreFile = null; // the Restore tab goes back to the newest ones
            });
            await Reload(StatusText.Text);
        }

        async Task RunRestore(List<AppRow> chosen)
        {
            bool firewall = chosen.Any(r => r.Saved.Parts.Any(p => p.Kind == "firewall"));
            string names = string.Join(", ", chosen.Select(r => r.Name));
            var newerHere = chosen.Where(r => r.Sync == SyncState.PcNewer || r.Sync == SyncState.Conflict).Select(r => r.Name).ToList();
            if (!Dialogs.Confirm(this, "Restore settings",
                $"This replaces the current settings of: {names}.\r\n\r\nThe current ones are saved to a separate backup first." +
                (newerHere.Count > 0 ? $"\r\n\r\nThis PC has changes that aren't in the backup for: {string.Join(", ", newerHere)}." : "") +
                (firewall ? "\r\n\r\nAll firewall rules on this PC are replaced by the ones in the backup." : ""), "Restore", firewall || newerHere.Count > 0)) return;
            if (!WaitForClosed(() => chosen.SelectMany(r => engine.RestoreBlockers(r.Saved)).Distinct().ToList(),
                               "These would overwrite the restored settings when they close:")) return;

            await Work("Restoring...", async log =>
            {
                var files = chosen.ToDictionary(r => r.Id, r => r.File);
                // On a new PC the usual backup folder may be on a drive that isn't there.
                string folder = Directory.Exists(settings.BackupFolder) ? settings.BackupFolder : Path.GetDirectoryName(chosen[0].File);
                var r2 = await Task.Run(() => engine.Restore(files, folder, log));

                // Apps the user added on the old PC come along.
                foreach (var def in chosen.Select(r => r.Saved.Custom).Where(d => d != null && settings.CustomApps.All(c => c.id != d.id)))
                    settings.CustomApps.Add(def);
                Save();
                ShowResult(r2, "Restored");
                if (r2.SafetyFile != null) Log("To go back, restore " + Path.GetFileName(r2.SafetyFile) + ".", "Text", true);
                StatusText.Text = "Restore finished.";
                foreach (var page in r2.Apps.Select(a => a.Open).Where(p => p != null))
                    if (Dialogs.Confirm(this, page.Title, "Some things have to be added again by hand, like extensions. Open the page that lists them now?", "Open", false, "Later"))
                        Process.Start(new ProcessStartInfo(page.Exe, page.Args) { UseShellExecute = false });
            });
            await Reload(StatusText.Text);
        }

        async Task Work(string title, Func<Action<string>, Task> work)
        {
            LogPanel.Children.Clear();
            SetBusy(true, title);
            Action<string> log = s => Dispatcher.BeginInvoke(new Action(() => { if (busy) StatusText.Text = s; }));
            try { await work(log); }
            catch (Exception ex)
            {
                StatusText.Text = "";
                Log(ex.Message, "Danger", true);
            }
            finally { SetBusy(false); }
        }
    }
}
