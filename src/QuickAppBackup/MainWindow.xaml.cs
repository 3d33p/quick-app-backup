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
using System.Windows.Threading;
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
        /// <summary>From another PC, and tied to that PC's hardware or identity. Never suggested.</summary>
        public bool PcTied;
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
            Newest = b;
            if (b != null)
            {
                Backup = $"Backed up {b.Created:d MMM yyyy, HH:mm}" + (b.Mine ? "" : b.ThisPc ? ", before Windows was reinstalled" : " on " + b.Machine);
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

        /// <summary>There's something to look at when clicking the state.</summary>
        public bool CanShowChanges => Plan != null && Plan.Found && Newest != null &&
            (Sync == SyncState.PcNewer || Sync == SyncState.BackupNewer || Sync == SyncState.Conflict || Sync == SyncState.NoFingerprint);
        public string StateTip => CanShowChanges ? "Click to see what's different" : null;
        /// <summary>The backup it was compared with.</summary>
        public BackupInfo Newest;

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
        AppCloser closer = new AppCloser();
        /// <summary>Set while ticks come from a suggestion, so they aren't saved as the user's own choice.</summary>
        bool suggesting;
        /// <summary>The tab the rows in the list belong to.</summary>
        string rowsTab;
        /// <summary>The scheduled task as Windows has it, or null. Read when the Schedule tab loads.</summary>
        ScheduledTask.Info task;
        List<ScheduleRun> runs = new List<ScheduleRun>();
        bool loadingSchedule;
        DispatcherTimer runWatch;
        static readonly string ExePath = Process.GetCurrentProcess().MainModule.FileName;
        /// <summary>The PCs with backups in the folder, and the one the Restore tab takes them from. "" is any PC, null not chosen yet.</summary>
        List<PcInfo> pcs = new List<PcInfo>();
        string restoreFrom;
        bool fillingFrom;

        bool Restoring => TabRestore.IsChecked == true;
        bool Scheduling => TabSchedule.IsChecked == true;
        string Tab => Restoring ? "restore" : Scheduling ? "schedule" : "backup";
        /// <summary>The task starts the exe from a place it isn't any more.</summary>
        bool TaskMoved => task != null && !string.Equals(task.Command, ExePath, StringComparison.OrdinalIgnoreCase);
        AppRow Selected => AppList.SelectedItem as AppRow;

        public MainWindow()
        {
            engine = new Engine(settings);
            InitializeComponent();
            FitToScreen();
            FillSchedule();
            ThemeManager.Attach(this);
            AppList.ItemsSource = rows;
            System.Windows.Data.CollectionViewSource.GetDefaultView(rows).Filter = o => Matches((AppRow)o);
            PreviewKeyDown += async (s, e) =>
            {
                if (e.Key == Key.F5) { e.Handled = true; await Reload(); }
                else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SearchBox.Focus(); SearchBox.SelectAll(); }
                else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { e.Handled = true; SearchBox.Clear(); }
            };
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
                if (busy)
                {
                    e.Cancel = true;
                    StatusText.Text = "Please wait until this is finished.";
                    return;
                }
                settings.WindowMaximized = WindowState == WindowState.Maximized;
                var size = RestoreBounds; // the size when not maximized or minimized
                if (!size.IsEmpty) { settings.WindowWidth = Math.Round(size.Width); settings.WindowHeight = Math.Round(size.Height); }
                Save();
            };
        }

        /// <summary>Uses the last size, or the default one for a large monitor. Makes it smaller on a monitor where it doesn't fit. Windows opens on the one with the mouse.</summary>
        void FitToScreen()
        {
            if (settings.WindowWidth > 0 && settings.WindowHeight > 0) { Width = settings.WindowWidth; Height = settings.WindowHeight; }
            if (settings.WindowMaximized) WindowState = WindowState.Maximized;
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
                string tab = Tab;
                if (rowsTab != tab) { rows.Clear(); UpdateUi(); }
                rowsTab = tab;
                bool schedule = Scheduling;
                if (schedule)
                {
                    task = await Task.Run(() => ScheduledTask.Read());
                    runs = SettingsStore.LoadRuns();
                }
                var list = Restoring ? await LoadBackup() : await Task.Run(() => ScanApps(schedule));
                rows.Clear();
                // What can be backed up or restored first, then the rest. Each part alphabetically.
                foreach (var r in list.OrderBy(r => !r.Available).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    r.PropertyChanged += Row_Changed;
                    rows.Add(r);
                }
                AppList.SelectedItem = rows.FirstOrDefault(r => r.Id == keep);
                if (schedule) ShowRuns();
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

        /// <param name="schedule">For the Schedule tab, which has its own ticks.</param>
        List<AppRow> ScanApps(bool schedule)
        {
            var apps = engine.AllApps();
            var list = new AppRow[apps.Count];
            // Only this PC's own backups. Another PC that saves to the same folder keeps its own settings, and its
            // backups are on the Restore tab.
            var last = Engine.LastBackups(settings.BackupFolder, pc: Engine.PcName);
            var mine = Engine.LastBackups(settings.BackupFolder, true);
            pcs = Engine.Pcs(settings.BackupFolder);
            Parallel.For(0, apps.Count, i =>
            {
                string id = apps[i].id;
                last.TryGetValue(id, out var b);
                mine.TryGetValue(id, out var own);
                try
                {
                    list[i] = BackupRow(engine.MakePlan(apps[i]), schedule);
                    list[i].SetBackup(b, engine.Compare(list[i].Plan, b, own));
                    // Saving these would turn this PC's settings into the newest backup and hide the one worth restoring.
                    // A scheduled run skips them by itself, so the Schedule tab keeps its ticks.
                    if (!schedule && (list[i].Sync == SyncState.BackupNewer || list[i].Sync == SyncState.Conflict)) list[i].Checked = false;
                }
                catch (Exception ex) { list[i] = new AppRow { Id = apps[i].id, Name = apps[i].name, Def = apps[i], Detail = ex.Message, Level = "Danger" }; }
            });
            return list.ToList();
        }

        AppRow BackupRow(Plan plan, bool schedule = false)
        {
            var row = new AppRow
            {
                Id = plan.App.id, Name = plan.App.name, Def = plan.App, Plan = plan, Available = plan.Found,
                Size = plan.Found && plan.Bytes > 0 ? Fmt.Size(plan.Bytes) : "",
            };
            row.SetLocations(Engine.Locations(plan));
            var unticked = schedule ? settings.Schedule.Unticked : settings.Unticked;
            row.Checked = plan.Found && !unticked.Contains(row.Id) && (plan.OpenKeys.Count == 0 || settings.SaveOpenKeys);
            if (schedule && plan.App.items.Any(i => i.kind == "firewall"))
            {
                row.Available = row.Checked = false;
                row.Detail = "Needs administrator permission, so it can only be backed up by hand.";
                return row;
            }
            if (plan.NeedsExport != null)
            {
                row.Detail = $"Needs a file only the app can make. In {row.Name}, use {plan.NeedsExport}, save to Documents, then refresh.";
                row.Level = "Warning";
            }
            else if (!plan.Found) row.Detail = plan.App.exe != null && plan.InstallDir == null ? "Not found. Use Set folder if it's installed." : "Nothing to save on this PC.";
            else if (plan.OpenKeys.Count > 0)
            {
                row.Detail = "Includes private keys without a passphrase: " + string.Join(", ", plan.OpenKeys);
                if (!settings.SaveOpenKeys) row.Level = "Warning";
            }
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
            string file = restoreFile, folder = settings.BackupFolder;
            pcs = await Task.Run(() => Engine.Pcs(folder));
            // This PC's own backups by default, or every PC's on a PC that has none yet.
            if (restoreFrom == null || restoreFrom != "" && !pcs.Any(p => string.Equals(p.Name, restoreFrom, StringComparison.OrdinalIgnoreCase)))
                restoreFrom = pcs.Any(p => p.This) ? Engine.PcName : "";
            FillFrom();
            string from = restoreFrom == "" ? null : restoreFrom;
            var list = await Task.Run(() =>
            {
                var found = file != null ? Engine.Infos(Engine.ReadManifest(file), file)
                    : Engine.LastBackups(folder, pc: from).Values.ToList();
                var mine = Engine.LastBackups(settings.BackupFolder, true);
                return found.AsParallel().AsOrdered().Select(b => RestoreRow(b, mine.TryGetValue(b.App.Id, out var own) ? own : null)).ToList();
            });
            int files = list.Select(r => r.File).Distinct().Count();
            SideInfo.Text = list.Count == 0 ? "" : file == null
                ? $"Taken from {files} {(files == 1 ? "backup" : "backups")} in {settings.BackupFolder}" + (from == null ? "." : $", made on {from}.")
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
                if (def == null) state = SyncState.Missing;
                else { row.Plan = engine.MakePlan(def); state = engine.Compare(row.Plan, b, mine); }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            row.SetBackup(b, state);
            string tied = b.ThisPc ? null : engine.FindApp(a)?.pcSpecific;
            bool firewall = a.Parts.Any(p => p.Kind == "firewall");
            // With a file picked by hand, the user wants what's in it. Firewall rules replace everything, so they're always a deliberate choice.
            row.Checked = !firewall && (row.SuggestRestore || restoreFile != null && state != SyncState.Same);
            if (tied != null)
            {
                row.PcTied = true;
                row.Checked = false;
                row.Detail = $"Set up for {b.Machine}, including {tied}. Only restore it here if this PC is meant to replace that one.";
                row.Level = "Warning";
            }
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
                var list = Scheduling ? settings.Schedule.Unticked : settings.Unticked;
                list.Remove(r.Id);
                if (!r.Checked) list.Add(r.Id);
                Save();
                // Asked after the click is handled, so taking the tick away again works.
                if (Scheduling && r.Checked && r.Plan?.OpenKeys.Count > 0 && !settings.SaveOpenKeys)
                    Dispatcher.BeginInvoke(new Action(() => { if (!AllowOpenKeys(new[] { r })) r.Checked = false; }));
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
            bool restore = Restoring, schedule = Scheduling;
            int n = rows.Count(r => r.Checked && r.Available);
            var vis = restore ? Visibility.Collapsed : Visibility.Visible;

            SideTitle.Text = restore ? "Restore from" : schedule ? "Back up to" : "Save to";
            SchedulePanel.Visibility = schedule ? Visibility.Visible : Visibility.Collapsed;
            PathBox.Text = restore ? restoreFile ?? "Newest backup of each app" : settings.BackupFolder ?? "";
            BtnNewest.Visibility = restore && restoreFile != null ? Visibility.Visible : Visibility.Collapsed;
            CmbFrom.Visibility = restore && restoreFile == null && pcs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            BtnBrowse.Content = restore ? "Choose file..." : "Change...";
            BtnGo.Content = restore ? (n == 1 ? "Restore 1 app" : $"Restore {n} apps") : (n == 1 ? "Back up 1 app" : $"Back up {n} apps");
            int hidden = rows.Count(r => r.Checked && r.Available && !Matches(r));
            if (hidden > 0) BtnGo.Content += $" ({hidden} hidden by the search)";
            bool turnOff = schedule && task != null && !TaskMoved;
            if (schedule) BtnGo.Content = turnOff ? "Turn off schedule" : task != null ? "Update schedule" : n == 1 ? "Turn on schedule for 1 app" : $"Turn on schedule for {n} apps";
            BtnGo.Style = (Style)FindResource(turnOff ? "DangerButton" : "AccentButton");
            BtnCleanUp.Visibility = vis;
            BtnUndo.Visibility = restore && engine.UndoFile != null ? Visibility.Visible : Visibility.Collapsed;
            if (schedule) SideInfo.Text = "Windows Task Scheduler starts the backup, so nothing runs in the background in between. It runs while you're signed in, " +
                "and as soon as it can if the PC was off or asleep. Apps that are open with a database, and apps with a newer backup from another PC, are skipped and tried next time.";
            else if (!restore) SideInfo.Text = "Everything goes into one zip file. It can contain private data such as SSH keys, your Syncthing key and ShareX logins, so keep it somewhere safe.";
            SideWarning.Text = !restore && OnSystemDrive(settings.BackupFolder)
                ? "This folder is on your Windows drive. A clean install will erase it, so copy the backup somewhere else or change the folder." : "";
            if (schedule)
            {
                string w = TaskMoved ? $"Windows starts the backup from {task.Command}, but this copy of the app is in {Path.GetDirectoryName(ExePath)}. Click Update schedule to use this one."
                    : task == null && settings.Schedule.On ? "The schedule was on, but isn't set up on this Windows installation. Turn it on again." : "";
                SideWarning.Text = string.Join("\r\n\r\n", new[] { w, SideWarning.Text }.Where(t => t.Length > 0));
                UpdateScheduleState();
            }

            if (!busy) ShowEmpty(restore && rows.Count == 0 ? $"No backups in {settings.BackupFolder}. Use Choose file, or set the folder with your backups on the Back up tab." : null);
            else ShowEmpty(rows.Count > 0 ? null : restore ? "Reading backup..." : "Looking for your apps...");

            if (!busy && rows.Count > 0 && !rows.Any(Matches)) ShowEmpty("No app matches the search.");

            var sel = restore ? null : Selected;
            BtnChanges.Visibility = Selected?.CanShowChanges == true ? Visibility.Visible : Visibility.Collapsed;
            BtnAdd.Visibility = vis;
            BtnEdit.Visibility = BtnRemove.Visibility = sel?.Def?.custom == true ? Visibility.Visible : Visibility.Collapsed;
            BtnExport.Visibility = sel?.Def?.items.Any(i => i.kind == "export") == true ? Visibility.Visible : Visibility.Collapsed;
            BtnFolder.Visibility = (restore ? Selected?.Saved?.Exe : sel?.Def?.exe) != null ? Visibility.Visible : Visibility.Collapsed;
            BtnRunNow.Visibility = task != null && !TaskMoved ? Visibility.Visible : Visibility.Collapsed;

            foreach (var b in new UIElement[] { BtnRefresh, TabBackup, TabRestore, BtnAll, BtnNone, BtnAdd, BtnEdit, BtnRemove, BtnExport, BtnFolder, BtnBrowse, BtnNewest, BtnTipSelect, BtnTipRestore, BtnCleanUp, BtnUndo, BtnChanges, TabSchedule, CmbDay, CmbTime, ChkChanged, ChkNotify, BtnRunNow })
                b.IsEnabled = !busy;
            AppList.Tag = !busy; // the list can still be read and scrolled while busy, only its checkboxes are locked
            BtnGo.IsEnabled = !busy && (n > 0 || turnOff);
            if (schedule) TipBar.Visibility = Visibility.Collapsed;
            else if (!busy) UpdateTip();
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
            // A new PC, or one with a new name: its settings are probably defaults, and the real ones are in another PC's backups.
            var others = pcs.Where(p => !p.This).Select(p => p.Name).ToList();
            bool newPc = !Restoring && others.Count > 0 && !pcs.Any(p => p.This);
            if (newPc)
                say.Insert(0, $"This PC has no backups yet, but {string.Join(" and ", others)} {(others.Count == 1 ? "has" : "have")}. If it's new or was renamed, restore first.");
            TipText.Text = string.Join(" ", say);
            TipBar.Visibility = say.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            int pick = rows.Count(Suggested);
            BtnTipSelect.Content = Restoring ? "Select what to restore" : "Select what to back up";
            BtnTipSelect.Visibility = pick > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnTipRestore.Visibility = !Restoring && (newer + both > 0 || newPc) ? Visibility.Visible : Visibility.Collapsed;
        }

        bool Suggested(AppRow r) => r.Available && (Restoring ? r.SuggestRestore && !r.PcTied && r.Saved.Parts.All(p => p.Kind != "firewall") : r.SuggestBackup && (r.Plan.OpenKeys.Count == 0 || settings.SaveOpenKeys));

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

        // ------------------------------------------------------------------ search

        bool Matches(AppRow r) => SearchBox.Text.Trim().Split(' ').All(w => r.Name.IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0);

        void Search_Changed(object sender, TextChangedEventArgs e)
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Data.CollectionViewSource.GetDefaultView(rows).Refresh();
            UpdateUi();
        }

        // ------------------------------------------------------------------ what's different

        async void Changes_Click(object sender, RoutedEventArgs e) => await ShowChanges(Selected);

        async void State_Click(object sender, MouseButtonEventArgs e) => await ShowChanges((sender as FrameworkElement)?.DataContext as AppRow);

        async Task ShowChanges(AppRow row)
        {
            if (busy || row == null || !row.CanShowChanges) return;
            List<Change> changes = null;
            string error = null, status = StatusText.Text;
            SetBusy(true, "Comparing " + row.Name + "...");
            try { changes = await Task.Run(() => Engine.Changes(engine.MakePlan(row.Plan.App), row.Newest)); }
            catch (Exception ex) { error = ex.Message; }
            finally { SetBusy(false, status); }
            if (error != null) Dialogs.Info(this, "Couldn't compare", error);
            else Dialogs.Changes(this, row.Name, $"{row.Newest.Created:d MMM yyyy, HH:mm}", changes);
        }

        // ------------------------------------------------------------------ cleaning up and undoing

        async void CleanUp_Click(object sender, RoutedEventArgs e)
        {
            var c = Dialogs.CleanUp(this, settings.BackupFolder, settings.KeepBackups);
            if (c == null) return;
            settings.KeepBackups = c.Always ? c.Keep : 0;
            Save();
            if (c.Files.Count == 0) return;
            await Work("Cleaning up...", async log =>
            {
                await Task.Run(() => Cleanup.Recycle(c.Files.Select(f => f.FullName)));
                Log($"Moved {c.Files.Count} old {(c.Files.Count == 1 ? "file" : "files")} to the Recycle Bin.", "Text", true);
                StatusText.Text = "Cleaned up.";
            });
            await Reload(StatusText.Text);
        }

        async void Undo_Click(object sender, RoutedEventArgs e)
        {
            string file = engine.UndoFile;
            if (file == null) { UpdateUi(); return; }
            List<BackupInfo> saved;
            try { saved = Engine.Infos(Engine.ReadManifest(file), file); }
            catch (Exception ex) { Dialogs.Info(this, "Couldn't open the file", ex.Message, true); return; }
            if (!Dialogs.Confirm(this, "Undo last restore",
                $"This brings back the settings from before the restore on {saved[0].Created:d MMM yyyy, HH:mm} for: {string.Join(", ", saved.Select(b => b.App.Name).OrderBy(n => n))}.\r\n\r\n" +
                "Anything changed since then in these apps is replaced. Apps that had no settings before the restore stay as they are, and so do firewall rules and extensions.", "Undo")) return;
            await DoRestore(saved, "Undone for");
        }

        void FillFrom()
        {
            fillingFrom = true;
            CmbFrom.Items.Clear();
            CmbFrom.Items.Add(new ComboBoxItem { Content = "Newest of each app, from any PC", Tag = "" });
            foreach (var p in pcs)
                CmbFrom.Items.Add(new ComboBoxItem { Content = $"{p.Name}{(p.This ? " (this PC)" : "")}, last backup {p.LastUtc.ToLocalTime():d MMM yyyy}", Tag = p.Name });
            CmbFrom.SelectedItem = CmbFrom.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals((string)i.Tag, restoreFrom, StringComparison.OrdinalIgnoreCase));
            fillingFrom = false;
        }

        async void From_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (fillingFrom || !(CmbFrom.SelectedItem is ComboBoxItem item)) return;
            restoreFrom = (string)item.Tag;
            await Reload();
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

        void All_Click(object sender, RoutedEventArgs e) { foreach (var r in rows.Where(r => r.Available && Matches(r))) r.Checked = true; }
        void None_Click(object sender, RoutedEventArgs e) { foreach (var r in rows.Where(Matches)) r.Checked = false; }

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
            if (Scheduling) { await RunSchedule(); return; }
            var chosen = rows.Where(r => r.Checked && r.Available).ToList();
            if (chosen.Count == 0) return;
            if (Restoring) await RunRestore(chosen); else await RunBackup(chosen);
        }

        // ------------------------------------------------------------------ schedule

        static readonly DayOfWeek[] Week = { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

        void FillSchedule()
        {
            loadingSchedule = true;
            var s = settings.Schedule;
            CmbDay.Items.Add("Every day");
            foreach (var d in Week) CmbDay.Items.Add("Every " + d);
            CmbDay.SelectedIndex = s.Day < 0 ? 0 : Array.IndexOf(Week, (DayOfWeek)s.Day) + 1;
            for (int i = 0; i < 48; i++) CmbTime.Items.Add($"{i / 2:00}:{i % 2 * 30:00}");
            CmbTime.SelectedIndex = Math.Max(0, Math.Min(47, s.Hour * 2 + s.Minute / 30));
            ChkChanged.IsChecked = s.OnlyChanged;
            ChkNotify.IsChecked = s.Notify;
            loadingSchedule = false;
        }

        async void ScheduleWhen_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (loadingSchedule || CmbDay.SelectedIndex < 0 || CmbTime.SelectedIndex < 0) return;
            var s = settings.Schedule;
            s.Day = CmbDay.SelectedIndex == 0 ? -1 : (int)Week[CmbDay.SelectedIndex - 1];
            s.Hour = CmbTime.SelectedIndex / 2;
            s.Minute = CmbTime.SelectedIndex % 2 * 30;
            Save();
            // Windows keeps the time, so a schedule that's on is changed right away.
            if (task != null && !TaskMoved) await InstallTask("Schedule changed to " + ScheduledTask.When(s) + ".");
            else UpdateUi();
        }

        /// <summary>These are read at every run, so the task itself stays as it is.</summary>
        void ScheduleOption_Click(object sender, RoutedEventArgs e)
        {
            settings.Schedule.OnlyChanged = ChkChanged.IsChecked == true;
            settings.Schedule.Notify = ChkNotify.IsChecked == true;
            Save();
        }

        async Task RunSchedule()
        {
            if (task != null && !TaskMoved)
            {
                if (!Dialogs.Confirm(this, "Turn off the schedule", "Windows stops backing up your apps by itself. Your backups stay where they are.", "Turn off", true)) return;
                SetBusy(true, "Turning off the schedule...");
                try
                {
                    await Task.Run(() => ScheduledTask.Remove());
                    task = null;
                    settings.Schedule.On = false;
                    Save();
                    StatusText.Text = "The schedule is off.";
                }
                catch (Exception ex) { Dialogs.Info(this, "Couldn't turn off the schedule", ex.Message, true); }
                finally { SetBusy(false); }
                return;
            }
            if (!AllowOpenKeys(rows.Where(r => r.Checked && r.Available))) return;
            await InstallTask($"Backing up {ScheduledTask.When(settings.Schedule)}.");
        }

        async Task InstallTask(string done)
        {
            SetBusy(true, "Saving the schedule...");
            try
            {
                var s = settings.Schedule;
                await Task.Run(() => ScheduledTask.Install(s, ExePath));
                task = await Task.Run(() => ScheduledTask.Read());
                if (task == null) throw new IOException("Windows didn't keep the task.");
                s.On = true;
                Save();
                StatusText.Text = done;
            }
            catch (Exception ex) { Dialogs.Info(this, "Couldn't set up the schedule", ex.Message, true); }
            finally { SetBusy(false); }
        }

        void UpdateScheduleState()
        {
            var s = settings.Schedule;
            ScheduleState.Text = task == null ? "Off" : TaskMoved ? "On, but for another copy of the app"
                : !task.Enabled ? "Turned off in Task Scheduler. Turn it on there, or turn the schedule off and on here."
                : $"On. Next backup {ScheduledTask.NextRun(s, DateTime.Now):ddd d MMM, HH:mm}.";
            ScheduleState.SetResourceReference(TextBlock.ForegroundProperty, task == null ? "SubText" : task.Enabled && !TaskMoved ? "Good" : "Warning");
            var last = runs.LastOrDefault();
            ScheduleLast.Text = last == null ? (task == null ? "" : "It hasn't run yet.") : $"Last run {last.LocalTime():ddd d MMM, HH:mm}. {last.Summary}";
        }

        /// <summary>The last scheduled backups, newest first, where the log of a backup would be.</summary>
        void ShowRuns()
        {
            LogPanel.Children.Clear();
            if (runs.Count == 0) return;
            Log("Last scheduled backups", "Text", true);
            foreach (var r in Enumerable.Reverse(runs).Take(10))
            {
                Log($"{r.LocalTime():ddd d MMM, HH:mm}  {r.Summary}", r.Result == ScheduleRun.Failed ? "Danger" : r.Result == ScheduleRun.Warning ? "Warning" : "Text", true);
                foreach (var p in r.Problems.Take(6)) Log(p, "Warning");
                foreach (var p in r.Skipped.Take(6)) Log(p);
            }
            LogScroll.ScrollToTop();
        }

        void RunNow_Click(object sender, RoutedEventArgs e)
        {
            string before = runs.LastOrDefault()?.TimeUtc;
            try { ScheduledTask.RunNow(); }
            catch (Exception ex) { Dialogs.Info(this, "Couldn't start it", ex.Message, true); return; }
            StatusText.Text = "Backing up in the background. The result shows here when it's done.";
            runWatch?.Stop();
            var started = DateTime.UtcNow;
            runWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            runWatch.Tick += async (s, a) =>
            {
                var now = SettingsStore.LoadRuns();
                bool finished = now.LastOrDefault()?.TimeUtc != before;
                if (!finished && DateTime.UtcNow - started < TimeSpan.FromMinutes(30)) return;
                if (busy) return; // tried again on the next tick
                runWatch.Stop();
                if (finished && Scheduling) await Reload("Scheduled backup finished. " + now.Last().Summary);
            };
            runWatch.Start();
        }

        void Tasks_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo("taskschd.msc") { UseShellExecute = true }); }
            catch (Exception ex) { Dialogs.Info(this, "Couldn't open Task Scheduler", ex.Message); }
        }

        /// <summary>Asks once before private keys without a passphrase go into a backup.</summary>
        bool AllowOpenKeys(IEnumerable<AppRow> chosen)
        {
            var open = chosen.Where(r => r.Plan != null).SelectMany(r => r.Plan.OpenKeys).ToList();
            if (open.Count == 0 || settings.SaveOpenKeys) return true;
            if (!Dialogs.Confirm(this, "Private keys without a passphrase",
                $"These SSH keys have no passphrase:\r\n\r\n{string.Join("\r\n", open)}\r\n\r\n" +
                $"The backup isn't encrypted, so anyone who can open it can use them to sign in as you. It's saved to {settings.BackupFolder}. Think twice if that folder is synced to the cloud or shared.\r\n\r\n" +
                "To protect a key first, run ssh-keygen -p -f with the path of the key and choose a passphrase. You won't be asked this again.", "Save them anyway", true)) return false;
            settings.SaveOpenKeys = true;
            Save();
            return true;
        }

        /// <summary>Gets programs out of the way, by the app or by the user. Returns false if the user cancels.</summary>
        async Task<bool> WaitForClosed(Func<List<string>> blockers, string why)
        {
            closer = new AppCloser();
            while (true)
            {
                List<string> list;
                SetBusy(true, "Checking for open apps..."); // also keeps a second click from starting this twice
                try { list = await Task.Run(blockers); } finally { SetBusy(false, ""); }
                if (list.Count == 0) return true;
                int choice = Dialogs.Choose(this, "Close these first",
                    $"{why}\r\n\r\n{string.Join("\r\n", list)}\r\n\r\nThe app can close them and start them again afterwards. Save your work in them first.",
                    "Close them for me", "I've closed them");
                if (choice == 0) { ReopenClosed(); return false; }
                if (choice == 2) continue;

                SetBusy(true, "Closing " + string.Join(", ", list) + "...");
                var left = await Task.Run(() => closer.Close(list, 8));
                SetBusy(false, "");
                if (left.Count == 0) continue;
                if (!Dialogs.Confirm(this, "Still running",
                    $"These didn't close:\r\n\r\n{string.Join("\r\n", left)}\r\n\r\nThey may be waiting for you to save something, or only have an icon next to the clock. " +
                    "Ending them loses anything that isn't saved.", "End them", true, "Back")) continue;
                SetBusy(true, "Ending " + string.Join(", ", left) + "...");
                left = await Task.Run(() => closer.Force(left, 8));
                SetBusy(false, "");
                if (left.Count > 0)
                    Dialogs.Info(this, "Couldn't end these", $"{string.Join("\r\n", left)}\r\n\r\nThey probably run as administrator. Please close them yourself, usually from the icon next to the clock.");
            }
        }

        void ReopenClosed()
        {
            var failed = closer.Reopen();
            if (failed.Count > 0) Log("Couldn't start again: " + string.Join(", ", failed), "Warning");
        }

        async Task RunBackup(List<AppRow> chosen)
        {
            var older = chosen.Where(r => r.Sync == SyncState.BackupNewer || r.Sync == SyncState.Conflict).Select(r => r.Name).ToList();
            if (older.Count > 0 && !Dialogs.Confirm(this, "A backup is newer",
                $"There's a backup with settings that aren't on this PC for: {string.Join(", ", older)}.\r\n\r\n" +
                "Backing up now makes this PC's settings the newest. The other backup isn't deleted, but you'd have to pick its file by hand to restore it.", "Back up anyway", true)) return;
            if (!AllowOpenKeys(chosen)) return;
            if (!await WaitForClosed(() => chosen.SelectMany(r => Engine.BackupBlockers(r.Plan)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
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
                if (settings.KeepBackups > 0)
                {
                    var old = await Task.Run(() => Cleanup.Find(folder, settings.KeepBackups));
                    if (old.Count > 0)
                        try
                        {
                            await Task.Run(() => Cleanup.Recycle(old.Select(f => f.FullName)));
                            Log($"Moved {old.Count} old {(old.Count == 1 ? "file" : "files")} to the Recycle Bin.");
                        }
                        catch (IOException ex) { Log(ex.Message, "Warning"); }
                }
            });
            await Reload(StatusText.Text);
            ReopenClosed();
        }

        async Task RunRestore(List<AppRow> chosen)
        {
            bool firewall = chosen.Any(r => r.Saved.Parts.Any(p => p.Kind == "firewall"));
            string names = string.Join(", ", chosen.Select(r => r.Name));
            var newerHere = chosen.Where(r => r.Sync == SyncState.PcNewer || r.Sync == SyncState.Conflict).Select(r => r.Name).ToList();
            var tied = chosen.Where(r => r.PcTied).ToList();
            if (!Dialogs.Confirm(this, "Restore settings",
                $"This replaces the current settings of: {names}.\r\n\r\nThe current ones are saved to a separate backup first." +
                (newerHere.Count > 0 ? $"\r\n\r\nThis PC has changes that aren't in the backup for: {string.Join(", ", newerHere)}." : "") +
                (tied.Count > 0 ? $"\r\n\r\nThese were set up for another PC: {string.Join(", ", tied.Select(r => $"{r.Name} (from {r.Newest.Machine})"))}. Only restore them if this PC replaces that one." : "") +
                (firewall ? "\r\n\r\nAll firewall rules on this PC are replaced by the ones in the backup." : ""), "Restore", firewall || newerHere.Count > 0 || tied.Count > 0)) return;
            await DoRestore(chosen.Select(r => r.Newest).ToList(), "Restored");
        }

        async Task DoRestore(List<BackupInfo> chosen, string verb)
        {
            if (!await WaitForClosed(() => chosen.SelectMany(b => engine.RestoreBlockers(b.App)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                                     "These would overwrite the restored settings when they close:")) return;
            var pages = new List<OpenPage>();
            await Work("Restoring...", async log =>
            {
                var files = chosen.ToDictionary(b => b.App.Id, b => b.File);
                // On a new PC the usual backup folder may be on a drive that isn't there.
                string folder = Directory.Exists(settings.BackupFolder) ? settings.BackupFolder : Path.GetDirectoryName(chosen[0].File);
                var r2 = await Task.Run(() => engine.Restore(files, folder, log));

                // Apps the user added on the old PC come along.
                foreach (var def in chosen.Select(b => b.App.Custom).Where(d => d != null && settings.CustomApps.All(c => c.id != d.id)))
                    settings.CustomApps.Add(def);
                Save();
                ShowResult(r2, verb);
                if (engine.UndoFile != null) Log("If something's wrong, use Undo last restore.", "Text", true);
                StatusText.Text = "Restore finished.";
                pages.AddRange(r2.Apps.Select(a => a.Open).Where(p => p != null));
            });
            await Reload(StatusText.Text);
            ReopenClosed();
            foreach (var page in pages)
                if (Dialogs.Confirm(this, page.Title, "Some things have to be added again by hand, like extensions. Open the page that lists them now?", "Open", false, "Later"))
                    Process.Start(new ProcessStartInfo(page.Exe, page.Args) { UseShellExecute = false });
        }

        async Task Work(string title, Func<Action<string>, Task> work)
        {
            if (!WorkLock.TryEnter(TimeSpan.Zero))
            {
                Dialogs.Info(this, "A scheduled backup is running", "Windows started the scheduled backup. Try again when it's finished. The result shows on the Schedule tab.");
                return;
            }
            try { await DoWork(title, work); }
            finally { WorkLock.Exit(); }
        }

        async Task DoWork(string title, Func<Action<string>, Task> work)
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
