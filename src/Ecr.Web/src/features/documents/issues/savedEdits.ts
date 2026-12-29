import { useSyncExternalStore } from 'react';

/**
 * ✎ D-584 (human 28.11: "fixed → the item disappeared"): cells saved AFTER the shown check.
 *
 * A save (document and grid autosave, `applyPatchLocally`) puts its cells here; Issues marks the remarks
 * of these cells as "being re-checked" (not counted), and the page quietly re-checks the document (with a pause, like
 * auto-recalculation). A fresh check result clears the marks — `clearSavedCells` up to the number it was started with.
 *
 * ⚠ A module-level store without dependencies: it is written by the grid chunk and read by the lazy inspector (`D-132`).
 */
export interface SavedCell {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rowKey: string;
  readonly columnCode: string;
  /** Save number — up to which number to clear after the check. */
  readonly seq: number;
}

export interface SavedCells {
  readonly seq: number;
  readonly cells: readonly SavedCell[];
}

const empty: SavedCells = { seq: 0, cells: [] };
const byDocument = new Map<number, SavedCells>();
/**
 * ✎ integ-issues-freshness AC-0: the same saves, but until the end of RECALCULATION (not the check): calculation problems
 * are returned by the server from the last run, so a saved cell's "Missing input" is stale until the run finishes.
 * The quiet check (4 s) clears only its own list — recalculation goes later (~20 s) and clears this one (`clearCalcSavedCells`).
 */
const calcByDocument = new Map<number, SavedCells>();
/**
 * ✎ integ-issues-stale-header AC-1: when the document last saved cells (`Date.now()`) — the calculation chip polls
 * `calc-status` until the server shows the auto-recalculation task of this edit (`useDocumentCalcStatus`).
 */
const savedAtByDocument = new Map<number, number>();
const listeners = new Set<() => void>();
let seq = 0;

/**
 * I20: a tab is open for days, so only the documents saved last are kept. The cells here are on the server already; a document forgotten here is one
 * the person left a hundred documents ago, and its issues are read from the server when it is opened again.
 */
const MaxDocuments = 100;

/** Puts the entry of a document last and drops the first ones over the limit. */
export function keepLast<T>(store: Map<number, T>, documentId: number, value: T): void {
  store.delete(documentId);
  store.set(documentId, value);
  for (const oldest of store.keys()) {
    if (store.size <= MaxDocuments) break;
    store.delete(oldest);
  }
}

/** Adds saved cells; a cell that is there already has only its last save. */
function addCells(store: Map<number, SavedCells>, documentId: number, added: readonly SavedCell[]): void {
  const keyOf = (cell: SavedCell): string => JSON.stringify([cell.tableInstanceId, cell.periodKey, cell.rowKey, cell.columnCode]);
  const again = new Set(added.map(keyOf));
  const others = (store.get(documentId) ?? empty).cells.filter((cell) => !again.has(keyOf(cell)));
  keepLast(store, documentId, { seq, cells: [...others, ...added] });
}

/** Takes the cells saved up to `upTo` away; `false` - there are none. */
function dropCells(store: Map<number, SavedCells>, documentId: number, upTo: number): boolean {
  const known = store.get(documentId);
  if (known === undefined) return false;
  const cells = known.cells.filter((cell) => cell.seq > upTo);
  if (cells.length === known.cells.length) return false;
  if (cells.length === 0) store.delete(documentId);
  else store.set(documentId, { seq: known.seq, cells });
  return true;
}

function notify(): void {
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** The save succeeded: these document cells were changed. */
export function noteSavedCells(
  documentId: number,
  tableInstanceId: number,
  periodKey: number,
  rows: readonly { readonly rowKey: string; readonly cells: readonly { readonly columnCode: string }[] }[],
): void {
  if (rows.length === 0) return;
  seq += 1;
  const added = rows.flatMap((row) => row.cells.map((cell) => ({ tableInstanceId, periodKey, rowKey: row.rowKey, columnCode: cell.columnCode, seq })));
  addCells(byDocument, documentId, added);
  addCells(calcByDocument, documentId, added);
  keepLast(savedAtByDocument, documentId, Date.now());
  notify();
}

/**
 * fx-stale-on-row-delete: the document data changed without a cell save (a row deleted, an import…): the calculation chip waits
 * for the consequences as after a cell save. There are no cells to mark as "being re-checked".
 */
export function noteDocumentChanged(documentId: number): void {
  keepLast(savedAtByDocument, documentId, Date.now());
}

/** When the document data was last changed in this tab (`Date.now()`); `null` — it was not. */
export function lastSavedAtOf(documentId: number): number | null {
  return savedAtByDocument.get(documentId) ?? null;
}

/** A recalculation that started after save `upTo` has finished: its problems are already seen by these cells. */
export function clearCalcSavedCells(documentId: number, upTo: number): void {
  if (dropCells(calcByDocument, documentId, upTo)) notify();
}

/** Cells saved after the shown calculation run, without subscription. */
export function calcSavedCellsOf(documentId: number): SavedCells {
  return calcByDocument.get(documentId) ?? empty;
}

/** Cells saved after the shown calculation run, with subscription. */
export function useCalcSavedCells(documentId: number): SavedCells {
  const read = (): SavedCells => calcSavedCellsOf(documentId);
  return useSyncExternalStore(subscribe, read, read);
}

/** Number of the last save (of any document) — the bound for `clear*SavedCells`. */
export function lastSavedSeq(): number {
  return seq;
}

/** A check started after save `upTo` has finished: its result is already seen by these cells. */
export function clearSavedCells(documentId: number, upTo: number): void {
  if (dropCells(byDocument, documentId, upTo)) notify();
}

/** Current state without subscription. */
export function savedCellsOf(documentId: number): SavedCells {
  return byDocument.get(documentId) ?? empty;
}

/** Cells saved after the shown check, with subscription. */
export function useSavedCells(documentId: number): SavedCells {
  const read = (): SavedCells => savedCellsOf(documentId);
  return useSyncExternalStore(subscribe, read, read);
}

/** For tests: forget everything. */
export function resetSavedCells(): void {
  byDocument.clear();
  calcByDocument.clear();
  savedAtByDocument.clear();
  seq = 0;
  notify();
}
