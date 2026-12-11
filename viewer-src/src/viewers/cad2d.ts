import {
  AcApDocManager,
  MTEXT_RENDERER_WORKER_FILE,
  type AcApLayerInfo,
} from '@mlightcad/cad-simple-viewer';
import { AcDbDatabaseConverterManager, AcDbFileType } from '@mlightcad/data-model';
import { WarmLibreDwgConverter } from './warmDwgConverter';
import dwgParserWorkerUrl from '../workers/dwgParser.worker.ts?worker&url';
import { button, fetchBytes, toArrayBuffer } from '../fetchFile';
import { Superseded, type Viewer, type ViewerContext } from '../types';

const WORKERS = './workers/';

/**
 * DWG (LibreDWG → wasm, GPL) and DXF via the mlightcad viewer. Its own UI chrome is
 * off: we show only Fit and a Layers list, labelled with the host's translated strings.
 * Fonts come from the bundled ./fonts/ folder (absolute baseUrl of this page), never from a CDN.
 */
export class Cad2DViewer implements Viewer {
  readonly root = document.createElement('div');
  private readonly host = document.createElement('div');
  private readonly layersPanel = document.createElement('div');
  private manager: AcApDocManager | null = null;
  private opened = false;
  private unsubscribe: (() => void) | null = null;
  private dwg: WarmLibreDwgConverter | null = null;

  constructor() {
    this.root.className = 'viewer cad2d';
    this.host.className = 'cad-host';
    this.layersPanel.className = 'layers';
    this.layersPanel.hidden = true;
    this.root.append(this.host, this.layersPanel);
  }

  async show(ctx: ViewerContext): Promise<void> {
    const manager = this.ensureManager();
    const { bytes } = await fetchBytes(ctx);
    if (!ctx.isCurrent()) throw new Superseded();
    ctx.mark('fetched');
    ctx.progress(99);

    if (this.opened) {
      await manager.closeDocument();
      this.opened = false;
      if (!ctx.isCurrent()) throw new Superseded();
    }

    const ok = await manager.openDocument(ctx.msg.name, toArrayBuffer(bytes), {});
    this.opened = true;
    if (!ctx.isCurrent()) throw new Superseded();
    if (!ok) throw new Error('The drawing could not be read');
    ctx.mark('opened');

    button(ctx.toolbar, ctx.t('Fit'), () => manager.curView.zoomToFitDrawing());
    const layersButton = button(ctx.toolbar, ctx.t('Layers'), () => {
      this.layersPanel.hidden = !this.layersPanel.hidden;
      layersButton.setAttribute('aria-pressed', String(!this.layersPanel.hidden));
    }, !this.layersPanel.hidden);
    this.bindLayers(manager);
  }

  /** Creates the CAD viewer and loads LibreDWG before the first drawing is asked for. */
  warm(): void {
    this.ensureManager();
    this.dwg?.warm();
  }

  clear(): void {
    this.unsubscribe?.();
    this.unsubscribe = null;
    this.layersPanel.replaceChildren();
    if (this.manager && this.opened) {
      void this.manager.closeDocument();
      this.opened = false;
    }
  }

  private ensureManager(): AcApDocManager {
    if (this.manager) return this.manager;
    const dwgParser = dwgParserWorkerUrl;
    this.dwg = new WarmLibreDwgConverter(dwgParser);
    AcDbDatabaseConverterManager.instance.register(AcDbFileType.DWG, this.dwg);
    AcApDocManager.createInstance({
      container: this.host,
      autoResize: true,
      // Absolute: the MTEXT worker would resolve a relative URL against ./workers/.
      baseUrl: new URL('./', location.href).href,
      docsBaseUrl: new URL('./', location.href).href,
      simpleUi: false,
      builtinOpenFileDialog: false,
      disableExport: true,
      openFileProgressShowBrand: false,
      webworkerFileUrls: { dwgParser, mtextRender: WORKERS + MTEXT_RENDERER_WORKER_FILE },
    });
    this.manager = AcApDocManager.instance;
    return this.manager;
  }

  private bindLayers(manager: AcApDocManager): void {
    const store = manager.curDocument.layerStore;
    const render = (layers: AcApLayerInfo[]) => {
      const rows = [...layers]
        .sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true }))
        .map((layer) => {
          const label = document.createElement('label');
          const box = document.createElement('input');
          box.type = 'checkbox';
          box.checked = layer.isOn;
          box.addEventListener('change', () => store.setLayerOn(layer.name, box.checked));
          const swatch = document.createElement('span');
          swatch.className = 'swatch';
          swatch.style.background = layer.cssColor;
          const name = document.createElement('span');
          name.textContent = layer.name;
          label.append(box, swatch, name);
          return label;
        });
      this.layersPanel.replaceChildren(...rows);
    };
    render(store.getLayers());
    const listener = (args: { layers: AcApLayerInfo[] }) => render(args.layers);
    store.events.changed.addEventListener(listener);
    this.unsubscribe = () => store.events.changed.removeEventListener(listener);
  }
}
