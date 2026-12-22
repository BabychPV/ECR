import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary } from '@/api/types';
import { mayLockRows } from '@/features/rowLocks/mayLockRows';
import { t } from '@/shared/i18n';
import { MeQueryKey, type MeDto } from '@/shared/session/useSession';
import type { GridRowActionsProps } from './GridRowActions';

/**
 * The buttons of `GridRowActions` before its chunk: the same buttons with the same texts, disabled, so the toolbar does not move.
 * Read from the cache once: the real ones take over in a moment.
 */
export function GridRowActionsPlaceholder({
  documentId, periodKey, canDelete, lockTable, locks,
}: Pick<GridRowActionsProps, 'documentId' | 'periodKey' | 'canDelete' | 'lockTable' | 'locks'>): JSX.Element {
  const client = useQueryClient();
  const card = client.getQueryData<DocumentSummary>(queryKeys.document.summary(documentId, periodKey));

  return (
    <>
      {canDelete && <Button variant="default" disabled>{t('grid.deleteRow')}</Button>}
      {lockTable !== null && mayLockRows(card?.canLockRows, client.getQueryData<MeDto>(MeQueryKey)) && (
        <Button variant="default" disabled>{t('rowLock.lockAction')}</Button>
      )}
      {lockTable !== null && locks.length > 0 && <Button variant="subtle" disabled>{t('rowLock.listAction', { count: locks.length })}</Button>}
    </>
  );
}
