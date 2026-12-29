import { useState, type JSX } from 'react';
import { Badge, Button, Group, Loader, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { DocumentSummary, SourceEntityStatus } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { showDone } from '@/shared/ui/notify';
import { deleteRowWindowMap, fetchRowWindowMaps, updateRowWindowMap, type RowWindowMap } from './rowWindowApi';
import { toggleActiveRequest } from './rowWindowForm';
import { RowWindowMapModal, summaryLabel } from './RowWindowMapModal';
import { SourceEventsKeys } from './sourceEventsData';

type Editing = { readonly mode: 'create' } | { readonly mode: 'edit'; readonly map: RowWindowMap };

/**
 * PI bindings by the row window of a source entity (HSE301 A1, FEATURE-HSE301-VIEW §4.4): target column, window,
 * selector, folding, number of sources and state; for `Integration.Manage`: create, change, pause/resume and
 * delete.
 *
 * ⚠ A section of the "PI events" tab, loaded lazily (`import()` in `SourceEventsTab`): the sources page and even more so
 * the document page do not evaluate it until the tab is opened.
 *
 * ⛔ `canManage = false` means the buttons are ABSENT, not disabled. The server rejects deleting a binding with already pulled values
 * (`409 rowWindowMapHasValues`): the reason is shown as the server text, and the way out is the pause next to it.
 */
export function RowWindowMapsPanel({
  sourceEntityId,
  entities,
  documents,
  canManage,
}: {
  readonly sourceEntityId: number;
  /** Entities of this connection: source targets in the form. */
  readonly entities: readonly SourceEntityStatus[];
  readonly documents: readonly DocumentSummary[];
  readonly canManage: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<Editing | null>(null);
  const [deleting, setDeleting] = useState<RowWindowMap | null>(null);

  const maps = useQuery({
    queryKey: SourceEventsKeys.rowWindowMaps(sourceEntityId),
    queryFn: () => fetchRowWindowMaps(sourceEntityId),
  });

  const refresh = (): void => {
    void queryClient.invalidateQueries({ queryKey: SourceEventsKeys.rowWindowMapsAll });
  };

  const toggle = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in the render: without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: (map: RowWindowMap) => updateRowWindowMap(map.id, toggleActiveRequest(map)),
    onSuccess: (map) => {
      refresh();
      showDone(map.isActive ? t('rowWindow.resumed') : t('rowWindow.paused'));
    },
    // AN-40 / L9-06: a `409` with a stale `rowVersion` would repeat on every click until the page is refreshed.
    onError: (error) => {
      if (error instanceof EcrApiError && error.problem.status === 409) refresh();
    },
  });

  const remove = useMutation({
    mutationFn: (map: RowWindowMap) => deleteRowWindowMap(map.id),
    onSuccess: () => {
      setDeleting(null);
      refresh();
      showDone(t('rowWindow.deleted'));
    },
    onError: () => setDeleting(null),
  });

  const { lost, notice } = keptRead(maps);

  return (
    <Stack gap="xs" data-row-window-maps="">
      <Group justify="space-between" align="start">
        <Stack gap="xs">
          <Title order={4}>{t('rowWindow.title')}</Title>
          <Text size="xs" c="dimmed">
            {t('rowWindow.hint')}
          </Text>
        </Stack>
        {canManage && (
          <Button onClick={() => setEditing({ mode: 'create' })} data-row-window-create="">
            {t('rowWindow.create')}
          </Button>
        )}
      </Group>

      {lost ?? notice}
      {toggle.error !== null && <ErrorAlert error={toggle.error} />}
      {remove.error !== null && <ErrorAlert error={remove.error} />}
      {maps.isPending && <Loader size="sm" />}

      {lost === null && maps.data !== undefined && maps.data.length === 0 && (
        <Text size="sm" c="dimmed" data-row-window-empty="">
          {t('rowWindow.empty')}
        </Text>
      )}

      {lost === null && maps.data !== undefined && maps.data.length > 0 && (
        <Table.ScrollContainer minWidth={720}>
          <Table data-row-window-list="" aria-label={t('rowWindow.title')}>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('rowWindow.colTarget')}</Table.Th>
                <Table.Th>{t('rowWindow.colWindow')}</Table.Th>
                <Table.Th>{t('rowWindow.colSelector')}</Table.Th>
                <Table.Th>{t('rowWindow.colSummary')}</Table.Th>
                <Table.Th>{t('rowWindow.colSources')}</Table.Th>
                <Table.Th>{t('rowWindow.colState')}</Table.Th>
                {canManage && <Table.Th>{t('rowWindow.colActions')}</Table.Th>}
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {maps.data.map((map) => (
                <Table.Tr key={map.id} data-row-window-map={map.id}>
                  <Table.Td>{map.targetColumnCode}</Table.Td>
                  <Table.Td>{`${map.startColumnCode} → ${map.endColumnCode}`}</Table.Td>
                  <Table.Td>{map.selectorColumnCode ?? t('rowWindow.noSelector')}</Table.Td>
                  <Table.Td>{summaryLabel(map.summary)}</Table.Td>
                  <Table.Td>{formatNumber(map.sources.length)}</Table.Td>
                  <Table.Td>
                    <Badge miw="max-content" tt="none" variant="light" color={map.isActive ? 'statusSuccess' : 'gray'}>
                      {map.isActive ? t('rowWindow.stateActive') : t('rowWindow.statePaused')}
                    </Badge>
                  </Table.Td>
                  {canManage && (
                    <Table.Td>
                      <Group gap="xs" wrap="nowrap">
                        <Button variant="default" onClick={() => setEditing({ mode: 'edit', map })} data-row-window-edit={map.id}>
                          {t('rowWindow.edit')}
                        </Button>
                        <Button
                          variant="default"
                          loading={toggle.isPending && toggle.variables.id === map.id}
                          onClick={() => toggle.mutate(map)}
                          data-row-window-toggle={map.id}
                        >
                          {map.isActive ? t('rowWindow.pause') : t('rowWindow.resume')}
                        </Button>
                        <Button variant="subtle" color="statusError" onClick={() => setDeleting(map)} data-row-window-delete={map.id}>
                          {t('rowWindow.delete')}
                        </Button>
                      </Group>
                    </Table.Td>
                  )}
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      {canManage && (
        <ConfirmModal
          opened={deleting !== null}
          title={t('rowWindow.deleteTitle', { target: deleting?.targetColumnCode ?? '' })}
          text={t('rowWindow.deleteText')}
          verb={t('rowWindow.delete')}
          danger
          isPending={remove.isPending}
          onConfirm={() => {
            if (deleting !== null) remove.mutate(deleting);
          }}
          onClose={() => setDeleting(null)}
        />
      )}

      {canManage && editing !== null && (
        <RowWindowMapModal
          key={editing.mode === 'edit' ? `edit-${editing.map.id}` : 'create'}
          map={editing.mode === 'edit' ? editing.map : null}
          entities={entities}
          defaultEntityId={sourceEntityId}
          documents={documents}
          onClose={() => setEditing(null)}
        />
      )}
    </Stack>
  );
}
