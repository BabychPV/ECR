import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { addendOf, isCounted, isTotalableColumn, scaledOf, unscale, type ColumnTotal, type TotalsEdit } from '../gridTotals';
import { storedOrDefault } from '../rowDefaults';
import { columnIndexOf, rowIndexOf } from '../rowIndex';
import { isDataRow } from '../tableQueryBasics';
import { isSettled, nextTotals, totalsWithDeltas, versionOrder, type ServerTotals, type TotalsDelta } from '../totalsWatermark';
import { collectOwnEdits, ownEditsOf, stopOwnEdits } from './ownEdits';
import type { SliceAddress } from './pageCache';

/** Where the totals come from: the whole table (`tableTotals`) or the rows of a filtered view (`serverQuery.viewTotals`). */
export interface TotalsSource {
  /** `null` - the server's rows are no longer the rows on the screen: no totals for them until the table is read or queried again. */
  readonly read: (signal: AbortSignal) => Promise<ServerTotals | null>;
  /** Totals that came with the rows: the first request is saved. */
  readonly seed?: ServerTotals;
  /** The rows the sums are over; not set - all ordinary ones (`isDataRow`, as `gridTotals.ts` and the server). An own edit elsewhere is no part of them. */
  readonly covers?: (row: RowDto) => boolean;
}

export const tableTotals = (documentId: number, at: SliceAddress): TotalsSource => ({
  read: (signal) => apiFetch<ServerTotals>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/totals`, { signal }),
});

/** `loading` - no settled totals yet; `unavailable` - refused or failed: said so, never shown as 0. */
export type TotalsStatus = 'loading' | 'ready' | 'unavailable';

export interface PagedTotals {
  /** Asks for the totals of one read of the table (`frame`); the same read is not asked twice. */
  readonly ask: (frame: object) => void;
  readonly stop: () => void;
  /** The settled totals plus own edits they do not contain: saved ones (by the watermark) and the unsaved ones on the screen. */
  readonly view: (slice: TableSliceDto, pending: ReadonlyMap<string, TotalsEdit>, overrides: ReadonlyMap<string, unknown>) => ReadonlyMap<string, ColumnTotal>;
}

/** A request with no answer for this long counts as failed. */
export const TotalsTimeoutMs = 30_000;
/** Pauses before asking again (not settled, a timeout, 5xx, 429, network); after the last one - not until the table is read again. */
export const TotalsRetryMs = [2_000, 4_000, 8_000, 16_000, 30_000, 30_000] as const;

/**
 * DESIGN-doc-server-paging §4: totals of a table longer than one page come from the server, on their own request after the first
 * screen. ⛔ Nothing waits for it: no reader awaits `ask`, and the request is not a slice query (an invalidation awaits those).
 *
 * One rule for asking again: every re-read of the table (its frame - a settled recalculation, Refresh, another rowset) replaces the
 * request in flight and starts the retries over. An own save does not: it is a delta until a watermark covers it.
 */
export function createPagedTotals(client: QueryClient, at: SliceAddress, source: TotalsSource, onChange: (status: TotalsStatus) => void): PagedTotals {
  const covers = source.covers ?? isDataRow;
  let settled: ServerTotals | undefined;
  // What was known of the edited rows while they were loaded: an edit outlives the page of its row.
  const covered = new Map<string, boolean>();
  let status: TotalsStatus = 'loading';
  let asked: object | null = null;
  let request: AbortController | null = null;
  let timer: ReturnType<typeof setTimeout> | null = null;

  const cancel = (): void => {
    request?.abort();
    request = null;
    if (timer !== null) clearTimeout(timer);
    timer = null;
  };
  const show = (next: TotalsStatus): void => {
    status = next;
    onChange(next);
  };

  const send = (attempt: number, seed?: ServerTotals): void => {
    cancel();
    const own = new AbortController();
    request = own;
    const again = (failed: boolean, final: boolean): void => {
      if (request !== own) return;
      cancel();
      const pause = final ? undefined : TotalsRetryMs[attempt];
      // Settled totals stay while the retries go on; without a fresh answer at the end they are too old to show.
      if (pause === undefined || (failed && settled === undefined)) show('unavailable');
      if (pause === undefined) stopOwnEdits(client, at);
      if (pause !== undefined) timer = setTimeout(() => send(attempt + 1), pause);
    };
    timer = setTimeout(() => again(true, false), TotalsTimeoutMs);

    const land = (answer: ServerTotals | null): void => {
      if (request !== own) return;
      if (answer === null) {
        again(true, true);
        return;
      }
      if (!isSettled(answer)) {
        again(false, false);
        return;
      }
      cancel();
      settled = nextTotals(settled, answer);
      const mark = versionOrder(settled.watermark ?? '');
      const edits = ownEditsOf(client, at);
      edits.splice(0, edits.length, ...edits.filter((edit) => versionOrder(edit.after.rowVersion) > mark));
      show('ready');
    };
    if (seed !== undefined) {
      land(seed);
      return;
    }
    source.read(own.signal).then(land, (error: unknown) => {
      const code = error instanceof EcrApiError ? error.problem.status : 0;
      again(true, code >= 400 && code < 500 && code !== 429);
    });
  };

  return {
    ask(frame) {
      if (asked === frame) return;
      const seed = asked === null ? source.seed : undefined;
      asked = frame;
      collectOwnEdits(client, at);
      if (status === 'unavailable') {
        settled = undefined;
        show('loading');
      }
      send(0, seed);
    },
    stop: cancel,
    view(slice, pending, overrides) {
      if (settled === undefined) return new Map();
      const saved = ownEditsOf(client, at).filter((edit) => covers(edit.after) && isCounted(edit.after, edit.column)).flatMap((edit) => deltaOf(edit.column, shownValue(edit.before, edit.column), shownValue(edit.after, edit.column), edit.after.rowVersion));
      const shown = totalsWithDeltas(settled.columns, settled.watermark, [...saved, ...unsavedDeltas(slice, pending, overrides, covers, covered)]);
      for (const code of shown.keys()) if (!columnIndexOf(slice).has(code)) shown.delete(code);

      return shown;
    },
  };
}

/** Newer than any watermark: an edit that is only on the screen. */
const NotSaved = '//////////8=';

/** Edits over the cached rows (`pendingStore`, confirmed values) against those rows; a saved edit is in the row already - no delta. */
function unsavedDeltas(slice: TableSliceDto, pending: ReadonlyMap<string, TotalsEdit>, overrides: ReadonlyMap<string, unknown>, covers: (row: RowDto) => boolean, covered: Map<string, boolean>): TotalsDelta[] {
  const values = new Map<string, unknown>(overrides);
  for (const [key, edit] of pending) values.set(key, edit.value);
  const rows = rowIndexOf(slice);
  const columns = columnIndexOf(slice);
  // An edit saved or discarded is no longer asked about.
  const edited = new Set([...values.keys()].map((key) => key.slice(0, key.indexOf(':'))));
  for (const rowKey of covered.keys()) if (!edited.has(rowKey)) covered.delete(rowKey);

  return [...values].flatMap(([key, value]) => {
    const split = key.indexOf(':');
    const rowKey = key.slice(0, split);
    const row = rows.get(rowKey);
    const column = columns.get(key.slice(split + 1));
    if (column === undefined) return [];
    if (row !== undefined) {
      covered.set(rowKey, covers(row));

      return covered.get(rowKey) === true && isCounted(row, column) ? deltaOf(column, shownValue(row, column), value, NotSaved) : [];
    }
    // Its page has left the cache (scrolled away, a refused save): the value the person saw is in the edit itself.
    const { before } = (pending.get(key) ?? {}) as { readonly before?: unknown };

    return before === undefined || !(covered.get(rowKey) ?? covers({ rowKey } as RowDto)) ? [] : deltaOf(column, before ?? '', value, NotSaved);
  });
}

function shownValue(row: RowDto, column: ColumnDto): unknown {
  return storedOrDefault(row, column);
}

function deltaOf(column: ColumnDto, before: unknown, after: unknown, rowVersion: string): TotalsDelta[] {
  if (!isTotalableColumn(column)) return [];
  const from = addendOf(before);
  const to = addendOf(after);
  // A manual value taken back: the formula's own value is not known here, it comes with the re-read.
  if (to === null && (column.dataType === 'Formula' || column.dataType === 'Calculated')) return [];
  if (from === to) return [];
  const scale = Math.max(...[from, to].map((value) => (value?.includes('.') === true ? value.length - value.indexOf('.') - 1 : 0)));
  const delta = unscale(scaledOf(to ?? '0', scale) - scaledOf(from ?? '0', scale), scale);

  return [{ columnCode: column.code, delta, countDelta: (to === null ? 0 : 1) - (from === null ? 0 : 1), rowVersion }];
}
