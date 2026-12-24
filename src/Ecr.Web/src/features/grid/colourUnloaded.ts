import type { QueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showWarning } from '@/shared/ui/notify';
import { areaOf, CellStyleScopeMaxCells, colourVariables, type StyleArea } from './cellStyleAreas';
import { readRange } from './paging/loadRange';
import { isPlaceholderRow } from './paging/pagedSource';
import type { GridSelection } from './selection';
import type { CellStylePatch, StyleScope } from './userCellStyle';

type Range = GridSelection['range'] | null;

interface ColourTable {
  readonly client: QueryClient;
  readonly table: { readonly documentId: number; readonly tableInstanceId: number; readonly periodKey: number };
  readonly order: readonly string[] | null;
}

/**
 * What a colour click writes; `null` - nothing, and it is said why.
 *
 * ⛔ Paging: a row that is not loaded has no key here, and an empty key makes the server refuse the whole request. Its key is read first
 * and the area goes in ONE request, so all of it is coloured or none; an area larger than one request takes is refused with what to do.
 * Nothing is drawn beforehand: which of these cells may be coloured, only the server knows (it names the ones it left).
 */
export async function colourWrite(
  { client, table, order }: ColourTable,
  view: TableSliceDto,
  selection: Range,
  range: Range,
  labelOffset: number,
  scope: StyleScope,
  style: Pick<CellStylePatch, 'backgroundHex' | 'foregroundHex'>,
): Promise<ReturnType<typeof colourVariables> | null> {
  const first = Math.max(0, range?.fromRow ?? 0);
  const last = Math.min(view.rows.length - 1, range?.toRow ?? -1);
  if (range === null || !view.rows.slice(first, last + 1).some(isPlaceholderRow)) return colourVariables(view, selection, range, labelOffset, scope, style);

  const columns = view.columns.slice(Math.max(0, range.fromColumn - labelOffset), range.toColumn - labelOffset + 1);
  const count = (last - first + 1) * columns.length;
  if (count > CellStyleScopeMaxCells) {
    showWarning(t('grid.cellColor.tooLarge', { count, max: CellStyleScopeMaxCells }));

    return null;
  }

  const area: StyleArea | null = scope === 'column' || scope === 'table' ? areaOf(view, selection, labelOffset, scope) : null;
  if (area !== null) return { cells: [], areas: [area], style };

  try {
    const rows = await readRange(client, table.documentId, table, view, order, first, last, new AbortController().signal);
    const rowKeys = rows.map((row) => row.rowKey);

    return { cells: [], areas: [scope === 'row' ? { rowKeys, allColumns: true } : { rowKeys, columnCodes: columns.map((column) => column.code) }], style };
  } catch {
    showWarning(t('grid.cellColor.rowsNotRead'));

    return null;
  }
}
