using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace QuickAppBackup.Core
{
    /// <summary>One thing to save for an app. See apps.json and the README for the kinds.</summary>
    public sealed class ItemDef
    {
        public string kind { get; set; }
        public string path { get; set; }
        public List<string> exclude { get; set; }
        /// <summary>Folder is swapped as a whole on restore instead of merged (needed for databases made of many files).</summary>
        public bool replace { get; set; }
        public List<string> ids { get; set; }
        public List<string> cli { get; set; }
        public string key { get; set; }
        public List<string> patterns { get; set; }
        public List<string> folders { get; set; }
        public string help { get; set; }
        public bool optional { get; set; }
    }

    public sealed class AppDef
    {
        public string id { get; set; }
        public string name { get; set; }
        /// <summary>Main exe, used to find %INSTALL% for portable or Program Files apps.</summary>
        public string exe { get; set; }
        /// <summary>Programs that must be closed before restoring.</summary>
        public List<string> processes { get; set; }
        public string restoreNote { get; set; }
        public bool custom { get; set; }
        public List<ItemDef> items { get; set; }
    }

    /// <summary>One saved thing inside a backup. Has everything needed to restore it, without the app list.</summary>
    public sealed class Part
    {
        public string Kind { get; set; }
        /// <summary>Entry name (single file) or folder prefix ending in "/" inside the zip.</summary>
        public string Zip { get; set; }
        /// <summary>Where it belongs, with %TOKENS% so it works for another user name or install folder.</summary>
        public string Target { get; set; }
        public List<string> Exclude { get; set; }
        public bool Replace { get; set; }
        public string Key { get; set; }
        public List<string> Cli { get; set; }
        public string Help { get; set; }
        public bool Optional { get; set; }
        public int Files { get; set; }
        public long Bytes { get; set; }
        /// <summary>Files that couldn't be read completely; never restored.</summary>
        public List<string> Skip { get; set; }

        /// <summary>Absolute source, only while backing up.</summary>
        [ScriptIgnore] public string Source;
    }

    public sealed class BackedUpApp
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Exe { get; set; }
        public List<string> Processes { get; set; }
        public string RestoreNote { get; set; }
        public string InstallDir { get; set; }
        public AppDef Custom { get; set; }
        public List<Part> Parts { get; set; } = new List<Part>();

        [ScriptIgnore] public long Bytes => Parts.Sum(p => p.Bytes);
    }

    public sealed class Manifest
    {
        public const int CurrentFormat = 1;
        public int Format { get; set; } = CurrentFormat;
        public string Created { get; set; }
        public string Machine { get; set; }
        /// <summary>Folder tokens and what they meant on the PC that made the backup.</summary>
        public Dictionary<string, string> Folders { get; set; }
        public List<BackedUpApp> Apps { get; set; } = new List<BackedUpApp>();
    }

    public sealed class Settings
    {
        public string BackupFolder { get; set; }
        public List<string> Unticked { get; set; } = new List<string>();
        /// <summary>App id -> folder picked by hand.</summary>
        public Dictionary<string, string> InstallDirs { get; set; } = new Dictionary<string, string>();
        /// <summary>App id -> export file picked by hand.</summary>
        public Dictionary<string, string> ExportFiles { get; set; } = new Dictionary<string, string>();
        public List<AppDef> CustomApps { get; set; } = new List<AppDef>();
    }

    public static class Json
    {
        static JavaScriptSerializer New() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
        public static T Read<T>(string text) => New().Deserialize<T>(text.TrimStart('\uFEFF'));
        public static object ReadAny(string text) => New().DeserializeObject(text.TrimStart('\uFEFF'));

        /// <summary>Serializes with indentation, so people can read and edit the files.</summary>
        public static string Write(object o)
        {
            string s = New().Serialize(o);
            var sb = new StringBuilder(s.Length * 2);
            int depth = 0;
            bool str = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (str)
                {
                    sb.Append(c);
                    if (c == '\\') sb.Append(s[++i]);
                    else if (c == '"') str = false;
                    continue;
                }
                if (c == '"') { str = true; sb.Append(c); }
                else if (c == '{' || c == '[')
                {
                    sb.Append(c);
                    if (i + 1 < s.Length && (s[i + 1] == '}' || s[i + 1] == ']')) sb.Append(s[++i]);
                    else sb.Append("\r\n").Append(' ', ++depth * 2);
                }
                else if (c == '}' || c == ']') sb.Append("\r\n").Append(' ', --depth * 2).Append(c);
                else if (c == ',') sb.Append(",\r\n").Append(' ', depth * 2);
                else if (c == ':') sb.Append(": ");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }

    public static class Fmt
    {
        public static string Size(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1048576.0).ToString("0.#") + " MB";
            return (b / 1073741824.0).ToString("0.##") + " GB";
        }
    }
}
