import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { TableSliceDto } from '@/api/types';
import { whenEditsSaved } from '../settleEdits';
import type { QueryContext, QueryResult, TableQuery } from '../tableQuery';
import { dropView, type SliceAddress } from './pageCache';
import type { SliceFrame } from './pageFetch';
import { clearView, hatchAfterEdit, viewStateOf } from './viewState';

export type ColumnDistinctDto = components['schemas']['ColumnDistinctDto'];
type TableQueryResultDto = components['schemas']['TableQueryResultDto'];

/** One «Apply» on the server: the order with the counts, or the query without conditions on columns the reader no longer sees. */
export type QueryOutcome =
  | { readonly kind: 'view'; readonly result: QueryResult }
  | { readonly kind: 'columnsGone'; readonly query: TableQuery; readonly columns: readonly string[] };

const ColumnGoneKey = 'err.ECR-REQ-0422.tableQueryColumn';
const tableUrl = (documentId: number, at: SliceAddress): string => `/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}`;

/**
 * DESIGN-doc-server-paging §2: filter and sort of a table longer than one page - ONE `POST …/query` per Apply, sort click or Refresh.
 *
 * A condition on a column that is not in the table (rights changed, an old session or link) is taken out before asking; the server's
 * 422 for it names no column on purpose, so the frame is read again and compared.
 */
export async function runQuery(client: QueryClient, documentId: number, at: SliceAddress, query: TableQuery, signal: AbortSignal): Promise<QueryOutcome> {
  const gone = goneColumns(client, at, query);
  if (gone.length > 0) return { kind: 'columnsGone', query: without(query, gone), columns: gone };

  try {
    const dto = await apiFetch<TableQueryResultDto>(`${tableUrl(documentId, at)}/query`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(query),
      signal,
    });

    return {
      kind: 'view',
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

/** The set filter list of a long table: the most frequent values of the WHOLE column (`truncated` - there are more). */
export function readDistinct(documentId: number, at: SliceAddress, columnCode: string): Promise<ColumnDistinctDto> {
  return apiFetch<ColumnDistinctDto>(`${tableUrl(documentId, at)}/columns/${encodeURIComponent(columnCode)}/distinct`);
}

/** ⛔ The server filters what is SAVED: unsaved edits go first; a refused save is named and the filter does not run. */
export const afterSaving = whenEditsSaved;

/** Rows a Formula column's kind is read from, as `kindsOf` does. */
const KindSample = 50;

/**
 * #1434, DESIGN §3 R4: rows of the frozen view that no longer match after an edit. The local predicate runs on the edited rows (they are
 * loaded: an edit needs its row) and again on those already marked; a marked row whose page has left the cache keeps its mark.
 */
export function markEdited(
  client: QueryClient, at: SliceAddress, viewToken: string, view: TableSliceDto, query: TableQuery, edited: Iterable<string>, context: QueryContext,
): number {
  const keys = new Set([...viewStateOf(client, at, viewToken).hatch, ...edited]);
  if (keys.size === 0) return 0;
  const known = view.rows.filter((row) => row.rowKey !== '');
  const asked = known.filter((row) => keys.has(row.rowKey));
  const rows = [...new Set([...known.slice(0, KindSample), ...asked])];

  return hatchAfterEdit(client, at, viewToken, { ...view, rows }, query, asked.map((row) => row.rowKey), context).hatch.size;
}

/** The view is left: its pages and marks go. */
export function leaveView(client: QueryClient, at: SliceAddress, viewToken: string): void {
  dropView(client, at, viewToken);
  clearView(client, at, viewToken);
}
