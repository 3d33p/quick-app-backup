using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickAppBackup.Core
{
    /// <summary>
    /// VS Code and Cursor keep what extensions remember in an SQLite file (state.vscdb).
    /// Reads and writes single keys in it, using the SQLite that ships with Windows 10/11.
    /// </summary>
    public static class StateDb
    {
#if TEST_LINUX
        const string Dll = "libsqlite3.so.0";
#else
        const string Dll = "winsqlite3.dll";
#endif
        const int OK = 0, ROW = 100, DONE = 101, READONLY = 1, READWRITE = 2, CREATE = 4;
        static readonly IntPtr Transient = new IntPtr(-1);

        [DllImport(Dll)] static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll)] static extern int sqlite3_close(IntPtr db);
        [DllImport(Dll)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport(Dll)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int len, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll)] static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll)] static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll)] static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] s, int len, IntPtr free);
        [DllImport(Dll)] static extern IntPtr sqlite3_column_blob(IntPtr stmt, int i);
        [DllImport(Dll)] static extern int sqlite3_column_bytes(IntPtr stmt, int i);
        [DllImport(Dll)] static extern IntPtr sqlite3_errmsg(IntPtr db);

        static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

        static T With<T>(string file, int flags, Func<IntPtr, T> use)
        {
            int rc = sqlite3_open_v2(Z(file), out var db, flags, IntPtr.Zero);
            try
            {
                if (rc != OK) throw new IOException("Couldn't open " + Path.GetFileName(file) + ".");
                sqlite3_busy_timeout(db, 4000);
                return use(db);
            }
            finally { sqlite3_close(db); }
        }

        static List<string[]> Run(IntPtr db, string sql, int columns, params string[] args)
        {
            var rows = new List<string[]>();
            if (sqlite3_prepare_v2(db, Z(sql), -1, out var st, IntPtr.Zero) != OK) throw Error(db);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    var b = Encoding.UTF8.GetBytes(args[i]);
                    if (sqlite3_bind_text(st, i + 1, b, b.Length, Transient) != OK) throw Error(db);
                }
                int rc;
                while ((rc = sqlite3_step(st)) == ROW)
                {
                    var row = new string[columns];
                    for (int c = 0; c < columns; c++)
                    {
                        IntPtr p = sqlite3_column_blob(st, c);
                        var buf = new byte[p == IntPtr.Zero ? 0 : sqlite3_column_bytes(st, c)];
                        if (buf.Length > 0) Marshal.Copy(p, buf, 0, buf.Length);
                        row[c] = Encoding.UTF8.GetString(buf);
                    }
                    rows.Add(row);
                }
                if (rc != DONE) throw Error(db);
            }
            finally { sqlite3_finalize(st); }
            return rows;
        }

        static Exception Error(IntPtr db) => new IOException("Database error: " + Marshal.PtrToStringAnsi(sqlite3_errmsg(db)));

        /// <summary>Returns { exact key, value }, or null if the key isn't there.</summary>
        public static string[] Read(string file, string key)
        {
            if (!File.Exists(file)) return null;
            var rows = With(file, READONLY, db => Run(db, "SELECT key, value FROM ItemTable WHERE key = ?1 COLLATE NOCASE", 2, key));
            return rows.Count > 0 ? rows[0] : null;
        }

        /// <summary>Reads rows from any SQLite file without changing it.</summary>
        public static List<string[]> Query(string file, string sql, int columns) =>
            File.Exists(file) ? With(file, READONLY, db => Run(db, sql, columns)) : new List<string[]>();

        /// <summary>Makes a new SQLite file. For the tests.</summary>
        public static void Create(string file, params string[] sql)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            With(file, READWRITE | CREATE, db => { foreach (var s in sql) Run(db, s, 0); return 0; });
        }

        /// <summary>Changes an SQLite file and folds its -wal file into it.</summary>
        public static void Execute(string file, params string[] sql)
        {
            With(file, READWRITE, db =>
            {
                foreach (var s in sql) Run(db, s, 0);
                Run(db, "VACUUM", 0); // otherwise deleted text stays in the file
                Run(db, "PRAGMA wal_checkpoint(TRUNCATE)", 0);
                return 0;
            });
        }

        /// <summary>Creates the file the same way VS Code does if it doesn't exist yet.</summary>
        public static void Write(string file, string key, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            bool fresh = !File.Exists(file);
            With(file, READWRITE | CREATE, db =>
            {
                if (fresh) Run(db, "PRAGMA user_version = 1", 0);
                Run(db, "BEGIN IMMEDIATE", 0);
                try
                {
                    Run(db, "CREATE TABLE IF NOT EXISTS ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)", 0);
                    Run(db, "DELETE FROM ItemTable WHERE key = ?1 COLLATE NOCASE", 0, key);
                    Run(db, "INSERT INTO ItemTable (key, value) VALUES (?1, ?2)", 0, key, value);
                    Run(db, "COMMIT", 0);
                }
                catch { try { Run(db, "ROLLBACK", 0); } catch { } throw; }
                return 0;
            });
        }
    }
}
