# Quick App Backup

Saves the settings of your Windows apps to one zip file and puts them back on another PC or after a clean install.

Portable: one `.exe`, nothing to install. It uses the .NET Framework 4.8 that comes with Windows 10 and 11.

## What it backs up

| App | What's saved | Good to know |
| --- | --- | --- |
| Adobe Photoshop | `AppData\Roaming\Adobe\Adobe Photoshop *` | Without AutoRecover, logs and font caches. Restores to the same Photoshop version |
| ShareX | `Documents\ShareX` | Settings, hotkeys, uploaders and history. Not screenshots |
| Bonjourr | The extension's data in Brave, Chrome, Edge or Vivaldi | Close the browser first. Also includes your newest `bonjourr-*.json` export as a fallback |
| Brave Origin, Brave | Each profile separately: bookmarks, history, preferences, name and look, ad block lists, flags, extension data | See [Brave profiles](#brave-profiles) |
| Firefox | The profile Firefox opens by default, including extensions, their data and search engines | See [Firefox](#firefox) |
| Cursor | Settings, keybindings, snippets, profiles, `mcp.json`, rules, commands, agents, skills, extension list | Extensions are reinstalled by name, so you get current versions. Chats aren't included |
| L13 Projects | Favorites, tags and groups, for Cursor and VS Code separately | Only this extension's entry in `state.vscdb` is read and written |
| Fan Control | `Configurations` and `Plugins` | Found wherever the portable app is |
| MSI Afterburner, RivaTuner | `Profiles` | Restoring needs administrator permission |
| Syncthing, SyncTrayzor | Config, device identity and keys | The index is left out on purpose; Syncthing rebuilds it |
| Windows Firewall | All rules | Needs administrator permission. Restoring replaces every rule, so it's unticked by default |
| WinRAR | Registry settings and `AppData\Roaming\WinRAR` | |
| Winaero Tweaker | Your newest `Winaero*.ini` export | The app has no way to export automatically, so export in it first. Import by hand after restoring |
| XnConvert | Settings and presets | |
| GitHub Desktop Plus | Repository list, aliases, groups and preferences | Sign in again after restoring |
| nomacs | `AppData\Roaming\nomacs\Image Lounge` | |
| FlyPhotos | `usersettings.json` | Installed and portable versions, not the Microsoft Store one |
| Windhawk | Mods, their source, settings and stored data | Restoring needs administrator permission. Exit it from its tray icon first |
| qBittorrent | Settings, torrent list, categories, RSS, search plugins, themes | Not the downloaded files. Keep those at the same paths |
| PotPlayer | Registry settings or `.ini`, playlists, skins | Files you added to its `Extension` folder aren't included |
| Internet Download Manager | Settings, categories, download list, scheduler, grabber projects | Partial downloads aren't included. The zip contains your registration details |
| OpenRGB | Settings, profiles and plugins | |

Use **Add app** for anything else: pick its settings folders, files or registry keys.

## Use

**Back up:** tick your apps, choose a folder that isn't on your Windows drive, click **Back up**.

**Restore:** install your apps first, open the **Restore** tab, pick the zip, tick what you want, click **Restore**.

- Your current settings are saved to a `BeforeRestore_*.zip` first. Restore that file to undo. If it can't be made, nothing is changed.
- Firewall rules are saved to `FirewallBeforeRestore_*.wfw` instead. Import that in Windows Defender Firewall with Advanced Security to undo.
- If your user name or an app's folder is different on the new PC, paths inside config files are updated.
- The app's own settings are in `.quick-app-backup.json` next to the exe. Keep them together.
- The list shows where each app keeps its settings and when it was last backed up to the chosen folder. Point at either one for details.

> **The zip isn't encrypted.** It can contain private data, such as your Syncthing key, ShareX upload logins and
> API keys in Cursor's `mcp.json`, and your IDM registration. Don't share it or put it somewhere public.

> **Syncthing:** the new PC takes over the old one's identity. Don't run both at the same time.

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
| `folder` | A folder. `*` works in its last name | `path`, `exclude`, `replace` (swap the whole folder instead of merging; needed for databases) |
| `file` | One file | `path` |
| `registry` | A key and everything below it | `path` |
| `extensions` | Extension list of a VS Code based editor | `path` to its `extensions.json`, `cli` |
| `vscode-state` | What one extension stored in `state.vscdb` | `path`, `key` (`publisher.name`) |
| `browser-extension` | Settings of a Chromium extension | `ids` |
| `export` | The newest file you exported from the app by hand | `patterns`, `folders`, `help`, `optional` |
| `firewall` | Windows Firewall rules | |

Paths can start with `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%`, `%DOCUMENTS%`, `%DESKTOP%`, `%DOWNLOADS%`, `%PROGRAMDATA%`,
`%PROGRAMFILES%`, `%PROGRAMFILES(X86)%` or `%INSTALL%`. `%INSTALL%` is the app's own folder and needs `"exe": "Name.exe"`.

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
