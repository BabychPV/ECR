import { useEffect, type JSX } from 'react';
import { Badge, Button, Group, Loader, Modal, Stack, Table, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { catalogKindLabel } from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { reclassifySourceEntities, SourceEntitiesQueryKey } from './sourceEntityApi';

/**
 * Причина зі звіту перекласифікації — людською мовою.
 *
 * ⚠ Кожен `t()` — з літералом: сторож `EndpointCoverageTests` має бачити ключі в тексті, а не в змінній.
 */
function reasonText(reason: string): string {
  switch (reason) {
    case 'eventMap':
      return t('piflow.reasonEventMap');
    case 'elementTemplate':
      return t('piflow.reasonElementTemplate');
    case 'elementAttribute':
      return t('piflow.reasonElementAttribute');
    case 'staysElement':
      return t('piflow.reasonStaysElement');
    case 'catalogUnavailable':
      return t('piflow.reasonCatalogUnavailable');
    case 'conflict':
      return t('piflow.reasonConflict');
    default:
      return reason;
  }
}

/**
 * «Класифікувати наявні сутності» (`D-597`, AC-R): пробний прогін → таблиця «код, було → стане, чому» → «Застосувати».
 *
 * ⛔ Власник монтує вікно лише відкритим: пробний прогін іде при монтуванні, і закрите вікно не ходить на сервер.
 */
export function ReclassifyEntitiesModal({
  dataSourceId,
  onClose,
}: {
  readonly dataSourceId: number;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const dry = useMutation({
    // ⚠ Відмову показує `ErrorAlert` у рендері — без `handled` сітка додала б тост (L9-01).
    meta: { handled: true },
    mutationFn: () => reclassifySourceEntities(dataSourceId, false),
  });
  const { mutate: runDry } = dry;

  const apply = useMutation({
    meta: { handled: true },
    mutationFn: () => reclassifySourceEntities(dataSourceId, true),
    onSuccess: (report) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      notifications.show({
        message: t('piflow.reclassifyDone', { count: String(report.items.filter((item) => item.fromKind !== item.toKind).length) }),
      });
      onClose();
    },
  });
  const applyLoading = usePendingLoading(apply.isPending);

  useEffect(() => {
    runDry();
  }, [runDry]);

  const items = dry.data?.items ?? [];
  const changes = items.filter((item) => item.fromKind !== item.toKind).length;

  return (
    <Modal opened onClose={onClose} title={t('piflow.reclassifyTitle')} size="xl">
      <Stack gap="sm" data-reclassify={dataSourceId}>
        <Text size="sm" c="dimmed">
          {t('piflow.reclassifyIntro')}
        </Text>

        {dry.isError && <ErrorAlert error={dry.error} onRetry={() => runDry()} />}
        {dry.isPending && <Loader size="sm" />}

        {dry.isSuccess &&
          (items.length === 0 ? (
            <Text size="sm" c="dimmed" data-reclassify-empty="">
              {t('piflow.reclassifyEmpty')}
            </Text>
          ) : (
            <Table data-reclassify-table="">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('piflow.reclassifyColCode')}</Table.Th>
                  <Table.Th>{t('piflow.reclassifyColChange')}</Table.Th>
                  <Table.Th>{t('piflow.reclassifyColReason')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {items.map((item) => (
                  <Table.Tr key={item.id} data-reclassify-row={item.code}>
                    <Table.Td>
                      <Text size="sm" ff="monospace">
                        {item.code}
                      </Text>
                    </Table.Td>
                    <Table.Td>
                      <Group gap="xs" wrap="nowrap">
                        <Badge size="xs" variant="light" color="gray">
                          {catalogKindLabel(item.fromKind)}
                        </Badge>
                        <Text size="sm">→</Text>
                        <Badge size="xs" variant={item.fromKind === item.toKind ? 'light' : 'filled'} color="gray">
                          {catalogKindLabel(item.toKind)}
                        </Badge>
                      </Group>
                    </Table.Td>
                    <Table.Td>
                      <Text size="xs" c="dimmed">
                        {reasonText(item.reason)}
                      </Text>
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          ))}

        {apply.error !== null && <ErrorAlert error={apply.error} />}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!dry.isSuccess || changes === 0}
            loading={applyLoading}
            onClick={() => {
              if (apply.isPending) return;
              apply.mutate();
            }}
            data-reclassify-apply=""
          >
            {t('piflow.reclassifyApply')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
