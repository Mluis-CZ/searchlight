/// <reference lib="webworker" />
// DWG parser worker with LibreDWG loaded once. The stock worker calls LibreDwg.create() for
// every drawing, and create() always instantiates a fresh 8 MB wasm module (its singleton check
// only runs afterwards), so each parse re-downloaded and re-compiled LibreDWG. Same protocol
// (AcDbBaseWorker), same parse function — only create() is memoised.
import { LibreDwg } from '@mlightcad/libredwg-web';
import { AcDbBaseWorker } from '../../node_modules/@mlightcad/data-model/lib/converter/worker/AcDbBaseWorker.js';
import { parseLibreDwgFile } from '../../node_modules/@mlightcad/libredwg-converter/lib/AcDbLibreDwgConverterUtil.js';

const create = LibreDwg.create.bind(LibreDwg);
let instance: ReturnType<typeof create> | null = null;
LibreDwg.create = (filepath?: string) => {
  instance ??= create(filepath).catch((err: unknown) => { instance = null; throw err; });
  return instance;
};

class DwgParserWorker extends AcDbBaseWorker<ArrayBuffer, unknown> {
  protected async executeTask(data: ArrayBuffer) {
    const result = await parseLibreDwgFile(data);
    return { model: result.database, data: result.stats };
  }
}

new DwgParserWorker();
