import { Superseded, type ViewerContext } from './types';

/**
 * Reads the previewed file with progress. `maxBytes` stops early (text preview); the
 * returned `truncated` flag says whether the file was longer.
 */
/**
 * Files above this size are read in Range pieces of this size. WebView2 keeps delivering a
 * response the page has dropped until its buffered data is drained (~6 ms per MB measured), so
 * one big response would hold up the next preview by seconds; a piece bounds that to ~0.1 s.
 */
export const PIECE_BYTES = 16 * 1024 * 1024;

export async function fetchBytes(ctx: ViewerContext, maxBytes?: number): Promise<{ bytes: Uint8Array; truncated: boolean }> {
  const size = ctx.msg.size ?? 0;
  if (!maxBytes && size > PIECE_BYTES) {
    const pieces = await fetchInPieces(ctx);
    if (pieces) return { bytes: pieces, truncated: false };
  }
  const headers: HeadersInit = maxBytes ? { Range: `bytes=0-${maxBytes - 1}` } : {};
  const res = await fetch(ctx.msg.url, { signal: ctx.signal, headers });
  if (!ctx.isCurrent()) throw new Superseded();
  if (!res.ok && res.status !== 206) {
    throw new Error(res.status === 504 ? 'timeout' : `HTTP ${res.status}`);
  }

  const total = Number(res.headers.get('Content-Length')) || ctx.msg.size || 0;
  const fullSize = parseTotal(res.headers.get('Content-Range')) ?? ctx.msg.size ?? total;
  const limit = maxBytes ?? Number.POSITIVE_INFINITY;
  const reader = res.body!.getReader();
  const chunks: Uint8Array[] = [];
  let received = 0;
  let lastPct = -1;
  for (;;) {
    const { done, value } = await reader.read();
    if (!ctx.isCurrent()) { void reader.cancel(); throw new Superseded(); }
    if (done) break;
    chunks.push(value);
    received += value.length;
    if (total > 0) {
      const pct = Math.min(99, Math.floor((received * 100) / total));
      if (pct !== lastPct) { lastPct = pct; ctx.progress(pct); }
    }
    if (received >= limit) { void reader.cancel(); break; }
  }

  let bytes = concat(chunks, received);
  let truncated = false;
  if (bytes.length > limit) { bytes = bytes.subarray(0, limit); truncated = true; }
  if (maxBytes && fullSize > bytes.length) truncated = true;
  return { bytes, truncated };
}

/**
 * Reads the file as Range pieces straight into one buffer, asking for the next piece while the
 * current one streams (two in flight keep the throughput of one big response). The first piece's
 * Content-Range gives the real length (the index size is only a hint). Returns null when the
 * server ignores Range (the caller then reads the whole response).
 */
async function fetchInPieces(ctx: ViewerContext): Promise<Uint8Array | null> {
  const request = (start: number, end: number) =>
    fetch(ctx.msg.url, { signal: ctx.signal, headers: { Range: `bytes=${start}-${end}` } });
  let out: Uint8Array | null = null;
  let size = Number.POSITIVE_INFINITY;
  let received = 0;
  let lastPct = -1;
  let pending: Promise<Response> | null = request(0, PIECE_BYTES - 1);
  try {
    while (pending) {
      const res = await pending;
      pending = null;
      if (!ctx.isCurrent()) { void res.body?.cancel(); throw new Superseded(); }
      if (res.status !== 206) {
        void res.body?.cancel();
        if (received === 0 && res.ok) return null;
        throw new Error(res.status === 504 ? 'timeout' : `HTTP ${res.status}`);
      }
      const total = parseTotal(res.headers.get('Content-Range'));
      if (total === null || (out !== null && total !== size)) {
        void res.body?.cancel();
        throw new Error('The file changed while it was read');
      }
      if (out === null) { size = total; out = new Uint8Array(size); }
      const pieceEnd = Math.min(size, received + PIECE_BYTES);
      if (pieceEnd < size) pending = request(pieceEnd, Math.min(size, pieceEnd + PIECE_BYTES) - 1);

      const reader = res.body!.getReader();
      for (;;) {
        const { done, value } = await reader.read();
        if (!ctx.isCurrent()) { void reader.cancel(); throw new Superseded(); }
        if (done) break;
        if (received + value.length > pieceEnd) { void reader.cancel(); throw new Error('Unexpected response length'); }
        out.set(value, received);
        received += value.length;
        const pct = Math.min(99, Math.floor((received * 100) / size));
        if (pct !== lastPct) { lastPct = pct; ctx.progress(pct); }
      }
      if (received !== pieceEnd) throw new Error('The file ended early');
    }
  } finally {
    // A piece asked for ahead is dropped with its body when the read stops early.
    void pending?.then((r) => r.body?.cancel(), () => undefined);
  }
  return out ?? new Uint8Array(0);
}

function parseTotal(contentRange: string | null): number | null {
  const m = contentRange?.match(/\/(\d+)$/);
  return m ? Number(m[1]) : null;
}

function concat(chunks: Uint8Array[], length: number): Uint8Array {
  if (chunks.length === 1) return chunks[0];
  const out = new Uint8Array(length);
  let offset = 0;
  for (const c of chunks) { out.set(c, offset); offset += c.length; }
  return out;
}

/** An ArrayBuffer holding exactly these bytes (loaders want a whole buffer). */
export function toArrayBuffer(bytes: Uint8Array): ArrayBuffer {
  return bytes.byteOffset === 0 && bytes.byteLength === bytes.buffer.byteLength
    ? (bytes.buffer as ArrayBuffer)
    : (bytes.slice().buffer as ArrayBuffer);
}

export function button(toolbar: HTMLElement, label: string, onClick: () => void, pressed?: boolean): HTMLButtonElement {
  const b = document.createElement('button');
  b.type = 'button';
  b.textContent = label;
  if (pressed !== undefined) b.setAttribute('aria-pressed', String(pressed));
  b.addEventListener('click', onClick);
  toolbar.append(b);
  return b;
}
