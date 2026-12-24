import { apiFetch } from '@/api/client';
import type { CompactRowsPageDto, CompactTableSliceDto, TableSliceDto } from '@/api/types';
import { expandCompactSlice, isCompact } from '../sliceFetch';
import { keepSliceRead, noteSliceRead } from '../sliceReadTime';

/**
 * Server paging contract (DESIGN-doc-server-paging §7, PR 1): the open response is `CompactTableSliceDto` with `totalRows`,
 * `rowsetToken` and `paging` (`rows=0` - the frame alone); a page (`rows?from&count&rowset`, `rows/by-keys`) is
 * `CompactRowsPageDto` - its rows as a compact slice (`page`, with their own maps and `cellColumns`), `from` (`null` by key),
 * `totalRows`, `rowsetToken` and `rowsetChanged`.
 */
export type { CompactRowsPageDto };

/** `'frame'` entry: everything except rows. The only source of `totalRows` and `rowsetToken` (R7). */
export interface SliceFrame {
  /** Slice without rows: columns, header groups, maps not bound to rows. */
  readonly slice: TableSliceDto;
  readonly cellColumns: readonly string[];
  readonly totalRows: number;
  readonly rowsetToken: string;
  /** Rows per page (`Documents:Paging` Options, computed by the server for the visible columns). */
  readonly pageRows: number;
  /** Most rows one request may ask for (`paging.maxRows`); absent - the default. */
  readonly maxRows?: number;
}

/** `'page'` entry: rows of one page with their per-cell maps, as a slice (so `applyPatchToSlice` works on it). */
export interface SlicePage {
  readonly from: number;
  readonly rowsetToken: string;
  readonly slice: TableSliceDto;
}

/** Open response: frame + page 0 from ONE request (`compact?rows=N`); `rows=0` - frame only. */
export interface OpenedSlice {
  readonly frame: SliceFrame;
  readonly page: SlicePage | null;
}


/** The server's word on row labels, by the frame's columns: every slice made of the frame has the same `columns` object. */
const rowLabels = new WeakMap<TableSliceDto['columns'], boolean>();

/** Whether any row of the TABLE has a label (`hasRowLabels` of the open response); `undefined` - the server did not say. */
export const rowLabelsOf = (slice: TableSliceDto): boolean | undefined => rowLabels.get(slice.columns);

/** Expands page rows against the frame (column codes and the slice description come from the frame). */
export function pageOf(frame: SliceFrame, dto: CompactRowsPageDto): SlicePage {
  // The page's own maps (styles, confirmations, errors of ITS rows) on top of the frame's columns: the server sends a page
  // without columns (header groups stay the frame's: a page is merged over the frame, never shown alone).
  const own = dto.page;
  const slice = expandCompactSlice({
    ...own,
    slice: { ...own.slice, columns: frame.slice.columns },
    cellColumns: own.cellColumns.length > 0 ? own.cellColumns : [...frame.cellColumns],
  });

  return { from: dto.from ?? 0, rowsetToken: dto.rowsetToken, slice: keepSliceRead(own.slice, slice) };
}

/** `GET …/compact?rows=N`: frame + the first `rows` rows (`rows = 0` - the frame alone, the frame query's own `queryFn`). */
export async function fetchOpen(documentId: number, tableInstanceId: number, rows: number, signal?: AbortSignal): Promise<OpenedSlice> {
  const startedAt = Date.now();
  const opened = await readOpen(documentId, tableInstanceId, rows, signal);
  noteSliceRead(opened.frame.slice, startedAt);
  if (opened.page !== null) noteSliceRead(opened.page.slice, startedAt);

  return opened;
}

async function readOpen(documentId: number, tableInstanceId: number, rows: number, signal?: AbortSignal): Promise<OpenedSlice> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact?rows=${String(rows)}`, { signal: signal ?? null });
  // The full form (test stubs of the old route): the whole table in one page.
  if (!isCompact(body)) return wholeTable(body, rows);
  const totalRows = body.totalRows ?? body.rows.length;
  const frame: SliceFrame = {
    slice: { ...body.slice, rows: [] },
    cellColumns: body.cellColumns,
    totalRows,
    rowsetToken: body.rowsetToken ?? '',
    pageRows: Math.max(1, body.paging?.pageRows ?? Math.max(rows, body.rows.length, 1)),
    ...(body.paging == null ? {} : { maxRows: Math.max(1, body.paging.maxRows) }),
  };
  // ⚠ The field is the server's since PR 4 `d11da4be2`; the generated contract gets it with its next regeneration.
  const { hasRowLabels } = body as { readonly hasRowLabels?: boolean | null };
  if (typeof hasRowLabels === 'boolean') rowLabels.set(frame.slice.columns, hasRowLabels);
  if (rows === 0) return { frame, page: null };
  const page: SlicePage = { from: 0, rowsetToken: frame.rowsetToken, slice: expandCompactSlice(body) };

  return { frame, page };
}

function wholeTable(slice: TableSliceDto, rows: number): OpenedSlice {
  const frame: SliceFrame = {
    slice: { ...slice, rows: [] },
    cellColumns: [],
    totalRows: slice.rows.length,
    rowsetToken: '',
    pageRows: Math.max(1, slice.rows.length, rows),
  };

  return { frame, page: rows === 0 ? null : { from: 0, rowsetToken: '', slice } };
}

/** Notes when the read of the rows began (`sliceReadTime`); `pageOf` passes it on to the page. */
export async function notedRows(read: () => Promise<CompactRowsPageDto>): Promise<CompactRowsPageDto> {
  const startedAt = Date.now();
  const dto = await read();
  noteSliceRead(dto.page.slice, startedAt);

  return dto;
}

/** `GET …/rows?from&count&rowset` - rows by position in the order of `rowset`. */
export function fetchRowsPage(
  documentId: number,
  tableInstanceId: number,
  from: number,
  count: number,
  rowset: string,
  signal?: AbortSignal,
): Promise<CompactRowsPageDto> {
  const query = `from=${String(from)}&count=${String(count)}&rowset=${encodeURIComponent(rowset)}`;
  return notedRows(() => apiFetch<CompactRowsPageDto>(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/rows?${query}`, { signal: signal ?? null }));
}
