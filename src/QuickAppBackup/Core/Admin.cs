using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;

namespace QuickAppBackup.Core
{
    /// <summary>A step that needs administrator rights. Op: copy (A folder -> B), fw-export (B), fw-import (A, saves current rules to B).</summary>
    public sealed class AdminStep
    {
        public string Op { get; set; }
        public string A { get; set; }
        public string B { get; set; }
        /// <summary>Set after running. Null means it worked.</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// The app runs as the normal user. Steps for Program Files and the firewall are collected and handed to a
    /// second, elevated copy of the exe ("--admin job result") in one go, so there's a single Windows prompt.
    /// </summary>
    public static class Admin
    {
        public static bool IsAdmin
        {
            get
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        /// <summary>Runs the steps and fills in Error on the ones that failed.</summary>
        public static void Run(List<AdminStep> steps)
        {
            if (steps.Count == 0) return;
            if (IsAdmin) { foreach (var s in steps) RunOne(s); return; }

            string dir = Tools.NewTempDir();
            string job = Path.Combine(dir, "job.json"), result = Path.Combine(dir, "result.json");
            try
            {
                File.WriteAllText(job, Json.Write(steps), new UTF8Encoding(false));
                var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, $"--admin \"{job}\" \"{result}\"")
                {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                };
                using (var p = Process.Start(psi)) p.WaitForExit();
                var done = File.Exists(result) ? Json.Read<List<AdminStep>>(File.ReadAllText(result)) : null;
                for (int i = 0; i < steps.Count; i++)
                    steps[i].Error = done == null || i >= done.Count ? "The administrator helper stopped early." : done[i].Error;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                foreach (var s in steps) s.Error = "Administrator permission was declined.";
            }
            catch (Exception ex)
            {
                foreach (var s in steps) s.Error = s.Error ?? ex.Message;
            }
            finally { Tools.TryDeleteDir(dir); }
        }

        /// <summary>Entry point of the elevated copy.</summary>
        public static int RunHelper(string job, string result)
        {
            var steps = Json.Read<List<AdminStep>>(File.ReadAllText(job));
            foreach (var s in steps) RunOne(s);
            File.WriteAllText(result, Json.Write(steps), new UTF8Encoding(false));
            return steps.All(s => s.Error == null) ? 0 : 1;
        }

        static void RunOne(AdminStep s)
        {
            s.Error = null;
            try
            {
                switch (s.Op)
                {
                    case "copy": Tools.CopyDir(s.A, s.B); break;
                    case "reg-import": Tools.Exec(Tools.System32("reg.exe"), $"import \"{s.A}\"", 60); break;
                    case "fw-export": Firewall("export", s.B); break;
                    case "fw-import":
                        Firewall("export", s.B); // if this fails, nothing is imported
                        Firewall("import", s.A);
                        break;
                    default: throw new InvalidOperationException("Unknown step " + s.Op);
                }
            }
            catch (Exception ex) { s.Error = ex.Message; }
        }

        static void Firewall(string verb, string file)
        {
            if (verb == "export" && File.Exists(file)) File.Delete(file); // netsh refuses to overwrite
            Tools.Exec(Tools.System32("netsh.exe"), $"advfirewall {verb} \"{file}\"", 120);
            if (!File.Exists(file)) throw new IOException("Windows didn't create the firewall file.");
        }
    }

    public static class Tools
    {
        public static string System32(string exe) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);

        /// <summary>
        /// Windows refuses paths over 260 characters unless they start with \\?\. Browser data in a temporary folder gets longer
        /// than that. Use this wherever files deep inside a folder are touched, but not for paths given to other programs.
        /// </summary>
        public static string Long(string path)
        {
            if (path == null || Path.DirectorySeparatorChar != '\\' || path.StartsWith(@"\\?\")) return path;
            path = Path.GetFullPath(path);
            return path.StartsWith(@"\\") ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
        }

        public static string NewTempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "QuickAppBackup", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        public static void TryDeleteDir(string dir) { try { dir = Long(dir); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

        /// <summary>Runs a console program hidden. Throws with its output if it fails.</summary>
        public static string Exec(string file, string args, int timeoutSeconds)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var output = new StringBuilder();
            using (var p = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler add = (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lock (output) output.AppendLine(e.Data.Trim()); };
                p.OutputDataReceived += add;
                p.ErrorDataReceived += add;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutSeconds * 1000))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException(Path.GetFileName(file) + " took too long.");
                }
                p.WaitForExit(); // flushes the output events
                string text; lock (output) text = output.ToString().Trim();
                if (p.ExitCode != 0) throw new IOException(text.Length > 0 ? text : Path.GetFileName(file) + " failed (" + p.ExitCode + ").");
                return text;
            }
        }

        public static void CopyDir(string from, string to)
        {
            from = Long(from);
            to = Long(to);
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) CopyFile(f, Path.Combine(to, Path.GetFileName(f)));
            foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        /// <summary>Replaces a whole folder, putting the old one back if anything goes wrong.</summary>
        public static void Swap(string from, string target)
        {
            from = Long(from);
            target = Long(target);
            string old = target + ".qab-old";
            if (Directory.Exists(old))
            {
                // Left over from a run that was cut off: the old folder is the good one unless the new one is there too.
                if (Directory.Exists(target)) Directory.Delete(old, true); else Directory.Move(old, target);
            }
            bool had = Directory.Exists(target);
            if (had) Directory.Move(target, old);
            try { CopyDir(from, target); }
            catch
            {
                TryDeleteDir(target);
                if (had) Directory.Move(old, target);
                throw;
            }
            TryDeleteDir(old);
        }

        public static void CopyFile(string from, string to)
        {
            from = Long(from);
            to = Long(to);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            if (File.Exists(to)) File.SetAttributes(to, FileAttributes.Normal); // read-only or hidden files can't be overwritten
            File.Copy(from, to, true);
        }

        /// <summary>True if this user can create files there (or in the closest folder that exists).</summary>
        public static bool CanWrite(string dir)
        {
            while (!Directory.Exists(dir))
            {
                dir = Path.GetDirectoryName(dir);
                if (dir == null) return false;
            }
            try
            {
                using (new FileStream(Path.Combine(dir, ".qab-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                                      FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch { return false; }
        }
    }
}
