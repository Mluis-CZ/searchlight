import { fetchBytes } from '../fetchFile';
import type { Viewer, ViewerContext } from '../types';

/** Must match Searchlight.Core.Preview.PreviewPolicy.TextPreviewBytes. */
const TEXT_PREVIEW_BYTES = 2 * 1024 * 1024;

export class TextViewer implements Viewer {
  readonly root = document.createElement('div');

  constructor() {
    this.root.className = 'viewer text';
  }

  async show(ctx: ViewerContext): Promise<void> {
    const { bytes, truncated } = await fetchBytes(ctx, TEXT_PREVIEW_BYTES);
    if (!ctx.isCurrent()) return;
    let text = decode(bytes);
    if (truncated) {
      // Don't show half a line at the cut.
      const cut = text.lastIndexOf('\n');
      if (cut > 0) text = text.slice(0, cut);
    }
    const lines = text.split(/\r\n|\r|\n/);
    if (lines.length > 1 && lines[lines.length - 1] === '') lines.pop(); // a final newline is not a line
    const gutter = document.createElement('pre');
    gutter.className = 'gutter';
    gutter.textContent = Array.from({ length: lines.length }, (_, i) => String(i + 1)).join('\n');
    const body = document.createElement('pre');
    body.textContent = lines.join('\n');
    this.root.replaceChildren(gutter, body);
    this.root.scrollTo(0, 0);
    ctx.setNote(truncated ? ctx.t('Showing the first 2 MB') : null);
  }

  clear(): void {
    this.root.replaceChildren();
  }
}

/** BOM → UTF-16/UTF-8; otherwise strict UTF-8, falling back to Central European Windows-1250. */
export function decode(bytes: Uint8Array): string {
  if (bytes[0] === 0xff && bytes[1] === 0xfe) return new TextDecoder('utf-16le').decode(bytes.subarray(2));
  if (bytes[0] === 0xfe && bytes[1] === 0xff) return new TextDecoder('utf-16be').decode(bytes.subarray(2));
  if (bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf) return new TextDecoder('utf-8').decode(bytes.subarray(3));
  try {
    return new TextDecoder('utf-8', { fatal: true }).decode(trimPartialUtf8(bytes));
  } catch {
    return new TextDecoder('windows-1250').decode(bytes);
  }
}

/** A 2 MB cut can split a multi-byte UTF-8 character; drop the incomplete tail. */
function trimPartialUtf8(bytes: Uint8Array): Uint8Array {
  let end = bytes.length;
  for (let i = 1; i <= 3 && end - i >= 0; i++) {
    const b = bytes[end - i];
    if ((b & 0xc0) === 0x80) continue; // continuation byte
    const need = b >= 0xf0 ? 4 : b >= 0xe0 ? 3 : b >= 0xc0 ? 2 : 1;
    return need > i ? bytes.subarray(0, end - i) : bytes;
  }
  return bytes;
}
