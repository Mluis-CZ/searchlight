import './style.css';
import { Superseded, type HostMessage, type Kind, type LoadMessage, type Viewer, type ViewerContext } from './types';
import { ImageViewer } from './viewers/image';
import { MediaViewer } from './viewers/media';
import { PdfViewer } from './viewers/pdf';
import { TextViewer } from './viewers/text';

declare global {
  interface Window {
    chrome?: { webview?: { postMessage(message: unknown): void; addEventListener(type: 'message', listener: (e: MessageEvent) => void): void } };
  }
}

// The launcher's preview panel shows models small: no toolbar or notes there.
if (new URLSearchParams(location.search).has('compact')) document.documentElement.dataset.compact = '1';

const stage = document.getElementById('stage')!;
const toolbar = document.getElementById('toolbar')!;
const note = document.getElementById('note')!;

const viewers = new Map<Kind, Viewer>();
let active: Viewer | null = null;
let latestRequestId = 0;
let controller: AbortController | null = null;
/** The load in progress (warm-up waits for it, so it never slows down what the user asked for). */
let loading: Promise<void> = Promise.resolve();

function post(message: Record<string, unknown>): void {
  if (window.chrome?.webview) window.chrome.webview.postMessage(message);
  else console.log('[viewer → host]', message);
}

async function viewerFor(kind: Kind): Promise<Viewer | null> {
  const existing = viewers.get(kind);
  if (existing) return existing;
  let viewer: Viewer;
  switch (kind) {
    case 'image': viewer = new ImageViewer(); break;
    case 'video': case 'audio': viewer = new MediaViewer(); break;
    case 'text': viewer = new TextViewer(); break;
    case 'pdf': viewer = new PdfViewer(); break;
    // The heavy viewers are split out so image/text previews never download them.
    case 'model3d': viewer = new (await import('./viewers/model3d')).Model3DViewer(); break;
    case 'cad2d': viewer = new (await import('./viewers/cad2d')).Cad2DViewer(); break;
    case 'office': viewer = new (await import('./viewers/office')).OfficeViewer(); break;
    default: return null;
  }
  viewer.root.hidden = true;
  stage.append(viewer.root);
  viewers.set(kind, viewer);
  if (kind === 'video' || kind === 'audio') { viewers.set('video', viewer); viewers.set('audio', viewer); }
  return viewer;
}

function applyTheme(theme: 'light' | 'dark'): void {
  document.documentElement.dataset.theme = theme;
  for (const v of new Set(viewers.values())) v.applyTheme?.(theme);
}

function reset(): void {
  controller?.abort();
  controller = null;
  active?.clear();
  if (active) active.root.hidden = true;
  active = null;
  toolbar.replaceChildren();
  note.hidden = true;
}

function load(msg: LoadMessage): Promise<void> {
  const run = loadCore(msg);
  loading = run;
  return run;
}

/** Host asked to pre-load readers (preview window opened): after the current load, when idle. */
function warm(kinds: Kind[]): void {
  void loading.finally(() => setTimeout(async () => {
    for (const kind of kinds) {
      try { (await viewerFor(kind))?.warm?.(); } catch (err) { console.warn('warm-up failed', kind, err); }
    }
  }, 300));
}

async function loadCore(msg: LoadMessage): Promise<void> {
  if (msg.requestId < latestRequestId) return; // older than what we already show
  latestRequestId = msg.requestId;
  reset();
  applyTheme(msg.theme);

  const abort = new AbortController();
  controller = abort;
  const isCurrent = () => msg.requestId === latestRequestId && !abort.signal.aborted;
  const started = performance.now();
  const ctx: ViewerContext = {
    msg,
    signal: abort.signal,
    isCurrent,
    progress: (percent) => { if (isCurrent()) post({ type: 'progress', requestId: msg.requestId, percent }); },
    t: (english) => msg.strings?.[english] ?? english,
    mark: (stage) => post({ type: 'perf', requestId: msg.requestId, message: stage, ms: Math.round(performance.now() - started) }),
    setNote: (text) => { if (!isCurrent()) return; note.textContent = text ?? ''; note.hidden = !text; },
    toolbar,
  };

  try {
    const viewer = await viewerFor(msg.kind);
    if (!isCurrent()) return;
    if (!viewer) throw new Error(`No viewer for ${msg.kind}`);
    ctx.mark('module ready');
    active = viewer;
    viewer.root.hidden = false;
    await viewer.show(ctx);
    if (isCurrent()) post({ type: 'loaded', requestId: msg.requestId });
  } catch (err) {
    if (err instanceof Superseded || !isCurrent()) return;
    if ((err as Error)?.name === 'AbortError') return;
    console.error(err);
    post({ type: 'error', requestId: msg.requestId, message: String((err as Error)?.message ?? err) });
  }
}

function onHostMessage(data: HostMessage): void {
  if (!data || typeof data !== 'object') return;
  switch (data.type) {
    case 'load': void load(data); break;
    case 'unload':
      // Aborting the controller makes the in-flight load non-current.
      latestRequestId = Math.max(latestRequestId, data.requestId ?? 0);
      reset();
      break;
    case 'theme': applyTheme(data.theme); break;
    case 'warm': warm(data.kinds ?? []); break;
  }
}

window.chrome?.webview?.addEventListener('message', (e) => onHostMessage(e.data as HostMessage));
document.addEventListener('contextmenu', (e) => e.preventDefault());
// Esc / F11 belong to the host window.
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' || e.key === 'F11') post({ type: 'key', requestId: 0, message: e.key });
});

// Dev-only hook: http://localhost:5173/?dev=/@fs/C:/samples/part.stl&kind=model3d
if (import.meta.env.DEV) {
  const params = new URLSearchParams(location.search);
  const path = params.get('dev'); // already decoded by URLSearchParams
  if (path) {
    const name = path.split('/').pop() ?? 'file';
    const url = path.slice(0, path.length - name.length) + encodeURIComponent(name);
    const ext = name.includes('.') ? name.slice(name.lastIndexOf('.')).toLowerCase() : '';
    void load({ type: 'load', requestId: 1, kind: (params.get('kind') ?? 'model3d') as Kind, url, name, ext,
      size: null, theme: (params.get('theme') as 'light' | 'dark') ?? 'dark', strings: {} });
  }
}

post({ type: 'ready', requestId: 0 });
