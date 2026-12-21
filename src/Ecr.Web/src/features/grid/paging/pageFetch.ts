import { apiFetch } from '@/api/client';
import type { CompactTableSliceDto, TableSliceDto } from '@/api/types';
import { expandCompactSlice, isCompact } from '../sliceFetch';

/**
 * Server paging contract (DESIGN-doc-server-paging §7). ⚠ Local types until PR 1 regenerates `schema.d.ts`:
 * a page is the compact form of the slice's rows `[from, from + rows.length)` in the deterministic order of `rowsetToken`.
 */
// eslint-disable-next-line no-restricted-syntax -- temporary: replaced by Schemas["CompactRowsPageDto"] when PR 1 regenerates schema.d.ts
export interface CompactRowsPageDto {
  readonly from: number;
  readonly rows: CompactTableSliceDto['rows'];
  /** Column codes of `rows[].c`; absent - the frame's. */
  readonly cellColumns?: readonly string[] | null;
  readonly permissions?: CompactTableSliceDto['permissions'];
  readonly formats?: CompactTableSliceDto['formats'];
  readonly totalRows: number;
  readonly rowsetToken: string;
  /** The asked `rowset` is stale: the page is for the CURRENT order (`totalRows`/`rowsetToken` win, §6 R7). */
  readonly rowsetChanged?: boolean | null;
}

/** `'frame'` entry: everything except rows. The only source of `totalRows` and `rowsetToken` (R7). */
export interface SliceFrame {
  /** Slice without rows: columns, header groups, maps not bound to rows. */
  readonly slice: TableSliceDto;
  readonly cellColumns: readonly string[];
  readonly totalRows: number;
  readonly rowsetToken: string;
  /** Rows per page (`Documents:Paging` Options, computed by the server for the visible columns). */
  readonly pageRows: number;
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

type CompactFrame = CompactTableSliceDto & { rowsetToken?: string | null; pageRows?: number | null };

const base = (documentId: number, tableInstanceId: number): string =>
  `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}`;

/** Expands page rows against the frame (column codes and the slice description come from the frame). */
export function pageOf(frame: SliceFrame, dto: CompactRowsPageDto): SlicePage {
  const slice = expandCompactSlice({
    slice: frame.slice,
    cellColumns: [...(dto.cellColumns ?? frame.cellColumns)],
    rows: dto.rows,
    permissions: dto.permissions,
    formats: dto.formats,
  } as CompactTableSliceDto);

  return { from: dto.from, rowsetToken: dto.rowsetToken, slice };
}

/** `GET …/compact?rows=N`: frame + the first `rows` rows (`rows = 0` - the frame alone, the frame query's own `queryFn`). */
export async function fetchOpen(documentId: number, tableInstanceId: number, rows: number, signal?: AbortSignal): Promise<OpenedSlice> {
  const body = await apiFetch<CompactFrame | TableSliceDto>(`${base(documentId, tableInstanceId)}/compact?rows=${String(rows)}`, { signal: signal ?? null });
  // The full form (test stubs of the old route): the whole table in one page.
  if (!isCompact(body)) return wholeTable(body, rows);
  const totalRows = body.totalRows ?? body.rows.length;
  const frame: SliceFrame = {
    slice: { ...body.slice, rows: [] },
    cellColumns: body.cellColumns,
    totalRows,
    rowsetToken: body.rowsetToken ?? '',
    pageRows: Math.max(1, body.pageRows ?? Math.max(rows, body.rows.length, 1)),
  };
  if (rows === 0) return { frame, page: null };
  const page = pageOf(frame, { from: 0, rows: body.rows, permissions: body.permissions, formats: body.formats, totalRows, rowsetToken: frame.rowsetToken });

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
  return apiFetch<CompactRowsPageDto>(`${base(documentId, tableInstanceId)}/rows?${query}`, { signal: signal ?? null });
}

/** `POST …/rows/by-keys` - rows that are not loaded (edits, restore, dialogs) by `rowKey`, ≤ `MaxRows` per call. */
export function fetchRowsByKeys(documentId: number, tableInstanceId: number, rowKeys: readonly string[]): Promise<CompactRowsPageDto> {
  return apiFetch<CompactRowsPageDto>(`${base(documentId, tableInstanceId)}/rows/by-keys`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ rowKeys }),
  });
}
