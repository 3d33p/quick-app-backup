using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using QuickAppBackup.Core;

namespace QuickAppBackup.UI
{
    /// <summary>Small themed dialogs built in code, so they follow light/dark mode.</summary>
    public static class Dialogs
    {
        static Window NewWindow(Window owner, string title)
        {
            var w = new Window
            {
                Title = title,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 13,
            };
            if (owner != null && owner.IsLoaded) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.SetResourceReference(Control.BackgroundProperty, "WindowBg");
            w.SetResourceReference(Control.ForegroundProperty, "Text");
            ThemeManager.Attach(w);
            return w;
        }

        static TextBlock Text(string text, bool sub = false, double bottom = 5)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Margin = new Thickness(0, 0, 0, bottom), HorizontalAlignment = HorizontalAlignment.Left };
            if (sub) t.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
            return t;
        }

        static StackPanel Buttons(string okText, bool danger, string cancelText, Action ok)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var b = new Button { Content = okText, IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, cancelText == null ? 0 : 8, 0) };
            b.SetResourceReference(FrameworkElement.StyleProperty, danger ? "DangerButton" : "AccentButton");
            b.Click += (s, e) => ok();
            row.Children.Add(b);
            if (cancelText != null) row.Children.Add(new Button { Content = cancelText, IsCancel = true, MinWidth = 96, Margin = new Thickness(0) });
            return row;
        }

        public static bool Confirm(Window owner, string title, string text, string okText = "OK", bool danger = false, string cancelText = "Cancel")
        {
            var w = NewWindow(owner, title);
            var panel = new StackPanel { Margin = new Thickness(22), MinWidth = 340 };
            panel.Children.Add(Text(text));
            panel.Children.Add(Buttons(okText, danger, cancelText, () => w.DialogResult = true));
            w.Content = panel;
            return w.ShowDialog() == true;
        }

        public static void Info(Window owner, string title, string text, bool danger = false) =>
            Confirm(owner, title, text, "OK", danger, null);

        public static string PickFolder(Window owner, string title, string start)
        {
            try { return FolderPicker.Show(new WindowInteropHelper(owner).Handle, title, start); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException) { /* use the old one */ }
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = title, SelectedPath = start ?? "", ShowNewFolderButton = true })
                return d.ShowDialog(new Handle(owner)) == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        public static string PickFile(Window owner, string title, string filter, string start)
        {
            var d = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter };
            if (!string.IsNullOrEmpty(start) && System.IO.Directory.Exists(start)) d.InitialDirectory = start;
            return d.ShowDialog(owner) == true ? d.FileName : null;
        }

        sealed class Handle : System.Windows.Forms.IWin32Window
        {
            readonly IntPtr h;
            public Handle(Window w) { h = new WindowInteropHelper(w).Handle; }
            IntPtr System.Windows.Forms.IWin32Window.Handle => h;
        }

        /// <summary>Adds or edits an app of the user's own. Returns null if cancelled.</summary>
        public static AppDef EditApp(Window owner, AppDef existing)
        {
            var w = NewWindow(owner, existing == null ? "Add app" : "Edit app");
            var panel = new StackPanel { Margin = new Thickness(22), Width = 500 };

            TextBox Box(string label, string value, string hint, bool lines = false)
            {
                panel.Children.Add(Text(label));
                var box = new TextBox { Text = value ?? "", Margin = new Thickness(0, 0, 0, hint == null ? 14 : 4) };
                if (lines)
                {
                    box.AcceptsReturn = true;
                    box.Height = 110;
                    box.VerticalContentAlignment = VerticalAlignment.Stretch;
                    box.TextWrapping = TextWrapping.NoWrap;
                    box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                    box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }
                panel.Children.Add(box);
                if (hint != null) panel.Children.Add(Text(hint, true, 14));
                return box;
            }

            var items = existing?.items;
            var name = Box("Name", existing?.name, null);
            var paths = Box("What to save (one per line)", items == null ? "" : string.Join("\r\n", items.Select(i => i.path)),
                            @"Folders, files, or registry keys like HKEY_CURRENT_USER\Software\SomeApp.", true);

            void AddLine(string p)
            {
                if (p == null) return;
                string t = paths.Text.TrimEnd();
                paths.Text = (t.Length > 0 ? t + "\r\n" : "") + Folders.Tokenize(p, null);
            }
            var pick = new StackPanel { Orientation = Orientation.Horizontal };
            var addFolder = new Button { Content = "Add folder..." };
            addFolder.Click += (s, e) => AddLine(PickFolder(w, "Choose a settings folder", Folders.Known["%APPDATA%"]));
            var addFile = new Button { Content = "Add file..." };
            addFile.Click += (s, e) => AddLine(PickFile(w, "Choose a settings file", "All files|*.*", Folders.Known["%APPDATA%"]));
            pick.Children.Add(addFolder);
            pick.Children.Add(addFile);
            panel.Children.Insert(panel.Children.Count - 1, pick);

            var exclude = Box("Leave out (optional)", string.Join(", ", items?.FirstOrDefault(i => i.exclude != null)?.exclude ?? Enumerable.Empty<string>().ToList()),
                              "File or folder names, separated by commas. * works: Cache, logs, *.tmp");
            var process = Box("Close before restoring (optional)", string.Join(", ", existing?.processes ?? Enumerable.Empty<string>().ToList()),
                              "Program name as shown in Task Manager's Details tab, like notepad++.exe");
            var error = Text("", false, 0);
            error.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            panel.Children.Add(error);

            AppDef result = null;
            panel.Children.Add(Buttons("Save", false, "Cancel", () =>
            {
                string[] Split(string s) => s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                var list = paths.Text.Split('\n').Select(l => l.Trim().Trim('"')).Where(l => l.Length > 0).ToList();
                if (name.Text.Trim().Length == 0) { error.Text = "Give the app a name."; return; }
                if (list.Count == 0) { error.Text = "Add at least one folder, file or registry key."; return; }
                var ex = Split(exclude.Text).ToList();
                var def = new AppDef
                {
                    id = existing?.id ?? "custom-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                    name = name.Text.Trim(), custom = true,
                    processes = Split(process.Text).Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Substring(0, p.Length - 4) : p).ToList(),
                    items = new System.Collections.Generic.List<ItemDef>(),
                };
                foreach (var line in list)
                {
                    string l = line.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ? @"HKEY_CURRENT_USER\" + line.Substring(5)
                             : line.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase) ? @"HKEY_LOCAL_MACHINE\" + line.Substring(5) : line;
                    bool reg = l.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase);
                    string real = reg ? null : Folders.Expand(l, null);
                    if (!reg && (real == null || !System.IO.Path.IsPathRooted(real))) { error.Text = "This isn't a full path: " + line; return; }
                    if (!reg && real.TrimEnd('\\').Length < 3) { error.Text = "Pick a folder, not a whole drive."; return; }
                    if (!reg && !System.IO.File.Exists(real) && !System.IO.Directory.Exists(real)) { error.Text = "This doesn't exist: " + line; return; }
                    if (reg && l.Trim('\\').Split('\\').Length < 3) { error.Text = "Pick a more specific registry key than " + line; return; }
                    def.items.Add(new ItemDef
                    {
                        kind = reg ? "registry" : System.IO.File.Exists(real) ? "file" : "folder",
                        path = reg ? l.TrimEnd('\\') : Folders.Tokenize(real.TrimEnd('\\'), null),
                        exclude = reg || ex.Count == 0 ? null : ex,
                    });
                }
                result = def;
                w.DialogResult = true;
            }));
            w.Content = panel;
            w.Loaded += (s, e) => name.Focus();
            w.ShowDialog();
            return result;
        }
    }
}
