import { useState, type JSX } from 'react';
import { Anchor, Badge, Group, Loader, Select, Stack, Table, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { CollectionScheduleTab } from './CollectionScheduleTab';
import type { DataSource } from './dataSourceApi';
import { useCollectionSchedules } from './useCollectionSchedules';

/**
 * The "Schedule" tab of the connection drawer (`UI-09`, `ФВ-14.3`).
 *
 * ⚠ A schedule belongs to a source ENTITY, not to the connection
 * (`CreateCollectionScheduleRequest.sourceEntityId`). So the tab is a list
 * of this connection's schedules (the server filters `?dataSource=<code>`) and a choice of
 * one entity for which the existing `CollectionScheduleTab` lets one create,
 * change or remove a schedule. Not a form per entity: a connection can have
 * thousands of them, and a thousand forms are both slow and unreadable.
 *
 * ⚠ Entities come from the same `['sources']` query as the table above the
 * connections — the tab makes no separate request.
 *
 * ⛔ `L10`: a schedule read refusal is an `ErrorAlert`, not "no schedules".
 *
 * ⛔ `readOnly` — the list is visible, but the entity choice and the create/edit/delete forms are ABSENT (not
 * disabled): under simulation the server rejects every change (`ECR-SIM-0403`). The right
 * `Integration.EditSchedule` is not checked by the tab itself — that is done by the drawer, which does not show the tab
 * at all without it.
 */
export function DataSourceScheduleTab({
  source,
  readOnly = false,
}: {
  readonly source: DataSource;
  readonly readOnly?: boolean;
}): JSX.Element {
  const schedules = useCollectionSchedules(source.code);

  const entities = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const [selected, setSelected] = useState<number | null>(null);

  if (schedules.isError) {
    return <ErrorAlert error={schedules.error} onRetry={() => void schedules.refetch()} />;
  }

  if (entities.isError) {
    return <ErrorAlert error={entities.error} onRetry={() => void entities.refetch()} />;
  }

  if (schedules.isPending || entities.isPending) return <Loader size="sm" role="status" aria-label={t('common.loading')} />;

  const own = entities.data.filter((entity) => entity.dataSourceCode === source.code);
  const label = (entity: SourceEntityStatus): string => entity.displayName ?? entity.code;

  return (
    <Stack gap="sm" data-schedule-tab={source.code}>
      {schedules.data.length === 0 ? (
        <Text size="sm" c="dimmed" data-schedules-empty="">
          {t('sources.schedulesNone')}
        </Text>
      ) : (
        <Table data-schedules="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('sources.entity')}</Table.Th>
              <Table.Th>{t('schedule.cron')}</Table.Th>
              <Table.Th>{t('schedule.dependsOn')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {schedules.data.map((schedule) => (
              <Table.Tr key={schedule.id} data-schedule-row={schedule.sourceEntityCode}>
                <Table.Td>
                  {readOnly ? (
                    <Text size="sm">{schedule.sourceEntityName ?? schedule.sourceEntityCode}</Text>
                  ) : (
                    /* A button, not a click on the row: the row is unreachable from the keyboard. */
                    <Anchor
                      component="button"
                      type="button"
                      size="sm"
                      onClick={() => setSelected(schedule.sourceEntityId)}
                    >
                      {schedule.sourceEntityName ?? schedule.sourceEntityCode}
                    </Anchor>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap="xs">
                    <Text size="sm" ff="monospace">
                      {schedule.cron}
                    </Text>
                    {!schedule.isEnabled && (
                      <Badge variant="outline" color="gray">
                        {t('sources.scheduleOff')}
                      </Badge>
                    )}
                  </Group>
                </Table.Td>
                <Table.Td data-schedule-depends-on={schedule.dependsOnScheduleId ?? ''}>
                  {(() => {
                    const target = schedules.data.find((row) => row.id === schedule.dependsOnScheduleId);

                    // ⚠ A dependency exists but the target is not in the list (removed in a neighbouring tab): "—"
                    // would lie "no dependency", so at least the schedule number is visible.
                    if (schedule.dependsOnScheduleId == null) return '—';
                    if (target === undefined) return `#${String(schedule.dependsOnScheduleId)}`;

                    return target.sourceEntityName ?? target.sourceEntityCode;
                  })()}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      {!readOnly && own.length === 0 && (
        <Text size="sm" c="dimmed">
          {t('sources.scheduleNoEntities')}
        </Text>
      )}

      {!readOnly && own.length > 0 && (
        <Select
          label={t('sources.scheduleEntity')}
          data={own.map((entity) => ({ value: String(entity.id), label: label(entity) }))}
          value={selected === null ? null : String(selected)}
          onChange={(value) => setSelected(value === null ? null : Number(value))}
          searchable
        />
      )}

      {!readOnly && selected !== null && (
        // ⚠ A new entity — a new form: one's draft does not carry over to another.
        <CollectionScheduleTab key={selected} sourceEntityId={selected} dataSource={source.code} />
      )}
    </Stack>
  );
}
