import { useEffect, useRef } from 'react';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import { isByMonth, periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import { clearNeedsInput, publishNeedsInput, publishUnmountedTables } from './needsInputStore';
import { getRequiredInputsFromDocument } from './requiredInputsBatch';
import { requiredInputsKey } from './requiredInputsServer';

// ✎ perf-missing-inputs-panel: extracted from `SheetTables.tsx` and loaded lazily (`lazy`) - the grid chunk (`revo-grid.entry.js`)
// sits at the PSS-20 ceiling (185 KB gzip), and the node draws nothing (`null`), so its code is not needed by the grid at startup.
/**
 * ✎ DOCUX L6 client (doc-ux-server contract): empty required inputs of EVERY table of the sheet - from the server, over all rows.
 * A mounted grid publishes its own model (server + instant edits); for unmounted tables this node publishes -
 * the "Submit" counter, F8 and the sheet tab see the whole sheet. A table whose list has not yet arrived or was not read is
 * "not yet checked" (the "Cannot submit…" line says so directly).
 */
export function RequiredInputsPublisher({
  documentId,
  periodKey,
  tables,
  mounted,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tables: readonly PageTable[];
  readonly mounted: ReadonlySet<number>;
}): null {
  // ✎ perf-missing-inputs-panel: the sheet's table requests share ONE document request per period (`getRequiredInputsFromDocument`);
  // before - one request per table (doc 96 ~83 per period).
  const queryClient = useQueryClient();
  const required = useQueries({
    queries: tables.map((table) => ({
      queryKey: requiredInputsKey(documentId, table.tableInstanceId),
      queryFn: () => getRequiredInputsFromDocument(queryClient, documentId, periodOfTable(table, periodKey), table.tableInstanceId),
      retry: false,
      staleTime: 30_000,
      // Returning to the window (from Excel) would otherwise re-read the list.
      // Freshness after an edit is given by `refreshRequiredInputsAfterSave`, not by window focus.
      refetchOnWindowFocus: false,
    })),
  });
  const requiredSignature = required.map((query) => query.dataUpdatedAt).join(',');
  const mountedSignature = [...mounted].sort((a, b) => a - b).join(',');
  // F337: when a table of source events goes to another month, what the month before lacks is no longer counted.
  const months = useRef(new Map<number, number>());
  useEffect(() => {
    let unknown = 0;
    const before = months.current;
    months.current = new Map(tables.filter(isByMonth).map((table) => [table.tableInstanceId, periodOfTable(table, periodKey)]));
    for (const [id, month] of before) if (!months.current.has(id)) clearNeedsInput(id, month);
    tables.forEach((table, index) => {
      const own = periodOfTable(table, periodKey);
      if (mounted.has(table.tableInstanceId)) return;
      const raw = required[index]?.data;
      // A response without the expected shape (older server, stub) - "not checked", not a page failure.
      const data = raw !== null && raw !== undefined && Array.isArray(raw.cells) ? raw : undefined;
      if (data === undefined) {
        unknown += 1;
        clearNeedsInput(table.tableInstanceId, own);
        return;
      }
      publishNeedsInput({
        tableInstanceId: table.tableInstanceId,
        tableDefId: table.tableDefId,
        periodKey: own,
        order: table.tableInstanceId,
        labelOffset: 0,
        cells: data.cells.map((cell, position) => ({
          rowKey: cell.rowKey,
          columnCode: cell.columnCode,
          level: cell.level === 'block' ? ('block' as const) : ('warn' as const),
          source: 'methodology' as const,
          methodologies: cell.methodologies,
          rowIndex: position,
          columnIndex: 0,
          ...(isByMonth(table) ? { ownerPeriodKey: own } : {}),
        })),
      });
      // ✎ The server truncated the list (response ceiling) - the table was not checked to the end: the "Cannot submit…" line says so.
      if (data.truncated) unknown += 1;
    });
    publishUnmountedTables(unknown);
    // `required` is an array, a new reference every render; the stamp is the data time of each request.
  }, [requiredSignature, mountedSignature, tables, periodKey]);
  useEffect(() => () => publishUnmountedTables(0), []);

  return null;
}
