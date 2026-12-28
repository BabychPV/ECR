import { useCallback, useEffect, useMemo, useRef } from 'react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DocumentTableDto } from '@/api/types';

/**
 * F337: in a year document a table of source events has its own rows in every month (`monthInstances`), while the page asks for the tables of
 * the first month. The table of the chosen month takes the place of the first one; every other table stays the same for the whole year.
 */

/** A table on the page: one that is shown for a month other than the period of the page names that month. */
export type PageTable = DocumentTableDto & {
  /** Month of the rows of a table of source events; not set - the period of the page. */
  readonly shownPeriodKey?: number;
  /** Last day of that month. */
  readonly shownPeriodEnd?: string | null;
};

/** The table has other rows in every month. */
export const isByMonth = (table: Pick<DocumentTableDto, 'monthInstances'>): boolean => Array.isArray(table.monthInstances);

/** Period the rows of the table are read and saved in. */
export const periodOfTable = (table: PageTable, periodKey: number): number => table.shownPeriodKey ?? periodKey;

/** A table of source events and its month by an instance of any month; `null` - an ordinary table or none. */
export function monthOfInstance(
  tables: readonly DocumentTableDto[],
  tableInstanceId: number,
  periodKey: number,
): { readonly table: DocumentTableDto; readonly periodKey: number } | null {
  for (const table of tables) {
    if (!isByMonth(table)) continue;
    if (table.tableInstanceId === tableInstanceId) return { table, periodKey };
    const month = table.monthInstances?.find((entry) => entry.tableInstanceId === tableInstanceId);
    if (month !== undefined) return { table, periodKey: month.periodKey };
  }

  return null;
}

/** The table of source events in a month; `undefined` - the month has none yet. */
export function instanceInMonth(table: DocumentTableDto, month: number, periodKey: number): number | undefined {
  return month === periodKey ? table.tableInstanceId : table.monthInstances?.find((entry) => entry.periodKey === month)?.tableInstanceId;
}

/**
 * The tables of the page with those of source events taken from another month. A table the month does not have (closed to the reader there,
 * or not in the version of that month) is left out: the rows of the first month under the name of another one would be untrue.
 */
export function mergeMonthTables(
  tables: readonly DocumentTableDto[],
  ofMonth: readonly DocumentTableDto[],
  month: number,
  periodEnd: string | null,
): PageTable[] {
  return tables.flatMap((table): PageTable[] => {
    if (!isByMonth(table)) return [table];
    const own = ofMonth.find(
      (candidate) => candidate.sheetCode === table.sheetCode && candidate.tableCode === table.tableCode && (candidate.sheetCopyId ?? null) === null,
    );
    if (own === undefined) return [];

    return [
      {
        ...table,
        tableInstanceId: own.tableInstanceId,
        tableDefId: own.tableDefId,
        tableNameL10n: own.tableNameL10n,
        allowsDynamicRows: own.allowsDynamicRows,
        maxDynamicRows: own.maxDynamicRows,
        shownPeriodKey: month,
        shownPeriodEnd: periodEnd,
      },
    ];
  });
}

export interface TablesByMonth {
  /** Tables of the document as shown; the same list as given when there is no table of source events or its month is the period of the page. */
  readonly tables: readonly PageTable[] | undefined;
  /** The month did not load: the table still shows the month before, by its name. */
  readonly error: Error | null;
  readonly retry: () => void;
}

/** One more request, and only in a document with such a table when another month is chosen. */
export function useTablesByMonth(
  documentId: number,
  periodKey: number,
  tables: readonly DocumentTableDto[] | undefined,
  month: number,
  periodEndOf: (periodKey: number) => string | null,
): TablesByMonth {
  const needed = month !== periodKey && tables !== undefined && tables.some(isByMonth);
  const query = useQuery({
    queryKey: ['document-tables', documentId, month],
    queryFn: () => apiFetch<DocumentTableDto[]>(`/api/v1/documents/${documentId}/tables?periodKey=${month}`),
    enabled: needed,
  });
  const loaded = needed ? query.data : undefined;
  const current = useMemo(() => (loaded === undefined ? null : { documentId, month, tables: loaded }), [documentId, month, loaded]);
  // Until the chosen month comes, the table stays on the month before, under its name.
  const last = useRef<typeof current>(null);
  useEffect(() => {
    last.current = needed ? (current ?? last.current) : null;
  }, [needed, current]);
  const kept = last.current;
  const read =
    current ??
    (needed && kept !== null && kept.documentId === documentId && Math.trunc(kept.month / 100) === Math.trunc(periodKey / 100) ? kept : null);
  const merged = useMemo(
    () => (tables === undefined || read === null ? tables : mergeMonthTables(tables, read.tables, read.month, periodEndOf(read.month))),
    [tables, read, periodEndOf],
  );
  const refetch = query.refetch;
  const retry = useCallback(() => void refetch(), [refetch]);

  return { tables: merged, error: needed ? query.error : null, retry };
}
