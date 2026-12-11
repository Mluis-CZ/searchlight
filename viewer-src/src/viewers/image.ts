import { button } from '../fetchFile';
import type { Viewer, ViewerContext } from '../types';

/** Image with wheel zoom to the cursor, drag pan, Fit and 100 %. */
export class ImageViewer implements Viewer {
  readonly root = document.createElement('div');
  private img: HTMLImageElement | null = null;
  private scale = 1;
  private x = 0;
  private y = 0;
  private fitted = true;

  constructor() {
    this.root.className = 'viewer image';
    this.root.addEventListener('wheel', (e) => this.onWheel(e), { passive: false });
    this.root.addEventListener('pointerdown', (e) => this.onPointerDown(e));
    new ResizeObserver(() => { if (this.fitted) this.fit(); }).observe(this.root);
  }

  async show(ctx: ViewerContext): Promise<void> {
    const img = new Image();
    img.decoding = 'async';
    img.draggable = false;
    img.alt = ctx.msg.name;
    await new Promise<void>((resolve, reject) => {
      img.onload = () => resolve();
      img.onerror = () => reject(new Error('unsupported image'));
      ctx.signal.addEventListener('abort', () => { img.src = ''; resolve(); });
      img.src = ctx.msg.url;
    });
    if (!ctx.isCurrent()) return;
    this.img = img;
    this.root.replaceChildren(img);
    button(ctx.toolbar, ctx.t('Fit'), () => this.fit());
    button(ctx.toolbar, '100 %', () => this.actual());
    const info = document.createElement('span');
    info.className = 'hint';
    info.textContent = `${img.naturalWidth} × ${img.naturalHeight} px`;
    ctx.toolbar.append(Object.assign(document.createElement('span'), { className: 'spacer' }), info);
    this.fit();
  }

  clear(): void {
    if (this.img) this.img.src = '';
    this.img = null;
    this.root.replaceChildren();
  }

  private fit(): void {
    const img = this.img;
    if (!img) return;
    const w = this.root.clientWidth, h = this.root.clientHeight;
    this.scale = Math.min(1, w / img.naturalWidth, h / img.naturalHeight) || 1;
    this.x = (w - img.naturalWidth * this.scale) / 2;
    this.y = (h - img.naturalHeight * this.scale) / 2;
    this.fitted = true;
    this.apply();
  }

  private actual(): void {
    if (!this.img) return;
    this.zoomAt(this.root.clientWidth / 2, this.root.clientHeight / 2, 1 / this.scale);
  }

  private zoomAt(cx: number, cy: number, factor: number): void {
    const next = Math.min(40, Math.max(0.02, this.scale * factor));
    const f = next / this.scale;
    this.x = cx - (cx - this.x) * f;
    this.y = cy - (cy - this.y) * f;
    this.scale = next;
    this.fitted = false;
    this.apply();
  }

  private onWheel(e: WheelEvent): void {
    if (!this.img) return;
    e.preventDefault();
    const rect = this.root.getBoundingClientRect();
    this.zoomAt(e.clientX - rect.left, e.clientY - rect.top, Math.exp(-e.deltaY * 0.0015));
  }

  private onPointerDown(e: PointerEvent): void {
    if (!this.img || e.button !== 0) return;
    const startX = e.clientX - this.x, startY = e.clientY - this.y;
    this.root.setPointerCapture(e.pointerId);
    this.root.classList.add('dragging');
    const move = (m: PointerEvent) => { this.x = m.clientX - startX; this.y = m.clientY - startY; this.fitted = false; this.apply(); };
    const up = () => {
      this.root.classList.remove('dragging');
      this.root.removeEventListener('pointermove', move);
      this.root.removeEventListener('pointerup', up);
      this.root.removeEventListener('pointercancel', up);
    };
    this.root.addEventListener('pointermove', move);
    this.root.addEventListener('pointerup', up);
    this.root.addEventListener('pointercancel', up);
  }

  private apply(): void {
    if (!this.img) return;
    this.img.style.transform = `translate(${this.x}px, ${this.y}px) scale(${this.scale})`;
    this.img.style.imageRendering = this.scale > 2 ? 'pixelated' : 'auto';
  }
}
