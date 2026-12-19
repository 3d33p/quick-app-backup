using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace QuickAppBackup.Core
{
    /// <summary>Closes programs that are in the way and starts them again afterwards.</summary>
    public sealed class AppCloser
    {
        readonly List<string> closed = new List<string>();

        /// <summary>Asks the programs to close, like clicking their X. Returns the ones that are still running after the wait.</summary>
        public List<string> Close(IEnumerable<string> names, int seconds) => Run(names, seconds, p => { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); });

        /// <summary>Ends the programs without asking them. Anything unsaved in them is lost.</summary>
        public List<string> Force(IEnumerable<string> names, int seconds) => Run(names, seconds, p => p.Kill());

        List<string> Run(IEnumerable<string> names, int seconds, Action<Process> how)
        {
            var list = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var paths = list.ToDictionary(n => n, n => new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var n in list)
                foreach (var p in Mine(n))
                    using (p)
                    {
                        // Programs running as administrator refuse both; the user has to close those.
                        try { string f = p.MainModule.FileName; if (!paths[n].Contains(f, StringComparer.OrdinalIgnoreCase)) paths[n].Add(f); } catch { }
                        try { how(p); } catch { }
                    }
            var wait = Stopwatch.StartNew();
            List<string> left;
            while ((left = list.Where(IsRunning).ToList()).Count > 0 && wait.Elapsed.TotalSeconds < seconds) System.Threading.Thread.Sleep(200);
            foreach (var n in list.Except(left))
                foreach (var f in paths[n])
                    if (!closed.Contains(f, StringComparer.OrdinalIgnoreCase)) closed.Add(f);
            return left;
        }

        /// <summary>Programs whose Windows service has the same name. It doesn't touch the settings, and never closes.</summary>
        static readonly string[] HasService = { "Everything" };

        public static bool IsRunning(string name)
        {
            var ps = HasService.Contains(name, StringComparer.OrdinalIgnoreCase) ? Mine(name) : Process.GetProcessesByName(name).ToList();
            foreach (var p in ps) p.Dispose();
            return ps.Count > 0;
        }

        /// <summary>Only from this user's session, so services are left alone.</summary>
        static List<Process> Mine(string name)
        {
            int session;
            using (var me = Process.GetCurrentProcess()) session = me.SessionId;
            return Process.GetProcessesByName(name).Where(p => p.SessionId == session).ToList();
        }

        /// <summary>What will be started again.</summary>
        public List<string> ToReopen =>
            // SyncTrayzor starts Syncthing itself; a second one would fight over the same database.
            closed.Where(f => !(Is(f, "syncthing") && closed.Any(o => Is(o, "SyncTrayzor")))).ToList();

        static bool Is(string file, string name) => Path.GetFileNameWithoutExtension(file).Equals(name, StringComparison.OrdinalIgnoreCase);

        /// <summary>Starts the closed programs. Returns the ones that couldn't be started.</summary>
        public List<string> Reopen()
        {
            var failed = new List<string>();
            foreach (var f in ToReopen)
                try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(f) })?.Dispose(); }
                catch { failed.Add(Path.GetFileNameWithoutExtension(f)); }
            closed.Clear();
            return failed;
        }
    }
}
