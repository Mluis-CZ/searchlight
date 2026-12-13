# Third-party notices

Searchlight is licensed under GPL-3.0 (see [LICENSE](LICENSE)). It includes or uses the components below,
each under its own licence.

## Preview viewer (`viewer-src/`, built into `src/Searchlight.App/Viewer/`)

| Component | Licence |
|---|---|
| [three.js](https://github.com/mrdoob/three.js) | MIT |
| [@mlightcad/cad-simple-viewer, data-model, three-renderer, mtext-parser, mtext-renderer](https://github.com/mlightcad) | MIT |
| [@mlightcad/libredwg-converter](https://github.com/mlightcad), [@mlightcad/libredwg-web](https://github.com/mlightcad) (LibreDWG, used for DWG) | GPL-3.0 |
| [occt-import-js](https://github.com/kovacsv/occt-import-js) (Open CASCADE, used for STEP/IGES) | LGPL-2.1 |
| [mammoth](https://github.com/mwilliamson/mammoth.js) (Word) | BSD-2-Clause |
| [SheetJS Community Edition](https://sheetjs.com) (`xlsx`, Excel) | Apache-2.0 |
| [lodash-es](https://lodash.com) | MIT |
| [@velipso/polybool](https://github.com/velipso/polybool) | 0BSD |
| [Liberation Sans](https://github.com/liberationfonts/liberation-fonts) 2.1.5 (text in DWG/DXF drawings) | SIL OFL 1.1 |

CAD fonts (SHX) are not included in this repository. The 2D viewer uses any fonts placed in
`viewer-src/public/fonts/` (see `npm run fetch-fonts`); you are responsible for the licence of fonts you add.

## App (.NET)

| Component | Licence |
|---|---|
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MIT |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore), Microsoft.Extensions.Logging.Abstractions | MIT |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) / SQLite | Apache-2.0 / public domain |
| [PdfPig](https://github.com/UglyToad/PdfPig) | Apache-2.0 |

Icons in `src/Searchlight.App/Assets/FluentColor/` are from
[Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) (MIT).
