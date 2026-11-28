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
  notify();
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
  seq = 0;
  notify();
}
