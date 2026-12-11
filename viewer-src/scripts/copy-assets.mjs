// Copies worker scripts + wasm from node_modules into public/workers/ before dev/build,
// so they ship next to index.html (no CDN, no runtime download).
import { copyFile, mkdir } from 'node:fs/promises';
import { join } from 'node:path';

const root = join(import.meta.dirname, '..');
const out = join(root, 'public', 'workers');
const files = [
  ['node_modules/@mlightcad/cad-simple-viewer/dist/mtext-renderer-worker.js', 'mtext-renderer-worker.js'],
  ['src/workers/occt-warm-worker.js', 'occt-warm-worker.js'], // plain classic worker, copied as-is
  ['node_modules/occt-import-js/dist/occt-import-js.js', 'occt-import-js.js'],
  ['node_modules/occt-import-js/dist/occt-import-js.wasm', 'occt-import-js.wasm'],
];

await mkdir(out, { recursive: true });
for (const [from, to] of files) {
  await copyFile(join(root, from), join(out, to));
}
console.log(`copied ${files.length} worker assets -> public/workers`);
