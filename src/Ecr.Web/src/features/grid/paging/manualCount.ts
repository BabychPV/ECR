import { useMemo } from 'react';
import { queryOptions, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import type { KnownRows } from './lostRows';

/**
 * How many manual cells a long table has and which set they are (`token`): one small answer for the menu and the active filter. Under the
 * table's prefix, so whatever re-reads the table (live refresh, recalculation) re-reads it while somebody looks at it.
 */
export const manualCountOptions = (documentId: number, tableInstanceId: number, periodKey: number) =>
  queryOptions({
    queryKey: queryKeys.slices.manual(tableInstanceId, periodKey),
    queryFn: ({ signal }) => import('./serverQuery').then((module) => module.readManualCells(documentId, { tableInstanceId, periodKey }, signal)),
  });

/**
 * What the list of problems is told of the table: its loaded rows and, for a long one, the rows with a lost reference that are not loaded
 * (`lostRows.ts`). Under the table's prefix too, so it is read again with the table. A table of one page is its own slice, nothing is asked.
 */
export function useKnownRows(documentId: number, tableInstanceId: number, periodKey: number, slice: TableSliceDto | undefined, long: boolean): KnownRows | undefined {
  const client = useQueryClient();
  const { data, isError } = useQuery({
    queryKey: queryKeys.slices.lostRows(tableInstanceId, periodKey),
    queryFn: ({ signal }) => import('./serverQuery').then((module) => module.readLostRows(client, documentId, { tableInstanceId, periodKey }, signal)),
    enabled: long && slice !== undefined,
  });

  return useMemo(() => (slice === undefined ? undefined : { ...(long && data !== undefined ? data.known(slice) : { slice, total: 0 }), unread: long && isError }), [slice, long, data, isError]);
}
