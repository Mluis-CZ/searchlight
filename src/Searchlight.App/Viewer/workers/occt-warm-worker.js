// STEP/IGES reader worker that stays alive between previews (Searchlight).
// The stock occt-import-js worker calls occtimportjs() for every message, so each file
// instantiated the 7.6 MB OpenCascade wasm again; here it is created once and reused.
// Results come back as typed arrays and are transferred (no copy of big number arrays).
importScripts('occt-import-js.js');

let occtPromise = null;
function getOcct() {
  occtPromise ??= occtimportjs({ locateFile: (path) => path }).catch((err) => { occtPromise = null; throw err; });
  return occtPromise;
}

onmessage = async (ev) => {
  const { id, type, format, buffer, params } = ev.data;
  if (type === 'warm') {
    try { await getOcct(); postMessage({ id, type: 'warm', success: true }); }
    catch (err) { postMessage({ id, type: 'warm', success: false, error: String(err) }); }
    return;
  }
  try {
    const occt = await getOcct();
    const result = occt.ReadFile(format, new Uint8Array(buffer), params ?? null);
    if (!result || !result.success) { postMessage({ id, success: false }); return; }
    const transfer = [];
    const meshes = result.meshes.map((m) => {
      const position = new Float32Array(m.attributes.position.array);
      const normalArray = m.attributes.normal?.array;
      const normal = normalArray && normalArray.length === m.attributes.position.array.length ? new Float32Array(normalArray) : null;
      const index = new Uint32Array(m.index.array);
      transfer.push(position.buffer, index.buffer);
      if (normal) transfer.push(normal.buffer);
      return { name: m.name ?? '', color: m.color ?? null, position, normal, index };
    });
    postMessage({ id, success: true, meshes }, transfer);
  } catch (err) {
    postMessage({ id, success: false, error: String(err && err.message || err) });
  }
};
