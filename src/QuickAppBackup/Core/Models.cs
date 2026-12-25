using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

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
        /// <summary>The folder can hold private SSH keys. See SshKeys.cs.</summary>
        public bool keys { get; set; }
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
        /// <summary>Its programs must be closed before backing up too, because their database can't be copied while it's open.</summary>
        public bool closeFirst { get; set; }
        /// <summary>What ties the settings to one PC, so they aren't suggested for another.</summary>
        public string pcSpecific { get; set; }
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

        /// <summary>Absolute source, only while backing up. A field, so it isn't written to the manifest.</summary>
        public string Source;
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
        /// <summary>See Compare.cs. Null if the app can't be compared or wasn't saved completely.</summary>
        public string Fingerprint { get; set; }
        public List<Part> Parts { get; set; } = new List<Part>();

        public long Bytes => Parts.Sum(p => p.Bytes);
    }

    public sealed class Manifest
    {
        public const int CurrentFormat = 1;
        public int Format { get; set; } = CurrentFormat;
        public string Created { get; set; }
        public string CreatedUtc { get; set; }
        public string Machine { get; set; }
        /// <summary>Which Windows installation it was made on.</summary>
        public string Windows { get; set; }
        /// <summary>Folder tokens and what they meant on the PC that made the backup.</summary>
        public Dictionary<string, string> Folders { get; set; }
        public List<BackedUpApp> Apps { get; set; } = new List<BackedUpApp>();
    }

    public sealed class Settings
    {
        public string BackupFolder { get; set; }
        public List<string> Unticked { get; set; } = new List<string>();
        /// <summary>The user agreed to save private keys that have no passphrase.</summary>
        public bool SaveOpenKeys { get; set; }
        /// <summary>App id -> folder picked by hand.</summary>
        public Dictionary<string, string> InstallDirs { get; set; } = new Dictionary<string, string>();
        /// <summary>App id -> export file picked by hand.</summary>
        public Dictionary<string, string> ExportFiles { get; set; } = new Dictionary<string, string>();
        /// <summary>Windows installation -> the BeforeRestore_ file of the last restore there.</summary>
        public Dictionary<string, string> Undo { get; set; } = new Dictionary<string, string>();
        /// <summary>Backups to keep when cleaning up after each backup. 0: never clean up by itself.</summary>
        public int KeepBackups { get; set; }
        public double WindowWidth { get; set; }
        public double WindowHeight { get; set; }
        public bool WindowMaximized { get; set; }
        /// <summary>Windows installation and app id -> what was restored there last.</summary>
        public Dictionary<string, SyncRecord> Synced { get; set; } = new Dictionary<string, SyncRecord>();
        public List<AppDef> CustomApps { get; set; } = new List<AppDef>();
        public ScheduleSettings Schedule { get; set; } = new ScheduleSettings();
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
