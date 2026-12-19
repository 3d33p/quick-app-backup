using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace QuickAppBackup.Core
{
    /// <summary>Finds old backups that aren't needed anymore.</summary>
    public static class Cleanup
    {
        /// <summary>
        /// Everything older than the newest few, counted separately for each Windows installation that saves to the folder.
        /// Never a backup that's the newest one of any app, on any of them, and never a zip this app can't read.
        /// </summary>
        public static List<FileInfo> Find(string folder, int keep)
        {
            var old = new List<FileInfo>();
            if (keep < 1) return old;
            old.AddRange(FindOld(folder, Engine.FilePrefix, keep, true));
            old.AddRange(FindOld(folder, Engine.SafetyPrefix, keep, false));
            FileInfo[] rules;
            try { rules = new DirectoryInfo(folder).GetFiles(Engine.FirewallPrefix + "*.wfw"); } catch { return old; }
            old.AddRange(rules.OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep));
            return old;
        }

        static IEnumerable<FileInfo> FindOld(string folder, string prefix, int keep, bool protectNewest)
        {
            var files = Engine.ReadFolder(folder, prefix);
            foreach (var pc in files.GroupBy(f => f.Value.Windows ?? f.Value.Machine ?? ""))
            {
                var seen = new HashSet<string>();
                int n = 0;
                foreach (var f in pc.OrderByDescending(f => Engine.TimeOf(f.Value, f.Key.FullName)))
                {
                    bool newest = false;
                    foreach (var a in f.Value.Apps) newest |= seen.Add(a.Id); // no short-circuit: every app has to be noted
                    if (++n > keep && !(protectNewest && newest)) yield return f.Key;
                }
            }
        }

        /// <summary>Moves files to the Recycle Bin.</summary>
        public static void Recycle(IEnumerable<string> files)
        {
            var op = new ShFileOp
            {
                Func = 3, // delete
                From = string.Join("\0", files) + "\0\0",
                Flags = 0x40 | 0x10 | 0x400 | 0x4, // to the bin, no questions, no error windows, no progress window
            };
            int rc = SHFileOperation(ref op);
            if (rc != 0 || op.Aborted) throw new IOException("Some old backups couldn't be moved to the Recycle Bin.");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ShFileOp
        {
            public IntPtr Window;
            public uint Func;
            [MarshalAs(UnmanagedType.LPWStr)] public string From;
            [MarshalAs(UnmanagedType.LPWStr)] public string To;
            public ushort Flags;
            [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
            public IntPtr NameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string Title;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperation(ref ShFileOp op);
    }
}
