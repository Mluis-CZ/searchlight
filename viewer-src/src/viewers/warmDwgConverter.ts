import { acdbCreateWorkerApi, AcDbOpenDatabaseError, type AcDbParsingTaskResult, type AcDbWorkerApi } from '@mlightcad/data-model';
import { AcDbLibreDwgConverter } from '@mlightcad/libredwg-converter';
import type { DwgDatabase } from '@mlightcad/libredwg-web';

/** Parses per worker before it is replaced (LibreDWG's wasm heap only grows). */
const MAX_PARSES_PER_WORKER = 20;
/** A drawing this big leaves a large heap behind: start the next one with a fresh worker. */
const RECYCLE_AFTER_BYTES = 64 * 1024 * 1024;
/** One manager serves every drawing, so its timeout is the largest one a drawing can get. */
const WORKER_TIMEOUT_MS = 10 * 60 * 1000;
/** Smallest valid input: makes the worker load and compile LibreDWG without real work. */
const WARM_UP_DXF = new TextEncoder().encode('  0\nSECTION\n  2\nENTITIES\n  0\nENDSEC\n  0\nEOF\n');

/**
 * The stock converter starts a new parser worker for every drawing and terminates it after,
 * so each preview downloads, compiles and initialises the 8 MB LibreDWG wasm again. This one
 * keeps one worker (and its compiled LibreDWG instance) alive between drawings, recycling it
 * after many parses, a huge file, a failure, or when a parse is still running (superseded).
 */
export class WarmLibreDwgConverter extends AcDbLibreDwgConverter {
  private api: AcDbWorkerApi | null = null;
  private parses = 0;
  private busy = false;

  constructor(private readonly workerUrl: string) {
    super({ convertByEntityType: false, useWorker: true, parserWorkerUrl: workerUrl });
  }

  /** Loads the worker and LibreDWG now, so the first drawing doesn't wait for it. */
  warm(): void {
    if (this.api) return;
    void this.run(WARM_UP_DXF.slice().buffer, true).catch(() => { /* next parse retries */ });
  }

  protected override async parse(data: ArrayBuffer, timeout?: number): Promise<AcDbParsingTaskResult<DwgDatabase>> {
    void timeout;
    const result = await this.run(data, false);
    AcDbOpenDatabaseError.throwOnWorkerParseFailure(result);
    return result.data as AcDbParsingTaskResult<DwgDatabase>;
  }

  private async run(data: ArrayBuffer, warmUp: boolean) {
    // A parse still running belongs to a superseded preview: don't queue behind it.
    if (this.busy || this.parses >= MAX_PARSES_PER_WORKER) this.recycle();
    const big = data.byteLength >= RECYCLE_AFTER_BYTES;
    const api = (this.api ??= acdbCreateWorkerApi({ workerUrl: this.workerUrl, timeout: WORKER_TIMEOUT_MS, maxConcurrentWorkers: 1 }));
    this.busy = true;
    try {
      const result = await api.execute(data);
      if (!warmUp) this.parses++;
      // A failed or huge parse may leave a broken or bloated heap (the warm-up input may simply not parse).
      if ((!result.success && !warmUp) || big) this.recycleIf(api);
      return result;
    } catch (err) {
      this.recycleIf(api);
      throw err;
    } finally {
      if (this.api === api) this.busy = false;
    }
  }

  private recycleIf(api: AcDbWorkerApi): void {
    if (this.api === api) this.recycle();
  }

  private recycle(): void {
    this.api?.destroy();
    this.api = null;
    this.parses = 0;
    this.busy = false;
  }
}
