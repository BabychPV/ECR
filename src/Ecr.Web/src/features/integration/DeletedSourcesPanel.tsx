import type { JSX } from 'react';
import { Button, VisuallyHidden } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { formatDateTime, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { listOf } from './sourceImpactNames';
import { PaneHeading, Notice } from './sourcesPage/parts';
import { keptRead } from '@/shared/ui/keptRead';
import { answered, LoadingRows } from './sourcesPage/ReadsState';
import {
  listSourceDeletions,
  restoreSourceObject,
  SourceDeletionsQueryKey,
  type SourceDeletion,
  type SourceDeletionKind,
} from './sourceDeletionApi';

/**
 * ✎ integ-source-delete-cascade: the source trash — deleted connections, entities and streams; "Restore" until the end of retention.
 *
 * ✎ fx-delayed-job-overflow (tester b85, MED): an empty trash IS SHOWN — the heading and the line "trash is empty", so that
 * the administrator knows where to look for the deleted before the first deletion (before, the section vanished, and the trash "did not exist"). Restore
 * is unavailable (the period passed, being erased, the parent is in the trash) — the reason is told by the server (`409`), the button is absent only where
 * `canRestore = false`.
 */
export function DeletedSourcesPanel({ readOnly }: {
  /** Simulation: the server refuses every change, so there is no "Restore". */
  readonly readOnly: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const deletions = useQuery({ queryKey: SourceDeletionsQueryKey, queryFn: listSourceDeletions });

  const restore = useMutation({
    meta: { handled: true },
    mutationFn: (row: SourceDeletion) => restoreSourceObject(row.kind, row.objectId),
    onSuccess: (row) => {
      for (const key of [DataSourcesQueryKey, SourceEntitiesQueryKey, queryKeys.calcSubjects.list(), SourceDeletionsQueryKey]) {
        void queryClient.invalidateQueries({ queryKey: key });
      }
      notifications.show({ message: t('sources.trash.restored', { name: row.name }) });
    },
  });
  const restoreLoading = usePendingLoading(restore.isPending);

  const { lost, notice } = keptRead(deletions);
  const read = answered(deletions);
  const rows = (read ?? []).filter((row) => row.state !== 'Restored');
  return (
    <section data-deleted-sources="">
      <PaneHeading>{t('sources.page.trash')}</PaneHeading>
      <span className="ecr-src-muted">{t('sources.page.trashHint')}</span>
      {readOnly && <Notice data-sources-simulation-read-only="">{t('deny.SimulationReadOnly')}</Notice>}
      {lost ?? notice}
      {restore.error !== null && <ErrorAlert error={restore.error} />}
      {deletions.isPending && <LoadingRows />}
      {read !== undefined && rows.length === 0 && (
        <p className="ecr-src-muted" data-deleted-sources-empty="">
          {t('sources.trash.empty')}
        </p>
      )}
      {rows.length > 0 && (
        <table className="ecr-src-table" data-actions={readOnly ? undefined : ''}>
          <caption><VisuallyHidden>{t('sources.page.trash')}</VisuallyHidden></caption>
          <thead>
            <tr>
              <th scope="col">{t('sources.page.trashWhat')}</th>
              <th scope="col">{t('sources.page.trashWhen')}</th>
              <th scope="col">{t('sources.trash.reason')}</th>
              <th scope="col">{t('sources.trash.purgeAfter')}</th>
              <th scope="col">{t('sources.trash.state')}</th>
              {!readOnly && (
                <th scope="col">
                  <VisuallyHidden>{t('sources.page.colActions')}</VisuallyHidden>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.id} data-deleted-source={row.code}>
                <td>
                  <span className="ecr-src-wrap">{row.name.length > 0 ? row.name : row.code}</span>
                  <span className="ecr-src-two ecr-src-wrap">{`${kindLabel(row.kind)} ${row.code}`}</span>
                </td>
                <td className="ecr-src-nowrap">{formatDateTime(row.deletedAt)}</td>
                <td className="ecr-src-wrap">{row.reason}</td>
                <td className="ecr-src-nowrap">{formatDateTime(row.purgeAfter)}</td>
                <td>
                  {row.state === 'PurgeBlocked' ? <span className="ecr-src-warning">{stateLabel(row.state)}</span> : stateLabel(row.state)}
                  {row.state === 'Purging' && (
                    <span className="ecr-src-two">
                      {t('sources.page.purgedRows', { done: formatNumber(row.rowsPurged), total: formatNumber(row.rowsTotal) })}
                    </span>
                  )}
                  {row.state === 'PurgeBlocked' && row.blocked && (
                    <span className="ecr-src-two" data-source-trash-blocked={row.blocked.key}>
                      {t(row.blocked.key, { list: listOf(row.blocked.items) })}
                    </span>
                  )}
                </td>
                {!readOnly && (
                  <td>
                    {row.canRestore && (
                      <Button
                        size="xs"
                        variant="default"
                        loading={restoreLoading && restore.variables?.id === row.id}
                        aria-label={`${t('sources.trash.restore')}: ${row.name.length > 0 ? row.name : row.code}`}
                        onClick={() => {
                          if (!restore.isPending) restore.mutate(row);
                        }}
                        data-restore-source={row.code}
                      >
                        {t('sources.trash.restore')}
                      </Button>
                    )}
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}

function kindLabel(kind: SourceDeletionKind): string {
  return t(`sources.trash.kind.${kind}`);
}

function stateLabel(state: SourceDeletion['state']): string {
  return t(`sources.trash.state.${state}`);
}
