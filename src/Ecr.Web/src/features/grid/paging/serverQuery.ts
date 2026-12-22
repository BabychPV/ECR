import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
import { whenEditsSaved } from '../settleEdits';
import { isDataRow, type QueryContext, type QueryResult, type TableQuery } from '../tableQuery';
import { isEmptyQuery } from '../tableQueryBasics';
import type { ServerTotals } from '../totalsWatermark';
import { dropView, type SliceAddress } from './pageCache';
import type { TotalsSource } from './pagedTotals';
import type { SliceFrame } from './pageFetch';
import type { Applied, QueryHost } from './useServerQuery';
import { clearView, hatchAfterEdit, viewStateOf } from './viewState';

export type ColumnDistinctDto = components['schemas']['ColumnDistinctDto'];
/** ⚠ `totals`/`watermark` are the server's since PR 4 `aab3db511`; the generated contract gets them with its next regeneration. */
type TableQueryResultDto = components['schemas']['TableQueryResultDto'] & { readonly totals?: ServerTotals['columns']; readonly watermark?: string | null };

/** What is asked: the conditions of the bar and, apart from them, «only rows with manual values». */
export type AskedQuery = TableQuery & { readonly manualOnly?: boolean };

/** One «Apply» on the server: the order with the counts, or the query without conditions on columns the reader no longer sees. */
export type QueryOutcome =
  | { readonly kind: 'view'; readonly result: QueryResult; readonly totals: ServerTotals | undefined; readonly manualToken: string | null }
  | { readonly kind: 'columnsGone'; readonly query: TableQuery; readonly columns: readonly string[] };

const ColumnGoneKey = 'err.ECR-REQ-0422.tableQueryColumn';

function askQuery(documentId: number, at: SliceAddress, query: AskedQuery, signal: AbortSignal): Promise<TableQueryResultDto> {
  return apiFetch<TableQueryResultDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/query`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(query),
    signal,
  });
}

const totalsOf = (dto: TableQueryResultDto): ServerTotals | undefined =>
  dto.totals === undefined ? undefined : { columns: dto.totals, watermark: dto.watermark ?? null };

/**
 * Totals of a filtered view: the matching DATA rows (not the group and balance rows the whole table's totals count). They come with the
 * Apply; after a re-read of the table (recalculated numbers) or a `null` watermark they are asked for again. ⛔ The view itself stays as
 * applied: an answer whose rows are not the rows on the screen (an edit moved one across the condition) gives no totals until «Refresh».
 */
export function viewTotals(documentId: number, at: SliceAddress, query: AskedQuery, seed: ServerTotals | undefined, order: () => readonly string[]): TotalsSource {
  let known: { readonly order: readonly string[]; readonly keys: ReadonlySet<string> } | null = null;
  const shown = (): ReadonlySet<string> => {
    const now = order();
    if (known?.order !== now) known = { order: now, keys: new Set(now) };

    return known.keys;
  };

  return {
    ...(seed === undefined ? {} : { seed }),
    read: async (signal) => {
      const dto = await askQuery(documentId, at, query, signal);
      const keys = shown();

      return dto.rowKeys.length === keys.size && dto.rowKeys.every((rowKey) => keys.has(rowKey)) ? (totalsOf(dto) ?? null) : null;
    },
    covers: (row) => isDataRow(row) && shown().has(row.rowKey),
  };
}

/**
 * DESIGN-doc-server-paging §2: filter and sort of a table longer than one page - ONE `POST …/query` per Apply, sort click or Refresh.
 *
 * A condition on a column that is not in the table (rights changed, an old session or link) is taken out before asking; the server's
 * 422 for it names no column on purpose, so the frame is read again and compared.
 */
export async function runQuery(client: QueryClient, documentId: number, at: SliceAddress, query: AskedQuery, signal: AbortSignal): Promise<QueryOutcome> {
  const gone = goneColumns(client, at, query);
  if (gone.length > 0) return { kind: 'columnsGone', query: without(query, gone), columns: gone };

  try {
    const dto = await askQuery(documentId, at, query, signal);

    return {
      kind: 'view',
      totals: totalsOf(dto),
      manualToken: dto.manualToken ?? null,
      result: {
        order: dto.rowKeys,
        matched: dto.matched,
        total: dto.total,
        groups: new Map(dto.groups.map((group) => [group.rowKey, { shown: group.shown, total: group.total }])),
        dropped: [],
      },
    };
  } catch (error) {
    if (!(error instanceof EcrApiError) || error.problem.extensions2?.['messageKey'] !== ColumnGoneKey) throw error;
    await client.refetchQueries({ queryKey: queryKeys.slices.frame(at.tableInstanceId, at.periodKey), exact: true });
    const denied = goneColumns(client, at, query);
    // The columns look the same, yet the server refuses one: no condition is kept rather than ask in a circle.
    const columns = denied.length > 0 ? denied : [...new Set([...query.filters, ...query.sort].map((item) => item.col))];

    return { kind: 'columnsGone', query: without(query, columns), columns };
  }
}

/**
 * One Apply up to what is shown: the view, or `'kept'` - the query went back to one that is (or will be) on the screen, with a word why;
 * `'failed'` - it stays in the bar as not applied, with a retry (a filter restored from the session, the first Apply): not lost.
 * `null` - the caller asked for something else meanwhile. ⛔ Never rows that do not follow the chips without a word.
 */
export async function applyQuery(
  client: QueryClient, documentId: number, at: SliceAddress, asked: AskedQuery, shown: Applied | null, host: QueryHost, signal: AbortSignal,
): Promise<Omit<Applied, 'token' | 'onGone'> | 'kept' | 'failed' | null> {
  const { manualOnly, ...query } = asked;
  const askedAt = Date.now();
  try {
    const outcome = await runQuery(client, documentId, at, asked, signal);
    if (signal.aborted) return null;
    if (outcome.kind === 'columnsGone') {
      showWarning(t('grid.query.columnGone', { columns: outcome.columns.map(host.columnName).join(', ') }));
      host.setQuery(outcome.query);
      return 'kept';
    }
    // The last manual value is gone: as in a table of one page every row is shown, and it is said.
    if (manualOnly === true && outcome.result.total === 0) {
      showWarning(t('grid.formulaOverride.noManualLeft'));
      host.setManual(false);
      return 'kept';
    }

    return { query, asked, askedAt, order: outcome.result.order, manualToken: outcome.manualToken, result: outcome.result, totals: outcome.totals };
  } catch (error) {
    if (signal.aborted) return null;
    showApiError(error);
    const manualShown = shown?.asked.manualOnly === true;
    if ((manualOnly === true) !== manualShown) host.setManual(manualShown);
    if (shown === null) return isEmptyQuery(query) ? 'kept' : 'failed';
    host.setQuery(shown.query);

    return 'kept';
  }
}

function goneColumns(client: QueryClient, at: SliceAddress, query: TableQuery): string[] {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined) return [];
  const known = new Set(frame.slice.columns.map((column) => column.code));

  return [...new Set([...query.filters, ...query.sort].map((item) => item.col))].filter((code) => !known.has(code));
}

function without(query: TableQuery, columns: readonly string[]): TableQuery {
  return {
    filters: query.filters.filter((item) => !columns.includes(item.col)),
    sort: query.sort.filter((item) => !columns.includes(item.col)),
  };
}

/**
 * The set filter list of a long table: the most frequent values of the WHOLE column (`truncated` - there are more). With `search` - the
 * values (labels of a lookup) that contain it; in the body, because the text may be document data.
 */
export function readDistinct(documentId: number, at: SliceAddress, columnCode: string, search: string, signal: AbortSignal): Promise<ColumnDistinctDto> {
  if (search === '') {
    return apiFetch<ColumnDistinctDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/columns/${encodeURIComponent(columnCode)}/distinct`, { signal });
  }

  return apiFetch<ColumnDistinctDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/columns/${encodeURIComponent(columnCode)}/distinct`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ search }),
    signal,
  });
}

/** ⛔ The server filters what is SAVED: unsaved edits go first; a refused save is named and the filter does not run. */
export const afterSaving = whenEditsSaved;

export { sameOrNext } from '../tableQuery';
// One lazy chunk for what a long table asks the server besides its pages.
export { applyLate, stepLate } from './lateRows';
export { locateRow } from './locateRow';
export { readManualCells } from './manualCells';
export { tellPageFailed } from './pageFailed';

/** Rows a Formula column's kind is read from, as `kindsOf` does. */
const KindSample = 50;

/**
 * #1434, DESIGN §3 R4: rows of the frozen view that no longer match. The local predicate runs on every loaded row, as in a table of one
 * page (an edit, a recalculated number); a marked row whose page has left the cache keeps its mark. ⚠ A condition on a Formula column:
 * its kind (number or text) is guessed from the loaded rows and may differ from the server's, so only edited rows are judged by it -
 * never a whole page marked by a wrong guess.
 */
export function markStale(
  client: QueryClient, at: SliceAddress, viewToken: string, view: TableSliceDto, query: TableQuery, edited: Iterable<string>, context: QueryContext,
): ReadonlySet<string> {
  const { hatch } = viewStateOf(client, at, viewToken);
  const known = view.rows.filter((row) => row.rowKey !== '');
  const guessed = query.filters.some((filter) => view.columns.find((column) => column.code === filter.col)?.dataType === 'Formula');
  if (!guessed) return hatchAfterEdit(client, at, viewToken, { ...view, rows: known }, query, known.map((row) => row.rowKey), context).hatch;

  const keys = new Set([...hatch, ...edited]);
  if (keys.size === 0) return hatch;
  const asked = known.filter((row) => keys.has(row.rowKey));
  const rows = [...new Set([...known.slice(0, KindSample), ...asked])];

  return hatchAfterEdit(client, at, viewToken, { ...view, rows }, query, asked.map((row) => row.rowKey), context).hatch;
}

/** The view is left: its pages and marks go. */
export function leaveView(client: QueryClient, at: SliceAddress, viewToken: string): void {
  dropView(client, at, viewToken);
  clearView(client, at, viewToken);
}
