import { Superseded, type Viewer, type ViewerContext } from '../types';

/**
 * Edge's built-in PDF viewer (pages, zoom, search, print) inside a frame of this page. The host
 * used to navigate the whole WebView to the PDF, which threw away the viewer page with its warm
 * DWG/STEP readers: the next drawing after any PDF paid the full cold start again.
 */
export class PdfViewer implements Viewer {
  readonly root = document.createElement('div');
  private frame: HTMLIFrameElement | null = null;

  constructor() {
    this.root.className = 'viewer pdf';
  }

  async show(ctx: ViewerContext): Promise<void> {
    // The frame can't report HTTP errors: ask first, so an unreachable file falls back cleanly.
    const head = await fetch(ctx.msg.url, { method: 'HEAD', signal: ctx.signal });
    if (!ctx.isCurrent()) throw new Superseded();
    if (!head.ok) throw new Error(head.status === 504 ? 'timeout' : `HTTP ${head.status}`);

    const frame = document.createElement('iframe');
    frame.title = ctx.msg.name;
    this.frame = frame;
    await new Promise<void>((resolve, reject) => {
      frame.onload = () => resolve();
      frame.onerror = () => reject(new Error('The PDF could not be shown'));
      ctx.signal.addEventListener('abort', () => reject(new Superseded()), { once: true });
      frame.src = ctx.msg.url;
      this.root.replaceChildren(frame);
    });
  }

  clear(): void {
    this.frame?.removeAttribute('src');
    this.frame = null;
    this.root.replaceChildren();
  }
}
