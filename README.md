# Searchlight

**Instant file search and preview for Windows: local folders and network shares, one keystroke away.**

Press <kbd>Ctrl</kbd>+<kbd>Space</kbd> anywhere and type. Searchlight finds files across your folders and
network shares in milliseconds. It searches its own local index, so it never waits on the network.
Then it shows you the file: 3D models, CAD drawings, PDFs, Office documents and images open in a
movable preview window, without launching another program.

> Windows 10/11 x64 · free and open source (GPL-3.0)

## Features

- **Fast search over many locations.** Add any mix of local folders and network shares (`\\server\share`). Each
  one is indexed locally in SQLite FTS5, so search results come back in well under 100 ms even with hundreds of
  thousands of files. Changes are picked up live, with a background reconcile every 30 minutes.
  System and app folders are skipped, even when a location is a whole drive: Windows, Program Files, ProgramData,
  each profile's AppData and tool caches, and `node_modules`, `.git` and `__pycache__` anywhere. The folders
  themselves still show up in results. To search inside one of them, add it as its own location.
- **A launcher that stays out of the way.** <kbd>Ctrl</kbd>+<kbd>Space</kbd> opens a Windows 11 style launcher,
  or a right-hand drawer if you prefer. It is keyboard-first: arrows to move, <kbd>Enter</kbd> to open,
  <kbd>Ctrl</kbd>+<kbd>Enter</kbd> to open the folder. It lives in the tray.
- **Typed filters** you can combine with the words you search for:

  | Filter | Example | Finds |
  |---|---|---|
  | `ext:` | `ext:dwg,pdf` | only these file types |
  | `in:` | `in:"Team Photos"` | only one location |
  | `size:` | `size:>10MB`, `size:1MB-20MB` | files by size |
  | `modified:` | `modified:week` | files changed today, this week, month or year |
  | `text:` | `text:invoice 2024` | words inside PDFs, Office and text files |
  | `changed:` | `changed:` | the newest changes first |
  | `dupes:` | `dupes:` | files with the same name and size in several places |

- **Preview window.** Move it, resize it, maximise it, or keep it next to the results:
  - 3D: STEP, IGES, STL, OBJ, glTF/GLB, 3MF, PLY, FBX (three.js + OpenCascade)
  - 2D CAD: DWG and DXF
  - PDF, Word, Excel, PowerPoint and Outlook messages, images, video, audio, text and code
- **Gallery view** with thumbnails, **favourites**, recent files and search history.
- **English and Czech** interface, light and dark themes.
- **Signed self-updates.** It installs an update from an update folder only when the update is signed by the
  publisher's certificate.

## Install

Download `Searchlight-vX.Y.Z-Setup.exe` from [Releases](../../releases) and run it. No administrator rights
are needed: it installs for the current user.

Windows may show "Windows protected your PC" / "unknown publisher". That happens because the installer is
signed with the author's own certificate, not a paid one. Choose **More info → Run anyway**.

On first start, open the side panel (<kbd>Ctrl</kbd>+<kbd>B</kbd>) → **Locations** → **Add location**, and
pick the folders or shares you want to search.

### For organisations

A `company.json` can pre-configure locations, exclusions and an update folder for every PC. See
[installer/company.sample.json](installer/company.sample.json). Put it in `%ProgramData%\Searchlight\` (it is
used only when owned by Administrators) or pass it to `scripts/release.ps1 -CompanyConfig` to pack it into
your own installer. When you copy a new `Searchlight-vX.Y.Z-Setup.exe` into the update folder, every PC is
offered the update.

## Privacy

Searchlight makes no network connections of its own. The index, settings and logs stay in
`%LOCALAPPDATA%\Searchlight`. It reads only the locations you add, and never changes or deletes your files.
Removing a location deletes only its local index.

## Build from source

Requirements: Windows 10/11, the .NET 10 SDK and the Windows App SDK 1.6 (restored by NuGet).

```powershell
dotnet build Searchlight.sln -c Debug
dotnet test Searchlight.sln -c Debug --no-build
```

The preview page in `src/Searchlight.App/Viewer` is built output from `viewer-src/`. If you change it, run
`npm ci && npm run build` there with Node 22. Installers are built with `scripts/release.ps1`, which needs
Inno Setup 6.

## Feedback

Bugs and ideas are welcome in [Issues](../../issues). If you find Searchlight useful, a ⭐ helps others find it.

## Licence

Copyright © 2026 Maykol Alberto Luis Nunez ([@Mluis-CZ](https://github.com/Mluis-CZ)).

Searchlight is free software under the [GNU General Public License v3.0](LICENSE). The DWG support uses
LibreDWG, which is GPL-3.0. Bundled third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
