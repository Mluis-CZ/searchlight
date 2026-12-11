import { fetchBytes } from '../fetchFile';
import type { Viewer, ViewerContext } from '../types';

/** Big sheets: only the first rows are parsed and shown (parsing the rest would take seconds). */
const MAX_ROWS = 5000;
const MAX_COLUMNS = 200;

/**
 * Offline fallback when Windows has no preview handler for an Office file (no Office installed,
 * handler disabled or timed out): Word documents through mammoth, workbooks through SheetJS
 * (sheet tabs, first 5,000 rows). Layout is approximate; the host offers "Open" for the real thing.
 */
export class OfficeViewer implements Viewer {
  readonly root = document.createElement('div');

  constructor() {
    this.root.className = 'viewer office';
  }

  async show(ctx: ViewerContext): Promise<void> {
    const ext = ctx.msg.ext.toLowerCase();
    const { bytes } = await fetchBytes(ctx);
    if (!ctx.isCurrent()) return;
    ctx.mark('fetched');
    if (ext === '.docx' || ext === '.docm') await this.showDocument(ctx, bytes);
    else await this.showWorkbook(ctx, bytes);
    ctx.mark('converted');
  }

  private async showDocument(ctx: ViewerContext, bytes: Uint8Array): Promise<void> {
    const mammoth = await import('mammoth');
    const buffer = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
    const { value } = await mammoth.convertToHtml({ arrayBuffer: buffer });
    if (!ctx.isCurrent()) return;
    const template = document.createElement('template');
    template.innerHTML = value;
    // The preview is read-only: links would only navigate away (the host blocks them anyway).
    template.content.querySelectorAll('a').forEach(a => a.removeAttribute('href'));
    this.root.classList.remove('workbook');
    const page = document.createElement('article');
    page.className = 'page';
    page.append(template.content);
    this.root.replaceChildren(page);
    this.root.scrollTo(0, 0);
    ctx.setNote(null);
  }

  private async showWorkbook(ctx: ViewerContext, bytes: Uint8Array): Promise<void> {
    const XLSX = await import('xlsx');
    const book = XLSX.read(bytes, { type: 'array', sheetRows: MAX_ROWS + 1, cellDates: true, dense: true });
    if (!ctx.isCurrent()) return;

    const table = document.createElement('div');
    table.className = 'sheet';
    const tabs = document.createElement('nav');
    tabs.className = 'tabs';
    const render = (name: string) => {
      const sheet = book.Sheets[name];
      const rows = XLSX.utils.sheet_to_json<unknown[]>(sheet, { header: 1, raw: false, blankrows: true, defval: '' });
      const truncated = rows.length > MAX_ROWS;
      table.replaceChildren(buildTable(rows.slice(0, MAX_ROWS)));
      table.scrollTo(0, 0);
      for (const tab of tabs.children) tab.classList.toggle('active', (tab as HTMLElement).dataset.name === name);
      ctx.setNote(truncated ? ctx.t('Showing the first 5,000 rows') : null);
    };
    for (const name of book.SheetNames) {
      const tab = document.createElement('button');
      tab.textContent = name;
      tab.dataset.name = name;
      tab.addEventListener('click', () => render(name));
      tabs.append(tab);
    }
    tabs.hidden = book.SheetNames.length < 2;
    this.root.classList.add('workbook');
    this.root.replaceChildren(table, tabs);
    if (book.SheetNames.length > 0) render(book.SheetNames[0]);
  }

  clear(): void {
    this.root.replaceChildren();
  }
}

function buildTable(rows: unknown[][]): HTMLTableElement {
  const columns = Math.min(MAX_COLUMNS, rows.reduce((max, r) => Math.max(max, r.length), 0));
  const table = document.createElement('table');
  const head = table.createTHead().insertRow();
  head.append(document.createElement('th'));
  for (let c = 0; c < columns; c++) {
    const th = document.createElement('th');
    th.textContent = columnName(c);
    head.append(th);
  }
  const body = table.createTBody();
  rows.forEach((row, r) => {
    const tr = body.insertRow();
    const th = document.createElement('th');
    th.textContent = String(r + 1);
    tr.append(th);
    for (let c = 0; c < columns; c++) {
      const td = tr.insertCell();
      const value = row[c];
      td.textContent = value == null ? '' : String(value);
      if (typeof value === 'string' && /^-?[\d\s.,]+%?$/.test(value) && value.trim() !== '') td.className = 'num';
    }
  });
  return table;
}

/** 0 → A, 25 → Z, 26 → AA … */
export function columnName(index: number): string {
  let name = '';
  for (let n = index + 1; n > 0; n = Math.floor((n - 1) / 26)) name = String.fromCharCode(65 + ((n - 1) % 26)) + name;
  return name;
}
