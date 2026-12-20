import type { JSX } from 'react';
import { Button, Stack, Table, Text, Title } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { formatDateTime, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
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
export function DeletedSourcesPanel(): JSX.Element | null {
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

  const rows = (deletions.data ?? []).filter((row) => row.state !== 'Restored');
  if (deletions.isError) {
    return <ErrorAlert error={deletions.error} onRetry={() => void deletions.refetch()} />;
  }
  if (deletions.isPending) {
    return null;
  }

  return (
    <Stack gap="sm" mt="lg" data-deleted-sources="">
      <Title order={2} size="h4">
        {t('sources.trash.title')}
      </Title>
      {restore.error !== null && <ErrorAlert error={restore.error} />}
      {rows.length === 0 ? (
        <Text size="sm" c="dimmed" data-deleted-sources-empty="">
          {t('sources.trash.empty')}
        </Text>
      ) : (
      <Table.ScrollContainer minWidth={760}>
        <Table striped>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('sources.trash.object')}</Table.Th>
              <Table.Th>{t('sources.trash.deletedAt')}</Table.Th>
              <Table.Th>{t('sources.trash.reason')}</Table.Th>
              <Table.Th>{t('sources.trash.purgeAfter')}</Table.Th>
              <Table.Th>{t('sources.trash.state')}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <Table.Tr key={row.id} data-deleted-source={row.code}>
                <Table.Td>
                  <Text size="sm">
                    {kindLabel(row.kind)}{' '}
                    <Text span ff="monospace" size="sm">
                      {row.code}
                    </Text>
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm">{formatDateTime(row.deletedAt)}</Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm" truncate="end" maw={280} title={row.reason}>
                    {row.reason}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm">{formatDateTime(row.purgeAfter)}</Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm">
                    {row.state === 'Purging'
                      ? t('sources.trash.purging', { done: formatNumber(row.rowsPurged), total: formatNumber(row.rowsTotal) })
                      : stateLabel(row.state)}
                  </Text>
                  {row.state === 'PurgeBlocked' && row.blocked && (
                    <Text size="xs" c="dimmed" maw={320} data-source-trash-blocked={row.blocked.key}>
                      {t(row.blocked.key, {
                        list: row.blocked.items
                          .slice(0, 20)
                          .map((item) => (item.detail ? `${item.code} (${item.detail})` : item.code))
                          .join(', '),
                      })}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  {row.canRestore && (
                    <Button
                      size="xs"
                      variant="default"
                      loading={restoreLoading && restore.variables?.id === row.id}
                      onClick={() => {
                        if (!restore.isPending) restore.mutate(row);
                      }}
                      data-restore-source={row.code}
                    >
                      {t('sources.trash.restore')}
                    </Button>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      )}
    </Stack>
  );
}

function kindLabel(kind: SourceDeletionKind): string {
  return t(`sources.trash.kind.${kind}`);
}

function stateLabel(state: SourceDeletion['state']): string {
  return t(`sources.trash.state.${state}`);
}
