using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace QuickAppBackup.Core
{
    /// <summary>Turns %TOKENS% into real folders and back.</summary>
    public static class Folders
    {
        public const string Install = "%INSTALL%";

        /// <summary>Token (with percent signs) -> folder on this PC. Replaceable for tests.</summary>
        public static Dictionary<string, string> Known = Load();

        static Dictionary<string, string> Load()
        {
            string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
            string profile = Special(Environment.SpecialFolder.UserProfile);
            string pf = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(pf)) pf = Special(Environment.SpecialFolder.ProgramFiles);
            var all = new Dictionary<string, string>
            {
                ["%APPDATA%"] = Special(Environment.SpecialFolder.ApplicationData),
                ["%LOCALAPPDATA%"] = Special(Environment.SpecialFolder.LocalApplicationData),
                ["%DOCUMENTS%"] = Special(Environment.SpecialFolder.MyDocuments),
                ["%DESKTOP%"] = Special(Environment.SpecialFolder.DesktopDirectory),
                ["%DOWNLOADS%"] = Downloads(profile),
                ["%USERPROFILE%"] = profile,
                ["%PROGRAMDATA%"] = Special(Environment.SpecialFolder.CommonApplicationData),
                ["%PROGRAMFILES(X86)%"] = Special(Environment.SpecialFolder.ProgramFilesX86),
                ["%PROGRAMFILES%"] = pf,
            };
            return all.Where(kv => !string.IsNullOrEmpty(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.TrimEnd('\\'));
        }

        static string Downloads(string profile)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    var v = k?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
                    if (!string.IsNullOrEmpty(v)) return Environment.ExpandEnvironmentVariables(v);
                }
            }
            catch { }
            return Path.Combine(profile, "Downloads");
        }

        /// <summary>Only matters for running the tests on other systems; a no-op on Windows.</summary>
        static string Sep(string p) => Path.DirectorySeparatorChar == '\\' ? p : p.Replace('\\', Path.DirectorySeparatorChar);

        /// <summary>Returns null if the path needs %INSTALL% or another folder that isn't known.</summary>
        public static string Expand(string path, string installDir)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (path.StartsWith(Install, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrEmpty(installDir) ? null : Sep(installDir.TrimEnd('\\', '/') + path.Substring(Install.Length));
            foreach (var kv in Known)
                if (path.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return Sep(kv.Value + path.Substring(kv.Key.Length));
            path = Environment.ExpandEnvironmentVariables(path);
            return path.StartsWith("%") ? null : Sep(path);
        }

        /// <summary>Uses the most specific known folder; %INSTALL% wins if the path is inside it.</summary>
        public static string Tokenize(string path, string installDir)
        {
            if (Inside(path, installDir)) return Install + path.Substring(installDir.TrimEnd('\\', '/').Length).Replace('/', '\\');
            foreach (var kv in Known.OrderByDescending(k => k.Value.Length))
                if (Inside(path, kv.Value)) return kv.Key + path.Substring(kv.Value.Length).Replace('/', '\\');
            return path;
        }

        public static bool Inside(string path, string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            folder = folder.TrimEnd('\\', '/');
            return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
                   (path.Length == folder.Length || path[folder.Length] == '\\' || path[folder.Length] == '/');
        }

        /// <summary>"name" matches any folder or file of that name below the root; * and ? work.</summary>
        public static bool Excluded(string relative, IEnumerable<string> patterns)
        {
            if (patterns == null) return false;
            var segments = relative.Split('\\', '/');
            return patterns.Any(p => segments.Any(s => Wild(s, p)));
        }

        public static bool Wild(string name, string pattern) =>
            Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                          RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Config files often contain full paths. When the user name or install folder differs on the new PC,
    /// this rewrites the old folders to the new ones, in all the usual spellings: C:\a, C:\\a, C:/a, c%3A/a.
    /// </summary>
    public sealed class PathFixer
    {
        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
        static readonly string[] TextTypes = { ".json", ".ini", ".xml", ".cfg", ".config", ".reg", ".conf", ".yaml", ".yml", ".toml", ".js", "" };
        const long MaxSize = 32 * 1024 * 1024;

        readonly List<KeyValuePair<string, string>> map;

        public PathFixer(IDictionary<string, string> oldFolders, string oldInstall, string newInstall)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            void Add(string a, string b)
            {
                if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && a.Length > 3 && b.Length > 3 &&
                    !a.TrimEnd('\\').Equals(b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    pairs.Add(new KeyValuePair<string, string>(a.TrimEnd('\\'), b.TrimEnd('\\')));
            }
            Add(oldInstall, newInstall);
            foreach (var kv in oldFolders ?? new Dictionary<string, string>())
                if (Folders.Known.TryGetValue(kv.Key, out var now)) Add(kv.Value, now);
            map = pairs.OrderByDescending(p => p.Key.Length).ToList();
        }

        public bool Needed => map.Count > 0;

        public static bool IsText(string path) => TextTypes.Contains(Path.GetExtension(path).ToLowerInvariant()) ||
            Path.GetFileName(path).StartsWith(".git", StringComparison.OrdinalIgnoreCase);

        /// <summary>Returns the same array if nothing changed.</summary>
        public byte[] Fix(byte[] data)
        {
            if (!Needed || data.LongLength > MaxSize) return data;
            bool utf16 = data.Length > 1 && data[0] == 0xFF && data[1] == 0xFE;
            // Databases store lengths next to their text, so changing a path inside one would break it.
            if (!utf16 && Array.IndexOf(data, (byte)0) >= 0) return data;
            // Latin-1 maps every byte to one character and back, so unknown encodings survive untouched.
            string text = utf16 ? Encoding.Unicode.GetString(data) : Latin1.GetString(data);
            string result = Fix(text, s => utf16 ? s : Latin1.GetString(Encoding.UTF8.GetBytes(s)));
            return ReferenceEquals(text, result) ? data : utf16 ? Encoding.Unicode.GetBytes(result) : Latin1.GetBytes(result);
        }

        public string Fix(string text) => Fix(text, s => s);

        string Fix(string text, Func<string, string> enc)
        {
            if (map.Count == 0) return text;
            // All folders in one pass, longest first, so a replaced path is never replaced again.
            var rx = new Regex(string.Join("|", map.Select((p, i) => Pattern(enc(p.Key), i))),
                               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!rx.IsMatch(text)) return text;
            return rx.Replace(text, m =>
            {
                for (int i = 0; i < map.Count; i++)
                {
                    if (!m.Groups["m" + i].Success) continue;
                    string to = enc(map[i].Value);
                    if (char.IsLower(m.Value[0])) to = char.ToLowerInvariant(to[0]) + to.Substring(1);
                    to = to.Replace("\\", m.Groups["s" + i].Value);
                    if (m.Groups["c" + i].Value.Length > 1) to = to[0] + m.Groups["c" + i].Value + to.Substring(2);
                    return to;
                }
                return m.Value;
            });
        }

        static string Pattern(string path, int i)
        {
            var seg = path.Split('\\');
            var sb = new StringBuilder("(?<m" + i + ">(?<![A-Za-z])");
            sb.Append(Regex.Escape(seg[0].TrimEnd(':'))).Append("(?<c" + i + ">:|%3A)");
            for (int n = 1; n < seg.Length; n++)
                sb.Append(n == 1 ? "(?<s" + i + @">\\\\|\\|/)" : @"\k<s" + i + ">").Append(Regex.Escape(seg[n]));
            return sb.Append(@"(?![\w\-]|\.\w))").ToString();
        }
    }
}
