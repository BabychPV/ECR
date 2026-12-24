import { useSyncExternalStore } from 'react';

/**
 * Cells of the opened sheet whose value isn't the submitted one any more, for the frame in the table and the line above it.
 * `SinceSubmission` publishes them; the grids of the sheet only read, so there is one request per sheet, not per table.
 *
 * ⚠ Another state than a source value that waits because its month is approved: there the cell keeps the approved number, here it
 * already has the new one and the month is only submitted.
 */
export type ShowValue = (value: string) => string;

/** ⚠ The words are made by the lazy `SinceSubmission`: the chunk of the grid is at its size limit. */
export interface SinceSubmissionMark {
  /** What happened and the submitted value, for the hint of the cell; `show` writes a value as the column does. */
  readonly hint: (show: ShowValue) => string;
  /** The submitted value alone, for the line above the table. */
  readonly submitted: (show: ShowValue) => string;
}

/** `sinceSubmissionCellKey` → mark. */
export type SinceSubmissionCells = ReadonlyMap<string, SinceSubmissionMark>;

/** Address of a cell inside its table: a year sheet shows the cells of all its months, so neither month nor row id. */
export const sinceSubmissionCellKey = (rowKey: string, columnCode: string): string => `${rowKey}|${columnCode}`;

let tables: ReadonlyMap<string, SinceSubmissionCells> = new Map();
const listeners = new Set<() => void>();

/** Marks of the opened sheet by table code; `null` — the sheet is closed or nothing of it is submitted. */
export function publishSinceSubmission(next: ReadonlyMap<string, SinceSubmissionCells> | null): void {
  if (next === null && tables.size === 0) return;
  tables = next ?? new Map();
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Marks of one table, `undefined` — none; the same object until the list changes. */
export function useSinceSubmissionCells(tableCode: string | undefined): SinceSubmissionCells | undefined {
  const read = (): SinceSubmissionCells | undefined => (tableCode === undefined ? undefined : tables.get(tableCode));

  return useSyncExternalStore(subscribe, read, read);
}
