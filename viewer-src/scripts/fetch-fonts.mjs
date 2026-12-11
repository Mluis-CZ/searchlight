// One-time (maintainer) step: download the CAD font subset into public/fonts/ so the
// viewer never fetches fonts at runtime. The output is committed; normal builds do not
// run this script. Source: the font repository the mlightcad viewer uses by default.
import { mkdir, writeFile } from 'node:fs/promises';
import { join } from 'node:path';

const SOURCE = 'https://cdn.jsdelivr.net/gh/mlightcad/cad-data@main/fonts/';
const OUT = join(import.meta.dirname, '..', 'public', 'fonts');
// Mesh fallback that covers Czech diacritics; it also answers for the viewer's default
// CJK fallback names so no multi-MB CJK font is needed.
const MESH_FALLBACK = 'arial.woff';
const FALLBACK_ALIASES = ['simsun', 'simhei', 'simkai', 'simfang', 'msyh', 'tahoma', 'verdana'];

await mkdir(OUT, { recursive: true });
const catalog = await (await fetch(SOURCE + 'fonts.json', { signal: AbortSignal.timeout(30000) })).json();
// CJK big fonts (entries with an encoding) are skipped: ~18 MB nobody here needs.
const wanted = catalog.filter((f) => (f.type === 'shx' && !f.encoding) || f.file === MESH_FALLBACK);

const kept = [];
const skipped = [];
let total = 0;
for (const font of wanted) {
  try {
    const res = await fetch(SOURCE + encodeURIComponent(font.file), { signal: AbortSignal.timeout(30000) });
    if (!res.ok) {
      skipped.push(`${font.file} (HTTP ${res.status})`);
      continue;
    }
    const bytes = new Uint8Array(await res.arrayBuffer());
    total += bytes.length;
    await writeFile(join(OUT, font.file), bytes);
    kept.push(font);
  } catch (err) {
    skipped.push(`${font.file} (${err.name})`);
  }
}

const fallback = kept.find((f) => f.file === MESH_FALLBACK);
if (!fallback) throw new Error('Mesh fallback font missing');
fallback.name = [...new Set([...fallback.name, ...FALLBACK_ALIASES])];

await writeFile(join(OUT, 'fonts.json'), JSON.stringify(kept, null, 2));
if (skipped.length) console.warn('Skipped: ' + skipped.join(', '));
console.log(`${kept.length} fonts, ${(total / 1048576).toFixed(1)} MB -> ${OUT}`);
