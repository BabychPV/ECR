import type { JSX, ReactNode } from 'react';
import { Skeleton } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { columnDraftOf, type ColumnDraft } from './column';
import { columnKey, getColumn } from './columnApi';

/**
 * Loads an EXISTING column in full and only then gives the edit form (X-02).
 *
 * ⛔ The form does not open on incomplete data: before this it started from a poor
 * structure description and warned "Saving will clear them" — i.e. offered an
 * action that silently erased the unit, precision, registry and style. The order is the
 * same as in `AsyncBoundary`: `error` → `isPending` → data.
 *
 * ⚠ `gcTime: 0`: the draft is taken from the response once on mounting
 * (`LocalDraft`), and a response cached from the last opening would put values
 * that no longer exist on the server into the form.
 */
export function ExistingColumn({
  templateVersionId,
  tableId,
  code,
  children,
}: {
  templateVersionId: number;
  tableId: number;
  code: string;
  children: (draft: ColumnDraft) => ReactNode;
}): JSX.Element {
  const column = useQuery({
    queryKey: columnKey(templateVersionId, tableId, code),
    queryFn: () => getColumn(templateVersionId, tableId, code),
    gcTime: 0,
  });

  /*
   * ⛔ L9-26: a refusal INSTEAD of the form — only while there is no data yet. A refusal of a background re-read
   * (window focus after `staleTime`) leaves the data in the cache; before that it unmounted the form, and with it —
   * `LocalDraft` with unsaved column edits. Now `ErrorAlert` stands above the form.
   */
  if (column.data === undefined) {
    if (column.error !== null) {
      return <ErrorAlert error={column.error} onRetry={() => void column.refetch()} />;
    }

    return <Skeleton height={320} radius="sm" data-column-edit="pending" />;
  }

  return (
    <>
      {column.error !== null && <ErrorAlert error={column.error} onRetry={() => void column.refetch()} />}
      {children(columnDraftOf(column.data))}
    </>
  );
}
