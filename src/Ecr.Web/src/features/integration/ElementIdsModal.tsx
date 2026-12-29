import { useEffect, useState, type JSX } from 'react';
import { Badge, Button, Group, Loader, Modal, Select, Stack, Table, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import {
  resolveSourceElementIds,
  setSourceEntityElementId,
  SourceEntitiesQueryKey,
  type SourceElementIdItem,
} from './sourceEntityApi';

/**
 * Element ID state in human language.
 *
 * ⚠ Every `t()` — with a literal: the key guard must see the keys in the text, not in a variable.
 */
function stateText(state: string): string {
  switch (state) {
    case 'Resolved':
      return t('piflow.elementIdStateResolved');
    case 'Ambiguous':
      return t('piflow.elementIdStateAmbiguous');
    case 'NotFound':
      return t('piflow.elementIdStateNotFound');
    default:
      return t('piflow.elementIdStateUnresolved');
  }
}

function reasonText(reason: string): string {
  switch (reason) {
    case 'resolved':
      return t('piflow.elementIdReasonResolved');
    case 'token':
      return t('piflow.elementIdReasonToken');
    case 'unique':
      return t('piflow.elementIdReasonUnique');
    case 'ambiguous':
      return t('piflow.elementIdReasonAmbiguous');
    case 'notFound':
      return t('piflow.elementIdReasonNotFound');
    case 'catalogUnavailable':
      return t('piflow.reasonCatalogUnavailable');
    case 'notSupported':
      return t('piflow.elementIdReasonNotSupported');
    default:
      return reason;
  }
}

/** Choosing one of same-named elements: candidates — ID + full path. */
function ChooseElement({ item, onChosen }: { readonly item: SourceElementIdItem; readonly onChosen: () => void }): JSX.Element {
  const [value, setValue] = useState<string | null>(null);
  const choose = useMutation({
    meta: { handled: true },
    mutationFn: (elementId: string) => setSourceEntityElementId(item.sourceEntityId, elementId),
    onSuccess: onChosen,
  });
  const chooseLoading = usePendingLoading(choose.isPending);

  return (
    <Stack gap="xs" data-element-id-choose={item.code}>
      <Select
        aria-label={t('piflow.elementIdChoose', { name: item.elementName })}
        placeholder={t('piflow.elementIdChoose', { name: item.elementName })}
        value={value}
        onChange={setValue}
        data={item.candidates.map((candidate) => ({
          value: candidate.elementId,
          label: `${candidate.paths[0] ?? item.elementName} · ${candidate.elementId}`,
        }))}
      />
      {choose.error !== null && <ErrorAlert error={choose.error} />}
      <Group justify="flex-end">
        <Button
          variant="default"
          disabled={value === null}
          loading={chooseLoading}
          onClick={() => {
            if (choose.isPending || value === null) return;
            choose.mutate(value);
          }}
          data-element-id-save={item.code}
        >
          {t('piflow.elementIdSave')}
        </Button>
      </Group>
    </Stack>
  );
}

/**
 * ✎ all1217-pi-data-flow: "Element IDs" — AF element names are not unique, collection reads by ID. A dry run → a table
 * "code, state, why"; ambiguous names — a list of candidates to choose from (the system does not guess); "Apply" — the write.
 *
 * ⛔ The owner mounts the window only when open: the dry run happens on mount.
 */
export function ElementIdsModal({
  dataSourceId,
  onClose,
}: {
  readonly dataSourceId: number;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const dry = useMutation({
    meta: { handled: true },
    mutationFn: () => resolveSourceElementIds(dataSourceId, false),
  });
  const { mutate: runDry } = dry;

  const apply = useMutation({
    meta: { handled: true },
    mutationFn: () => resolveSourceElementIds(dataSourceId, true),
    onSuccess: (report) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      notifications.show({
        message: t('piflow.elementIdsDone', {
          count: String(report.items.filter((item) => item.from !== item.to || item.reason === 'token').length),
        }),
      });
      runDry();
    },
  });
  const applyLoading = usePendingLoading(apply.isPending);

  useEffect(() => {
    runDry();
  }, [runDry]);

  const items = dry.data?.items ?? [];
  const changes = items.filter((item) => item.reason !== 'resolved' && (item.from !== item.to || item.reason === 'token')).length;
  const ambiguous = items.filter((item) => item.to === 'Ambiguous').length;

  return (
    <Modal opened onClose={onClose} title={t('piflow.elementIdsTitle')} size="xl">
      <Stack gap="sm" data-element-ids={dataSourceId}>
        <Text size="sm" c="dimmed">
          {t('piflow.elementIdsIntro')}
        </Text>

        {dry.isError && <ErrorAlert error={dry.error} onRetry={() => runDry()} />}
        {dry.isPending && <Loader size="sm" />}

        {dry.isSuccess && ambiguous > 0 && (
          <Text size="sm" data-element-ids-ambiguous={ambiguous}>
            {t('piflow.elementIdsAmbiguous', { count: String(ambiguous) })}
          </Text>
        )}

        {dry.isSuccess &&
          (items.length === 0 ? (
            <Text size="sm" c="dimmed" data-element-ids-empty="">
              {t('piflow.elementIdsEmpty')}
            </Text>
          ) : (
            <Table data-element-ids-table="">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('piflow.reclassifyColCode')}</Table.Th>
                  <Table.Th>{t('piflow.elementIdColState')}</Table.Th>
                  <Table.Th>{t('piflow.reclassifyColReason')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {items.map((item) => (
                  <Table.Tr key={item.sourceEntityId} data-element-id-row={item.code} data-element-id-state={item.to}>
                    <Table.Td>
                      <Text size="sm" ff="monospace">
                        {item.code}
                      </Text>
                      {item.elementId !== null && item.elementId !== undefined && (
                        <Text size="xs" c="dimmed" ff="monospace">
                          {item.elementId}
                        </Text>
                      )}
                    </Table.Td>
                    <Table.Td>
                      <Badge size="xs" miw="max-content" variant={item.to === 'Ambiguous' ? 'filled' : 'light'} color="gray">
                        {stateText(item.to)}
                      </Badge>
                    </Table.Td>
                    <Table.Td>
                      <Text size="xs" c="dimmed">
                        {reasonText(item.reason)}
                      </Text>
                      {item.to === 'Ambiguous' && item.candidates.length > 0 && (
                        <ChooseElement item={item} onChosen={() => runDry()} />
                      )}
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          ))}

        {apply.error !== null && <ErrorAlert error={apply.error} />}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.close')}
          </Button>
          <Button
            disabled={!dry.isSuccess || changes === 0}
            loading={applyLoading}
            onClick={() => {
              if (apply.isPending) return;
              apply.mutate();
            }}
            data-element-ids-apply=""
          >
            {t('piflow.elementIdsApply')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
