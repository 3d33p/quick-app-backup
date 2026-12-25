# Quick App Backup

Saves the settings of your Windows apps to one zip file and puts them back on another PC or after a clean install.

Portable: one `.exe`, nothing to install. It uses the .NET Framework 4.8 that comes with Windows 10 and 11.

## What it backs up

| App | What's saved | Good to know |
| --- | --- | --- |
| Adobe Photoshop | `AppData\Roaming\Adobe\Adobe Photoshop *` | Without AutoRecover, logs and font caches. Restores to the same Photoshop version |
| Bonjourr | The extension's data in Brave, Chrome, Edge or Vivaldi | Close the browser first. Also includes your newest `bonjourr-*.json` export as a fallback |
| Brave Origin, Brave | Each profile separately: bookmarks, history, preferences, name and look, ad block lists, flags, extension data | See [Brave profiles](#brave-profiles) |
| Cursor | Settings, keybindings, snippets, profiles, `mcp.json`, rules, commands, agents, skills, extension list | Extensions are reinstalled by name, so you get current versions. Chats aren't included |
| Everything | `Everything.ini`, bookmarks, filters, search and run history | Installed and portable versions. The index isn't saved; it's built again |
| Fan Control | `Configurations` and `Plugins` | Found wherever the portable app is |
| Firefox | The profile Firefox opens by default, including extensions, their data and search engines | See [Firefox](#firefox) |
| FlyPhotos | `usersettings.json` | Installed and portable versions, not the Microsoft Store one |
| Git settings | `.gitconfig` (name, email, aliases), global ignore and attributes files, `.config\git` | [No sign-ins](#ssh-keys-and-git) |
| GitHub Desktop Plus | Repository list, aliases, groups and preferences | Sign in again after restoring |
| Internet Download Manager | Settings, categories, download list, scheduler, grabber projects | Partial downloads aren't included. The zip contains your registration details |
| L13 Projects | Favorites, tags and groups, for Cursor and VS Code separately | Only this extension's entry in `state.vscdb` is read and written |
| MediaMonkey 5 and 2024 | Library, playlists, settings, add-ons | Close it first. Not the music files or thumbnails. Keep the files at the same paths |
| MSI Afterburner, RivaTuner | `Profiles` | Restoring needs administrator permission |
| nomacs | `AppData\Roaming\nomacs\Image Lounge` | |
| OpenRGB | Settings, profiles and plugins | |
| PotPlayer | Registry settings or `.ini`, playlists, skins | Files you added to its `Extension` folder aren't included |
| qBittorrent | Settings, torrent list, categories, RSS, search plugins, themes | Not the downloaded files. Keep those at the same paths |
| ShareX | `Documents\ShareX` | Settings, hotkeys, uploaders and history. Not screenshots |
| SSH keys | `.ssh`: keys, `config`, `known_hosts` | See [SSH keys and Git](#ssh-keys-and-git) |
| Syncthing, SyncTrayzor | Config, device identity and keys | The index is left out on purpose; Syncthing rebuilds it |
| tinyMediaManager | `data`: settings, movie and TV show databases, license | Close it first. Portable and installed versions. Not the artwork cache or your own export templates |
| UniGetUI | Settings, ignored updates, install options, package lists saved in `Documents\UniGetUI` | Without caches, history and its GitHub sign-in |
| Winaero Tweaker | Your newest `Winaero*.ini` export | The app has no way to export automatically, so export in it first. Import by hand after restoring |
| Windhawk | Mods, their source, settings and stored data | Restoring needs administrator permission. Exit it from its tray icon first |
| Windows Firewall | All rules | Needs administrator permission. Restoring replaces every rule, so it's unticked by default |
| WinRAR | Registry settings and `AppData\Roaming\WinRAR` | |
| XnConvert | Settings and presets | |

Use **Add app** for anything else: pick its settings folders, files or registry keys.

## Use

**Back up:** tick your apps, choose a folder that isn't on your Windows drive, click **Back up**.

**Restore:** install your apps first, open the **Restore** tab, pick the zip, tick what you want, click **Restore**.

The **Restore** tab takes the newest backup of each app, even if they're in different files. Use **Choose file** for a specific one.

- Your current settings are saved to a `BeforeRestore_*.zip` first. Restore that file to undo. If it can't be made, nothing is changed.
- **Undo last restore** does that for you with one click, once per restore.
- Firewall rules are saved to `FirewallBeforeRestore_*.wfw` instead. Import that in Windows Defender Firewall with Advanced Security to undo.
- If your user name or an app's folder is different on the new PC, paths inside config files are updated.
- A link at the top right tells you when a newer version is released. The app asks GitHub once at startup and sends nothing else.
- The app's own settings are in `.quick-app-backup.json` next to the exe. Keep them together.
- The list shows where each app keeps its settings and when it was last backed up to the chosen folder. Point at either one for details.

> **The zip isn't encrypted.** It can contain private data, such as SSH keys, your Syncthing key, ShareX upload logins and
> API keys in Cursor's `mcp.json`, and your IDM registration. Don't share it or put it somewhere public.

> **Syncthing:** the new PC takes over the old one's identity. Don't run both at the same time.

**Programs in the way:** the app can close them and start them again afterwards. It asks them nicely first, and only ends
them by force if you agree. Programs that run as administrator have to be closed by hand.

**Clean up** moves old backups to the Recycle Bin, now or after every backup. It keeps the newest few from each PC, and
always the newest backup of every app. Zips it can't read are never touched.

**Search** with Ctrl+F. Hidden apps stay ticked, and the button tells you how many there are.

## Schedule

The **Schedule** tab backs up by itself, every day or once a week at a time you choose. Windows Task Scheduler starts the
app at that time without a window, and it closes again when it's done. Nothing runs in the background in between, and it
doesn't need administrator permission.

- It has its own ticks, separate from the **Back up** tab. Apps added later are ticked.
- It runs while you're signed in. If the PC was off or asleep at that time, it runs as soon as it can.
- **Only apps that changed** is on by default. When nothing changed, no file is made.
- It skips an app that's open with a database, like Brave, MediaMonkey or tinyMediaManager, and tries again next time. You
  only hear about it once its last backup is more than a week old.
- It skips an app whose backup from before a clean install has settings that aren't here yet, so that backup doesn't get
  buried. Restore it, or back it up by hand.
- Firewall rules need administrator permission, so they're never part of it.
- **Clean up**'s setting to keep only the newest backups applies afterwards too.
- If something needs a look, a notification says so. Click it to open the app. The tab lists the last scheduled backups.
- The task is called `Quick App Backup (<your user name>)`, and **Open Task Scheduler** shows it. If you move the app, open it
  from its new place and click **Update schedule**. After a clean install, turn the schedule on again.
- While a scheduled backup runs, the app waits with its own backups and restores, and the other way round.

## Several PCs, one folder

More than one PC can save to the same folder, a synced cloud folder for example. Each PC is known by its name, which
usually stays the same after a clean install.

- The **Back up** and **Schedule** tabs only compare with this PC's own backups. The other PC's backups never make this
  one look out of date, and never stop a scheduled backup.
- The **Restore** tab shows this PC's own backups. Use **From** to restore another PC's instead, or the newest of each
  app from any PC. On a PC that hasn't made a backup yet, it starts with every PC's.
- A new PC, or one that was renamed, gets a hint to restore from the other PC first.
- Settings that belong to one PC aren't ticked when they come from another: Fan Control (fans and sensors), MSI
  Afterburner (graphics card), OpenRGB (RGB devices) and Syncthing, whose identity would make both PCs act as one device.
  Restore them only if this PC replaces the other.
- **Clean up** keeps the newest backups of each PC separately.
- Give your PCs different names. Two PCs with the same name are treated as one.

## Comparing

Every app shows how this PC compares with its newest backup, and the bar above the list suggests what to do:

| Shown | Meaning | Suggested |
| --- | --- | --- |
| Up to date | Same as the backup | Nothing |
| Changed on this PC | Changed since the last backup or restore here | Back up |
| Not backed up yet | | Back up |
| Back up again to compare | The last backup is from an older version of this app, or was incomplete | Back up |
| Backup is newer | Made on another PC or before a clean install, and not restored here yet | Restore |
| Can be restored | The app has no settings here | Restore |
| Changed here and in the backup | Both have changes the other doesn't | You choose |
| Can't compare | Firewall rules, or files that can't be read right now | |

Click a state, or **What's different?**, to see which files, lines or registry values differ. Lines that look like logins are
hidden. For Brave and Firefox it only names the parts that changed.

It compares contents, not only dates. After a clean install the newest files are empty defaults, so going by date would
suggest saving those over your real settings. Apps with a newer backup are left unticked on the **Back up** tab for the same
reason. Some apps save small things like window positions every time they run, so they show as changed after you use them.
Brave and Firefox are compared by file sizes and dates, and change whenever you browse.

## Brave profiles

Every profile is its own line, so you can save and restore them one at a time. Close Brave first, including its icon next
to the clock. On a new PC, install Brave and open it once before restoring.

**Not saved:** passwords, cookies (you sign in to sites again), autofill and cards, Brave Sync, wallets, open tabs, website
data, installed web apps and caches. Password manager and wallet extensions are listed, but their data isn't copied.

**Needs a few clicks:** Brave ties the list of installed extensions, the home page, startup pages, pinned tabs and search
engines to the Windows installation, and resets them if they're copied to another one. After a restore you get a page with
an install link for each extension and the old value of each setting. Open it in the right profile. Extension settings are
already in place by then.

A profile goes to the profile with the same name. If there isn't one, it gets its old folder or a new one, and other
profiles aren't touched. The exception is your first profile, which replaces the first profile on the new PC.

## Firefox

Close Firefox first. On a new PC, install the same or a newer version, open it once and close it before restoring. Firefox
refuses a profile from a newer version than itself.

The clone has your extensions with their settings, bookmarks, history, search engines, toolbar layout, containers, site
permissions, dictionary and `userChrome.css`. If the profile isn't on the PC yet, it's added and made the default. The profile
that was there stays, and you can open or delete it in `about:profiles`.

**Not saved:** passwords, cookies (you sign in to sites again), form data and cards, certificates, the Firefox account and
Sync, open and pinned tabs, website data and caches. Password manager and wallet extensions come along without their data.

The Microsoft Store version of Firefox keeps its profile somewhere else and isn't supported.

## SSH keys and Git

Private keys are saved as they are. If one has no passphrase, anyone who can open the backup can use it. So the app names
those keys, leaves **SSH keys** unticked, and asks you once before saving them. Keys with a passphrase are saved like
anything else. To add one, run `ssh-keygen -p -f <path of the key>`. A `BeforeRestore_*.zip` made while restoring SSH keys
contains the keys that were on that PC.

Keys inside WSL aren't included, and neither are keys that only exist in the Windows `ssh-agent`.

**Git sign-ins aren't saved.** Windows keeps them encrypted for your Windows account on this installation. Taking them along
would mean writing working logins into the zip as plain text, while signing in again takes one browser window. The plain
text `.git-credentials` file is left out for the same reason.

## Adding an app to the built-in list

Add an entry to [`src/QuickAppBackup/apps.json`](src/QuickAppBackup/apps.json):

```json
{
  "id": "notepadpp", "name": "Notepad++",
  "processes": ["notepad++"],
  "items": [
    { "kind": "folder", "path": "%APPDATA%\\Notepad++", "exclude": ["backup"] }
  ]
}
```

| Kind | Saves | Fields |
| --- | --- | --- |
| `folder` | A folder. `*` works in its last name | `path`, `exclude`, `replace` (swap the whole folder instead of merging; needed for databases), `keys` (look for unprotected SSH keys) |
| `file` | One file. `*` works in its name | `path`, `exclude` |
| `registry` | A key and everything below it | `path` |
| `extensions` | Extension list of a VS Code based editor | `path` to its `extensions.json`, `cli` |
| `vscode-state` | What one extension stored in `state.vscdb` | `path`, `key` (`publisher.name`) |
| `browser-extension` | Settings of a Chromium extension | `ids` |
| `export` | The newest file you exported from the app by hand | `patterns`, `folders`, `help`, `optional` |
| `firewall` | Windows Firewall rules | |

Paths can start with `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%`, `%DOCUMENTS%`, `%DESKTOP%`, `%DOWNLOADS%`, `%PROGRAMDATA%`,
`%PROGRAMFILES%`, `%PROGRAMFILES(X86)%` or `%INSTALL%`. `%INSTALL%` is the app's own folder and needs `"exe": "Name.exe"`.

Add `"closeFirst": true` to an app whose programs must be closed for backing up too, because their database can't be copied
while it's open.

## Building

Requires the .NET SDK (8 or newer) on Windows:

```
dotnet run --project tests/Tests.csproj
dotnet build src/QuickAppBackup/QuickAppBackup.csproj -c Release
```

Every push to `dev` or `main` runs the tests and builds an exe (Actions tab > the run > Artifacts).
To release, push a tag such as `v1.0.0` on `main`.

## License

[GNU General Public License v3.0](LICENSE).
