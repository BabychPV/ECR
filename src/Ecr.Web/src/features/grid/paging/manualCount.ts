import { queryOptions } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';

/**
 * How many manual cells a long table has and which set they are (`token`): one small answer for the menu and the active filter. Under the
 * table's prefix, so whatever re-reads the table (live refresh, recalculation) re-reads it while somebody looks at it.
 */
export const manualCountOptions = (documentId: number, tableInstanceId: number, periodKey: number) =>
  queryOptions({
    queryKey: queryKeys.slices.manual(tableInstanceId, periodKey),
    queryFn: ({ signal }) => import('./serverQuery').then((module) => module.readManualCells(documentId, { tableInstanceId, periodKey }, signal)),
  });
