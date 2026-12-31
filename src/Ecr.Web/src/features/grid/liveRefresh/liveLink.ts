import type { Conditional } from '@/api/client';
import { periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import type { SheetChanges } from './api';

export type FirstAnswer = Promise<Conditional<SheetChanges> | null>;

/** What the button, the keys and the live chunk (`SheetLivePart`) know of each other. */
export interface LiveLink {
  /** Refresh of the sheet; `null` - the chunk is not here. */
  run: ((only: Iterable<number> | null) => Promise<void>) | null;
  /** Refresh was asked for while the chunk was loading. */
  wanted: boolean;
  /** The chunk did not come. */
  failed: boolean;
  /** `chainKey` → the first answer of the chain, asked for before the chunk came: what changes after it is announced. */
  readonly first: Map<string, FirstAnswer>;
}

/** One marker chain; a copy of the sheet has its own (own marker, own ETag, own approval state). */
export function chainKey(documentId: number, sheetDefId: number, periodKey: number, sheetCopyId: number | null): string {
  return `${String(documentId)}:${String(sheetDefId)}:${String(periodKey)}${sheetCopyId === null ? '' : `:${String(sheetCopyId)}`}`;
}

/** The month shown by a table of source events, when it is not the month of the page (F337). */
export function eventMonthOf(tables: readonly PageTable[], periodKey: number): number | null {
  return tables.find((table) => periodOfTable(table, periodKey) !== periodKey)?.shownPeriodKey ?? null;
}
