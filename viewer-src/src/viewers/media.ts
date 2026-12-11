import type { Viewer, ViewerContext } from '../types';

/** Native HTML5 player; the host serves byte ranges so seeking works. */
export class MediaViewer implements Viewer {
  readonly root = document.createElement('div');
  private element: HTMLMediaElement | null = null;

  constructor() {
    this.root.className = 'viewer media';
  }

  async show(ctx: ViewerContext): Promise<void> {
    const el = document.createElement(ctx.msg.kind === 'audio' ? 'audio' : 'video');
    el.controls = true;
    el.preload = 'metadata';
    this.element = el;
    this.root.replaceChildren(el);
    await new Promise<void>((resolve, reject) => {
      el.onloadedmetadata = () => resolve();
      el.onerror = () => reject(new Error(`unsupported media (${el.error?.message || el.error?.code || 'codec'})`));
      ctx.signal.addEventListener('abort', () => resolve());
      el.src = ctx.msg.url;
    });
  }

  clear(): void {
    if (this.element) {
      this.element.pause();
      this.element.removeAttribute('src');
      this.element.load(); // releases the decoder and the open request
    }
    this.element = null;
    this.root.replaceChildren();
  }
}
