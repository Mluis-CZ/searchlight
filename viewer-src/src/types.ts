export type Kind = 'model3d' | 'cad2d' | 'pdf' | 'image' | 'video' | 'audio' | 'text' | 'office' | 'none';

/** Host → page. Mirrors Searchlight.Core.Preview.PreviewLoadMessage (camelCase JSON). */
export interface LoadMessage {
  type: 'load';
  requestId: number;
  kind: Kind;
  url: string;
  name: string;
  ext: string;
  size: number | null;
  theme: 'light' | 'dark';
  strings: Record<string, string>;
}

export interface WarmMessage { type: 'warm'; kinds: Kind[] }
export interface UnloadMessage { type: 'unload'; requestId?: number }
export interface ThemeMessage { type: 'theme'; theme: 'light' | 'dark' }
export type HostMessage = LoadMessage | UnloadMessage | ThemeMessage | WarmMessage;

/** What a viewer gets for one load. Every await must be followed by an isCurrent() check. */
export interface ViewerContext {
  readonly msg: LoadMessage;
  readonly signal: AbortSignal;
  isCurrent(): boolean;
  progress(percent: number): void;
  t(english: string): string;
  setNote(text: string | null): void;
  /** Timing diagnostics: tells the host this stage finished (logged as [PreviewPerf]). */
  mark(stage: string): void;
  toolbar: HTMLElement;
}

export interface Viewer {
  readonly root: HTMLElement;
  show(ctx: ViewerContext): Promise<void>;
  /** Drop the current file and free its memory (GPU buffers, workers, decoded media). */
  clear(): void;
  /** Load heavy parts (wasm readers, workers) now so the first file of this kind opens fast. */
  warm?(): void;
  /** Theme changed while showing. */
  applyTheme?(theme: 'light' | 'dark'): void;
}

/** Thrown when a newer load replaced this one: never reported to the host. */
export class Superseded extends Error {
  constructor() { super('superseded'); }
}
