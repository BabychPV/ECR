import { useState, type JSX } from 'react';
import { Badge, Button, Group, Loader, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { DocumentSummary } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { useFocusAfterBusy } from '@/shared/a11y/focusHooks';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { showDone } from '@/shared/ui/notify';
import { toggleActiveRequest, type VolumeMode } from './sourceEventMapForm';
import { deleteSourceEventMap, updateSourceEventMap, type SourceEventMap } from './sourceEventsApi';
import { SourceEventsKeys } from './sourceEventsData';

/** Name of the volume mode as literals, so the catalog guard sees every key. */
export function volumeModeLabel(mode: VolumeMode): string {
  switch (mode) {
    case 'None':
      return t('sourceEvents.volumeNone');
    case 'EventAttribute':
      return t('sourceEvents.volumeEventAttribute');
    case 'RowWindow':
      return t('sourceEvents.volumeRowWindow');
  }
}

/** Business key of the mapping document; if the document is not among the visible ones, its number. */
export function documentLabel(documents: readonly DocumentSummary[], documentId: number): string {
  return documents.find((document) => document.id === documentId)?.businessKey ?? `#${documentId}`;
}

/**
 * Event mappings of an entity: document, volume mode, number of fields, state; for `Integration.Manage`: create,
 * change, pause/resume and delete.
 *
 * ⛔ The server rejects deleting a mapping that already has synchronized events (`409 eventMapHasLinks`): the reason
 * is shown here as the server text, and the way out is the pause, whose button is next to it.
 */
export function SourceEventMapsPanel({
  maps,
  documents,
  canManage,
  sourceEntityId,
  onCreate,
  onEdit,
}: {
  readonly maps: UseQueryResult<SourceEventMap[]>;
  readonly documents: readonly DocumentSummary[];
  readonly canManage: boolean;
  readonly sourceEntityId: number;
  readonly onCreate: () => void;
  readonly onEdit: (map: SourceEventMap) => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [deleting, setDeleting] = useState<SourceEventMap | null>(null);

  const refresh = (): void => {
    void queryClient.invalidateQueries({ queryKey: SourceEventsKeys.maps(sourceEntityId) });
    void queryClient.invalidateQueries({ queryKey: SourceEventsKeys.eventsOf(sourceEntityId) });
  };

  const toggle = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in the render: without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: (map: SourceEventMap) => updateSourceEventMap(map.id, toggleActiveRequest(map)),
    onSuccess: (map) => {
      refresh();
      showDone(map.isActive ? t('sourceEvents.mapResumed') : t('sourceEvents.mapPaused'));
    },
    // AN-40 / L9-06: `409` means the mapping was changed after the list read it. We re-read the list so the next
    // click goes with the current version and does not hit the same refusal until the page is refreshed.
    onError: (error) => {
      if (error instanceof EcrApiError && error.problem.status === 409) refresh();
    },
  });

  const remove = useMutation({
    mutationFn: (map: SourceEventMap) => deleteSourceEventMap(map.id),
    onSuccess: () => {
      setDeleting(null);
      refresh();
      showDone(t('sourceEvents.mapDeleted'));
    },
    onError: () => setDeleting(null),
  });

  // ⚠ "Pause"/"Resume" is `loading` (= `disabled`) for the request duration: focus returns exactly to the pressed button.
  const toggleFocus = useFocusAfterBusy(toggle.isPending);

  const { lost, notice } = keptRead(maps);

  return (
    <Stack gap="xs" data-source-event-maps="">
      <Group justify="space-between">
        <Title order={4}>{t('sourceEvents.mapsTitle')}</Title>
        {canManage && (
          <Button onClick={onCreate} data-source-event-map-create="">
            {t('sourceEvents.mapCreate')}
          </Button>
        )}
      </Group>

      {lost ?? notice}
      {toggle.error !== null && <ErrorAlert error={toggle.error} />}
      {remove.error !== null && <ErrorAlert error={remove.error} />}

      {maps.isPending && maps.fetchStatus !== 'idle' && <Loader size="sm" />}

      {lost === null && maps.data !== undefined && maps.data.length === 0 && (
        <Text size="sm" c="dimmed" data-source-event-maps-empty="">
          {t('sourceEvents.mapsEmpty')}
        </Text>
      )}

      {lost === null && maps.data !== undefined && maps.data.length > 0 && (
        <Table data-source-event-map-list="" aria-label={t('sourceEvents.mapsTitle')}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('sourceEvents.document')}</Table.Th>
              <Table.Th>{t('sourceEvents.volumeMode')}</Table.Th>
              <Table.Th>{t('sourceEvents.fieldCount')}</Table.Th>
              <Table.Th>{t('sourceEvents.mapState')}</Table.Th>
              {canManage && <Table.Th>{t('sourceEvents.actions')}</Table.Th>}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {maps.data.map((map) => {
              // ⚠ Row buttons are identical in every row: the accessible name is carried by the mapping document (visible text
              // stays the start of the name, WCAG 2.5.3).
              const documentName = documentLabel(documents, map.documentId);

              return (
                <Table.Tr key={map.id} data-source-event-map={map.id}>
                  <Table.Td>{documentName}</Table.Td>
                  <Table.Td>{volumeModeLabel(map.volumeMode)}</Table.Td>
                  <Table.Td>{formatNumber(map.fields.length)}</Table.Td>
                  <Table.Td>
                    <Group gap="xs" wrap="nowrap">
                      <Badge miw="max-content" tt="none" variant="light" color={map.isActive ? 'statusSuccess' : 'gray'}>
                        {map.isActive ? t('sourceEvents.mapActive') : t('sourceEvents.mapPausedState')}
                      </Badge>
                      {/* D-465: fields on month columns: a warning without auto-fix (an EF event is a separate row). */}
                      {(map.monthColumnFieldIds?.length ?? 0) > 0 && (
                        <Badge
                          miw="max-content"
                          tt="none"
                          variant="light"
                          color="statusWarning"
                          title={t('sourceEvents.monthColumnWarningHint')}
                          data-source-event-map-month-warning=""
                        >
                          {t('sourceEvents.monthColumnWarning')}
                        </Badge>
                      )}
                    </Group>
                  </Table.Td>
                  {canManage && (
                    <Table.Td>
                      <Group gap="xs" wrap="nowrap">
                        <Button
                          variant="default"
                          aria-label={`${t('sourceEvents.mapEdit')}: ${documentName}`}
                          onClick={() => onEdit(map)}
                          data-source-event-map-edit={map.id}
                        >
                          {t('sourceEvents.mapEdit')}
                        </Button>
                        <Button
                          variant="default"
                          loading={toggle.isPending && toggle.variables.id === map.id}
                          aria-label={`${map.isActive ? t('sourceEvents.mapPause') : t('sourceEvents.mapResume')}: ${documentName}`}
                          onClick={(event) => {
                            toggleFocus.arm(event.currentTarget);
                            toggle.mutate(map);
                          }}
                          data-source-event-map-toggle={map.id}
                        >
                          {map.isActive ? t('sourceEvents.mapPause') : t('sourceEvents.mapResume')}
                        </Button>
                        <Button
                          variant="subtle"
                          color="statusError"
                          aria-label={`${t('sourceEvents.mapDelete')}: ${documentName}`}
                          onClick={() => setDeleting(map)}
                          data-source-event-map-delete={map.id}
                        >
                          {t('sourceEvents.mapDelete')}
                        </Button>
                      </Group>
                    </Table.Td>
                  )}
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      )}

      {canManage && (
        <ConfirmModal
          opened={deleting !== null}
          title={t('sourceEvents.mapDeleteTitle', {
            document: deleting === null ? '' : documentLabel(documents, deleting.documentId),
          })}
          text={t('sourceEvents.mapDeleteText')}
          verb={t('sourceEvents.mapDelete')}
          danger
          isPending={remove.isPending}
          onConfirm={() => {
            if (deleting !== null) remove.mutate(deleting);
          }}
          onClose={() => setDeleting(null)}
        />
      )}
    </Stack>
  );
}
