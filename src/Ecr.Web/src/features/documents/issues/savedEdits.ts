import { useSyncExternalStore } from 'react';

/**
 * ✎ D-584 (людина 28.11: «виправив → пункт зник»): комірки, збережені ПІСЛЯ показаної перевірки.
 *
 * Збереження (автозбереження документа й сітки, `applyPatchLocally`) кладе сюди свої комірки; Issues позначає зауваження
 * цих комірок «перевіряється знову» (у лічильник не йдуть), а сторінка тихо перевіряє документ ще раз (з паузою, як
 * автоперерахунок). Свіжий результат перевірки знімає позначки — `clearSavedCells` до номера, з яким її запустили.
 *
 * ⚠ Модульне сховище без залежностей: його пише чанк сітки, а читає лінивий інспектор (`D-132`).
 */
export interface SavedCell {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rowKey: string;
  readonly columnCode: string;
  /** Номер збереження — до якого номера знімати після перевірки. */
  readonly seq: number;
}

export interface SavedCells {
  readonly seq: number;
  readonly cells: readonly SavedCell[];
}

const empty: SavedCells = { seq: 0, cells: [] };
const byDocument = new Map<number, SavedCells>();
/**
 * ✎ integ-issues-freshness AC-0: ті самі збереження, але до кінця ПЕРЕРАХУНКУ (а не перевірки): проблеми розрахунку
 * сервер віддає з останнього прогону, тож «Missing input» збереженої комірки застарілий, доки прогін не завершився.
 * Тиха перевірка (4 с) знімає лише свій перелік — перерахунок іде пізніше (~20 с) і знімає цей (`clearCalcSavedCells`).
 */
const calcByDocument = new Map<number, SavedCells>();
/**
 * ✎ integ-issues-stale-header AC-1: коли документ востаннє зберіг комірки (`Date.now()`) — чип розрахунку опитує
 * `calc-status`, доки сервер не покаже задачу автоперерахунку цієї правки (`useDocumentCalcStatus`).
 */
const savedAtByDocument = new Map<number, number>();
const listeners = new Set<() => void>();
let seq = 0;

function notify(): void {
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** Збереження вдалося: ці комірки документа змінено. */
export function noteSavedCells(
  documentId: number,
  tableInstanceId: number,
  periodKey: number,
  rows: readonly { readonly rowKey: string; readonly cells: readonly { readonly columnCode: string }[] }[],
): void {
  if (rows.length === 0) return;
  seq += 1;
  const known = byDocument.get(documentId) ?? empty;
  const added = rows.flatMap((row) => row.cells.map((cell) => ({ tableInstanceId, periodKey, rowKey: row.rowKey, columnCode: cell.columnCode, seq })));
  byDocument.set(documentId, { seq, cells: [...known.cells, ...added] });
  const calc = calcByDocument.get(documentId) ?? empty;
  calcByDocument.set(documentId, { seq, cells: [...calc.cells, ...added] });
  savedAtByDocument.set(documentId, Date.now());
  notify();
}

/** Коли документ востаннє зберіг комірки (`Date.now()`); `null` — у цій вкладці не зберігав. */
export function lastSavedAtOf(documentId: number): number | null {
  return savedAtByDocument.get(documentId) ?? null;
}

/** Перерахунок, що почався після збереження `upTo`, завершився: його проблеми вже бачать ці комірки. */
export function clearCalcSavedCells(documentId: number, upTo: number): void {
  const known = calcByDocument.get(documentId);
  if (known === undefined) return;
  const cells = known.cells.filter((cell) => cell.seq > upTo);
  if (cells.length === known.cells.length) return;
  calcByDocument.set(documentId, { seq: known.seq, cells });
  notify();
}

/** Комірки, збережені після показаного прогону розрахунку, без підписки. */
export function calcSavedCellsOf(documentId: number): SavedCells {
  return calcByDocument.get(documentId) ?? empty;
}

/** Комірки, збережені після показаного прогону розрахунку, з підпискою. */
export function useCalcSavedCells(documentId: number): SavedCells {
  const read = (): SavedCells => calcSavedCellsOf(documentId);
  return useSyncExternalStore(subscribe, read, read);
}

/** Номер останнього збереження (будь-якого документа) — межа для `clear*SavedCells`. */
export function lastSavedSeq(): number {
  return seq;
}

/** Перевірка, запущена після збереження `upTo`, завершилась: її результат уже бачить ці комірки. */
export function clearSavedCells(documentId: number, upTo: number): void {
  const known = byDocument.get(documentId);
  if (known === undefined) return;
  const cells = known.cells.filter((cell) => cell.seq > upTo);
  if (cells.length === known.cells.length) return;
  byDocument.set(documentId, { seq: known.seq, cells });
  notify();
}

/** Поточний стан без підписки. */
export function savedCellsOf(documentId: number): SavedCells {
  return byDocument.get(documentId) ?? empty;
}

/** Комірки, збережені після показаної перевірки, з підпискою. */
export function useSavedCells(documentId: number): SavedCells {
  const read = (): SavedCells => savedCellsOf(documentId);
  return useSyncExternalStore(subscribe, read, read);
}

/** Для тестів: забути все. */
export function resetSavedCells(): void {
  byDocument.clear();
  calcByDocument.clear();
  savedAtByDocument.clear();
  seq = 0;
  notify();
}
