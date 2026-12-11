# Searchlight preview viewer

Static web page shown inside the preview window's WebView2 (`https://viewer.searchlight/index.html`).
It renders 3D models (three.js; STEP/IGES via occt-import-js wasm), DWG/DXF (mlightcad
viewer; DWG through LibreDWG wasm), images, audio/video, text, and Word/Excel files when Windows has
no preview handler for them (mammoth for .docx, SheetJS for .xlsx/.xls/.xlsm). Everything ships in the
app: no CDN, no runtime downloads.

The **built output is committed** to `src/Searchlight.App/Viewer/`, so `dotnet build` and
`scripts\release.ps1` never need Node. Rebuild only when you change this folder:

```powershell
cd viewer-src
npm ci          # .npmrc sets legacy-peer-deps (mlightcad peer pins differ by one patch)
npm run build   # copies worker/wasm assets, type-checks, writes ..\src\Searchlight.App\Viewer
```

Then commit the changed files under `src/Searchlight.App/Viewer/`.

## Dev loop

`npm run dev`, then open `http://localhost:5173/?dev=/samples/part.stl&kind=model3d`
(`kind` = model3d | cad2d | image | video | audio | text, optional `theme=light`). Put
sample files in `viewer-src/samples/` (git-ignored). Vite can't serve file names with `#`
or `%`; rename such samples.

## Host contract

Host → page (`PostWebMessageAsJson`): `{ type:'load', requestId, kind, url, name, ext, size,
theme, strings }`, `{ type:'unload' }`, `{ type:'theme', theme }`.
Page → host: `{ type:'ready'|'loaded'|'error'|'progress'|'key', requestId, message?, percent?, key? }`.
The C# side lives in `Searchlight.Core/Preview/PreviewMessages.cs`.

## Fonts

`public/fonts/` is a committed subset of the mlightcad font repository (SHX fonts without
the CJK big fonts, plus `arial.woff`, which also stands in for the CJK default fallback
names). Refresh with `npm run fetch-fonts` (needs internet; maintainers only).

## Licenses

See [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md). LibreDWG (`@mlightcad/libredwg-web`, used for
DWG) is GPL-3.0, which is why Searchlight is GPL-3.0. The CAD fonts fetched by `npm run fetch-fonts`
include Autodesk/Microsoft fonts redistributed by the mlightcad project, so they are not part of the
public source.
