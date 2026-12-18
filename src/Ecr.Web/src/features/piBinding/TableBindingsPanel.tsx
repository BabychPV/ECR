import { useMemo, useState, type JSX } from 'react';
import { Badge, Button, Group, Skeleton, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { deactivateCellBinding, fetchCellBindings, type CellBinding } from './bindingApi';
import { monthColumnsOf, type BindingMonthColumn } from './bindingModel';
import { cellBindingKeys } from './bindingQueries';
import { useBindingModal } from './useBindingModal';
import { useLegacyConvertModal } from './useLegacyConvertModal';
import { windowSummary } from './windowPresets';

export interface TableBindingsPanelProps {
  readonly table: TemplateTable;
  /** Право `Integration.Manage` — прив'язати, змінити, зняти. Без нього перелік лише для перегляду. */
  readonly canManage: boolean;
  /** ✎ D-603 крок 10: версія шаблону таблиці — «Перевести на прив'язку» пропонує й межі всієї версії. */
  readonly templateVersionId?: number | undefined;
}

/**
 * ✎ D-603 крок 8: вкладка «PI» таблиці в конструкторі шаблону — рядки з дією «Прив'язати до PI…» (M1..M12 рядка) і
 * перелік чинних прив'язок таблиці (`GET /tables/{id}/cell-bindings`) з правкою та зняттям.
 *
 * ⚠ Прив'язки — рівня версії шаблону (TableDef/ColumnDef/RowKey) і переходять у нові версії; тому вкладка діє й на
 * опублікованій версії — право тут `Integration.Manage`, а не `Template.Edit`.
 */
export function TableBindingsPanel({ table, canManage, templateVersionId }: TableBindingsPanelProps): JSX.Element {
  const binding = useBindingModal();
  const legacy = useLegacyConvertModal();
  const monthColumns = useMemo(() => monthColumnsOf(table.columns), [table.columns]);

  const bindings = useQuery({
    queryKey: cellBindingKeys.table(table.id),
    queryFn: () => fetchCellBindings(table.id),
  });

  const list = bindings.data ?? [];
  const queryClient = useQueryClient();
  const [removing, setRemoving] = useState<CellBinding | null>(null);
  const remove = useMutation({
    mutationFn: (id: number) => deactivateCellBinding(id),
    onSuccess: () => {
      showDone(t('piBinding.removed'));
      setRemoving(null);
      void queryClient.invalidateQueries({ queryKey: cellBindingKeys.table(table.id) });
    },
    onError: showApiError,
  });
  const rowName = (rowKey: string): string => table.rows.find((r) => r.rowKey === rowKey)?.label ?? rowKey;

  const openRow = (rowKey: string, label: string | null): void =>
    binding.open({ tableDefId: table.id, rowKey, rowLabel: label, monthColumns, columnDefId: null, existing: list });

  const openEdit = (b: CellBinding): void =>
    binding.open({
      tableDefId: table.id,
      rowKey: b.rowKey,
      rowLabel: rowName(b.rowKey),
      monthColumns,
      columnDefId: b.columnDefId,
      binding: b,
      existing: list,
    });

  if (monthColumns.length === 0) {
    return (
      <Text size="sm" c="dimmed" data-testid="pi-bindings-no-months">
        {t('piBinding.noMonthColumns')}
      </Text>
    );
  }

  return (
    <Stack gap="md" data-testid="pi-bindings-panel">
      <p className="ecr-ctor-hint">{t('piBinding.hint')}</p>

      {canManage && (
        <Group justify="flex-end">
          <Button
            size="xs"
            variant="default"
            onClick={() =>
              legacy.open({
                scope: { tableDefId: table.id },
                wider: templateVersionId === undefined ? null : { templateVersionId },
              })
            }
            data-testid="pi-bindings-convert-legacy"
          >
            {t('piBinding.legacy.open')}
          </Button>
        </Group>
      )}

      {table.rowMode !== 'Dynamic' && table.rows.length > 0 && (
        <Stack gap="xs">
          <Title order={4}>{t('piBinding.rowsTitle')}</Title>
          <Table striped withTableBorder data-testid="pi-bindings-rows">
            <Table.Tbody>
              {table.rows.map((row) => (
                <Table.Tr key={row.rowKey} data-row={row.rowKey}>
                  <Table.Td>
                    {row.label ?? row.rowKey}{' '}
                    <Text span c="dimmed">
                      ({row.rowKey})
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    <BoundCount rowKey={row.rowKey} list={list} months={monthColumns} />
                  </Table.Td>
                  <Table.Td>
                    {canManage && (
                      <Group justify="flex-end">
                        <Button size="xs" variant="subtle" onClick={() => openRow(row.rowKey, row.label ?? null)}>
                          {t('piBinding.bindRow')}
                        </Button>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Stack>
      )}

      <Stack gap="xs">
        <Title order={4}>{t('piBinding.listTitle')}</Title>
        {bindings.isError ? (
          <ErrorAlert error={bindings.error} onRetry={() => void bindings.refetch()} />
        ) : bindings.data === undefined ? (
          <Skeleton height={80} radius="sm" />
        ) : list.length === 0 ? (
          <Text size="sm" c="dimmed">
            {t('piBinding.listEmpty')}
          </Text>
        ) : (
          <Table striped withTableBorder data-testid="pi-bindings-list">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('piBinding.col.row')}</Table.Th>
                <Table.Th>{t('piBinding.col.column')}</Table.Th>
                <Table.Th>{t('piBinding.col.tag')}</Table.Th>
                <Table.Th>{t('piBinding.aggregation')}</Table.Th>
                <Table.Th>{t('piBinding.col.window')}</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {[...list]
                .sort((a, b) => a.rowKey.localeCompare(b.rowKey) || (a.monthNumber ?? 0) - (b.monthNumber ?? 0))
                .map((b) => (
                  <Table.Tr key={b.id} data-binding={b.id}>
                    <Table.Td>{rowName(b.rowKey)}</Table.Td>
                    <Table.Td ff="monospace">{b.columnCode}</Table.Td>
                    <Table.Td ff="monospace">{b.sourceField}</Table.Td>
                    <Table.Td>
                      {b.aggregation}
                      {b.isStep && (
                        <Badge ml="xs" size="xs" variant="light">
                          {t('piBinding.stepBadge')}
                        </Badge>
                      )}
                    </Table.Td>
                    <Table.Td>{windowSummary(b.window)}</Table.Td>
                    <Table.Td>
                      {canManage && (
                        <Group justify="flex-end" gap="xs" wrap="nowrap">
                          <Button size="xs" variant="subtle" onClick={() => openEdit(b)}>
                            {t('piBinding.edit')}
                          </Button>
                          <Button size="xs" variant="subtle" color="statusError" onClick={() => setRemoving(b)}>
                            {t('piBinding.remove')}
                          </Button>
                        </Group>
                      )}
                    </Table.Td>
                  </Table.Tr>
                ))}
            </Table.Tbody>
          </Table>
        )}
      </Stack>

      {binding.modal}
      {legacy.modal}

      <ConfirmModal
        opened={removing !== null}
        title={t('piBinding.removeTitle', { row: removing === null ? '' : rowName(removing.rowKey), column: removing?.columnCode ?? '' })}
        consequences={[t('piBinding.removeConsequence')]}
        verb={t('piBinding.remove')}
        isPending={remove.isPending}
        onConfirm={() => removing !== null && remove.mutate(removing.id)}
        onClose={() => setRemoving(null)}
      />
    </Stack>
  );
}

function BoundCount({
  rowKey,
  list,
  months,
}: {
  readonly rowKey: string;
  readonly list: readonly CellBinding[];
  readonly months: readonly BindingMonthColumn[];
}): JSX.Element {
  const bound = list.filter((b) => b.rowKey === rowKey && months.some((m) => m.id === b.columnDefId)).length;

  return (
    <Text size="sm" {...(bound === 0 ? { c: 'dimmed' } : {})}>
      {t('piBinding.boundCount', { bound, total: months.length })}
    </Text>
  );
}
