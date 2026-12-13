# Searchlight

Searchlight is a file search for Windows. Press <kbd>Ctrl</kbd>+<kbd>Space</kbd>, type part of a name, and
see the file without opening it. It searches local folders and network shares from its own index on your PC,
so results appear in milliseconds.

![The Searchlight window after Ctrl+Space](assets/screenshots/launcher.png)

![Search results with a 3D model in the preview panel](assets/screenshots/search-and-preview.png)

Windows 10 and 11 (x64). Free and open source under GPL-3.0.

## Features

- Search any number of folders, drives and network shares. New and changed files show up on their own.
- Narrow a search with filters:

  | Filter | Example |
  |---|---|
  | `ext:` file type | `ext:dwg,pdf` |
  | `in:` one location | `in:"Team Photos"` |
  | `size:` | `size:>10MB` |
  | `modified:` | `modified:week` |
  | `text:` words inside PDF and Office files | `text:invoice` |
  | `changed:` newest changes first | `changed:` |
  | `dupes:` same file in several places | `dupes:` |

- The preview panel shows the selected file: 3D models (STL, OBJ, 3MF, PLY, glTF, and STEP or IGES up to
  20 MB), DXF drawings, the saved picture in DWG and SolidWorks files, PDFs, images, SVG and video frames.

  ![A STEP assembly in the preview panel](assets/screenshots/step-in-panel.png)

- The gallery shows results as thumbnails.

  ![Gallery view](assets/screenshots/gallery.png)

- The full preview window (<kbd>Alt</kbd>+<kbd>P</kbd>) also opens DWG, FBX, Word, Excel, PowerPoint,
  Outlook messages, audio and text. It works offline.

  ![Full preview window with a STEP model](assets/screenshots/preview-window.png)

- Favourites, recent files, light and dark themes, English and Czech.

## Install

**With the installer:** download `Searchlight-vX.Y.Z-Setup.exe` from the
[latest release](https://github.com/Mluis-CZ/searchlight/releases/latest) and run it. Windows may say
"Windows protected your PC", because the installer is signed with a self-made certificate. Choose
**More info**, then **Run anyway**.

**From the command line:** paste this into PowerShell. It downloads the latest installer and opens it.

```powershell
$setup = "$env:TEMP\Searchlight-Setup.exe"; $release = Invoke-RestMethod https://api.github.com/repos/Mluis-CZ/searchlight/releases/latest; Invoke-WebRequest ($release.assets | Where-Object name -like "*-Setup.exe").browser_download_url -OutFile $setup -UseBasicParsing; Start-Process $setup
```

**From source:** see [Build](#build).

Then press <kbd>Ctrl</kbd>+<kbd>Space</kbd>, <kbd>Ctrl</kbd>+<kbd>B</kbd>, open **Locations** and add the
folders you want to search.

| Keys | Action |
|---|---|
| <kbd>Ctrl</kbd>+<kbd>Space</kbd> | open Searchlight |
| <kbd>Enter</kbd> / <kbd>Ctrl</kbd>+<kbd>Enter</kbd> | open the file / its folder |
| <kbd>Space</kbd> | quick peek |
| <kbd>Alt</kbd>+<kbd>P</kbd> | full preview |
| <kbd>Ctrl</kbd>+<kbd>D</kbd> | add to favourites |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>B</kbd> | preview panel |
| <kbd>Ctrl</kbd>+<kbd>B</kbd> | settings panel |

For several PCs, a `company.json` can preset locations and an update folder. See
[installer/company.sample.json](installer/company.sample.json).

## Privacy

Searchlight makes no network connections of its own and never changes your files. Its index and settings stay
in `%LOCALAPPDATA%\Searchlight`.

## Build

Install Git and the .NET 10 SDK, then open a new PowerShell window:

```powershell
winget install --id Git.Git -e
winget install --id Microsoft.DotNet.SDK.10 -e
```

Build Searchlight and start it:

```powershell
git clone https://github.com/Mluis-CZ/searchlight.git
cd searchlight
dotnet publish src/Searchlight.App/Searchlight.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o "$env:LOCALAPPDATA\Programs\Searchlight"
& "$env:LOCALAPPDATA\Programs\Searchlight\Searchlight.App.exe"
```

A copy built this way has no uninstall entry. To update it, close Searchlight, run `git pull`
and publish again.

For development:

```powershell
dotnet build Searchlight.sln -c Debug
dotnet test Searchlight.sln -c Debug --no-build
```

The preview page is built from `viewer-src/` with `npm ci && npm run build` (Node 22).

## Licence

Copyright © 2026 Maykol Alberto Luis Nunez ([@Mluis-CZ](https://github.com/Mluis-CZ)). GPL-3.0, see
[LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
