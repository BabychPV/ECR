import { Fragment, useMemo, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Menu, Skeleton, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import { rowModeLabel } from '@/features/templates/enumLabels';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { deactivateCellBinding, fetchCellBindingSupport, fetchCellBindings, type CellBinding } from './bindingApi';
import {
  groupBindings,
  monthColumnsOf,
  monthsSummary,
  yearColumnsOf,
  type BindingGroup,
  type BindingMonthColumn,
} from './bindingModel';
import { cellBindingKeys } from './bindingQueries';
import { useBindingModal } from './useBindingModal';
import { useLegacyConvertModal } from './useLegacyConvertModal';
import { windowSummary } from './windowPresets';

export interface TableBindingsPanelProps {
  readonly table: TemplateTable;
  /** The `Integration.Manage` right — bind, change, remove. Without it the list is view-only. */
  readonly canManage: boolean;
  /** The `Template.Edit` right: the way out may lead into the template. Without it, or not given, the person is told whom to ask. */
  readonly canEditTemplate?: boolean | undefined;
  /** ✎ D-603 step 10: template table version — «Convert to binding» also offers the bounds of the whole version. */
  readonly templateVersionId?: number | undefined;
}

/**
 * ✎ D-603 step 8: the table's «PI» tab in the template builder — rows with the «Bind to PI…» action (M1..M12 of the row) and
 * the list of the table's current bindings (`GET /tables/{id}/cell-bindings`) with editing and removal.
 *
 * ⚠ Bindings are at template-version level (TableDef/ColumnDef/RowKey) and carry over into new versions; so the tab also acts on a
 * published version — the right here is `Integration.Manage`, not `Template.Edit`.
 */
export function TableBindingsPanel({ table, canManage, canEditTemplate, templateVersionId }: TableBindingsPanelProps): JSX.Element {
  const binding = useBindingModal();
  const legacy = useLegacyConvertModal();
  const monthColumns = useMemo(() => monthColumnsOf(table.columns), [table.columns]);

  const bindings = useQuery({
    queryKey: cellBindingKeys.table(table.id),
    queryFn: () => fetchCellBindings(table.id),
  });

  // ✎ integ-pi-binding-next AC-1: a Q-17 table (month routing) — the server decides by the version layout, not the template code.
  const support = useQuery({
    queryKey: cellBindingKeys.support(table.id),
    queryFn: () => fetchCellBindingSupport(table.id),
  });
  const canBind = canManage && support.data?.bindable === true;

  // pi-binding-year: a table kept once a year also binds the cells without a month column, one by one.
  const plainColumns = useMemo(() => yearColumnsOf(table.columns), [table.columns]);
  const yearColumns = support.data?.yearCells === true ? plainColumns : [];
  const bindableColumns = [...monthColumns, ...yearColumns];

  const list = useMemo(() => bindings.data ?? [], [bindings.data]);
  const groups = useMemo(() => groupBindings(list), [list]);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const toggle = (key: string): void =>
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  const queryClient = useQueryClient();
  // Remove one binding or the whole group (each is a separate DELETE; the server removes them one by one, as before).
  const [removing, setRemoving] = useState<readonly CellBinding[] | null>(null);
  const remove = useMutation({
    mutationFn: async (items: readonly CellBinding[]) => {
      for (const item of items) await deactivateCellBinding(item.id);
    },
    onSuccess: () => {
      showDone(t('piBinding.removed'));
      setRemoving(null);
    },
    onError: showApiError,
    onSettled: () => void queryClient.invalidateQueries({ queryKey: cellBindingKeys.table(table.id) }),
  });
  const removeLoading = usePendingLoading(remove.isPending);
  const rowName = (rowKey: string): string => table.rows.find((r) => r.rowKey === rowKey)?.label ?? rowKey;

  const openRow = (rowKey: string, label: string | null): void =>
    binding.open({ tableDefId: table.id, rowKey, rowLabel: label, monthColumns, columnDefId: null, existing: list });

  const openCell = (rowKey: string, label: string | null, column: BindingMonthColumn): void =>
    binding.open({ tableDefId: table.id, rowKey, rowLabel: label, monthColumns: [column], columnDefId: null, existing: list });

  const openEdit = (b: CellBinding): void =>
    binding.open({
      tableDefId: table.id,
      rowKey: b.rowKey,
      rowLabel: rowName(b.rowKey),
      monthColumns: bindableColumns,
      columnDefId: b.columnDefId,
      binding: b,
      existing: list,
    });

  if (bindableColumns.length === 0) {
    if (plainColumns.length > 0 && support.isPending) return <Skeleton height={80} radius="sm" />;
    if (plainColumns.length > 0 && support.isError) {
      return <ErrorAlert error={support.error} onRetry={() => void support.refetch()} />;
    }

    return (
      <Text size="sm" c="dimmed" data-testid="pi-bindings-no-months">
        {canEditTemplate === true ? t('piBinding.noMonthColumns', { tab: t('ctor.tab.columns') }) : t('piBinding.noMonthColumnsAsk')}
      </Text>
    );
  }

  // F203: a binding belongs to a row of the template. Without such a row the server refuses every new binding
  // (`bindingRowNotFound` / `bindingDocumentRow`), so the tab says why there is nothing to bind and what to do. Only once the server has
  // said that the table can be bound: before that, or when the question failed, the reason may be another one.
  const hasTemplateRows = table.rowMode !== 'Dynamic' && table.rows.length > 0;

  return (
    <Stack gap="md" data-testid="pi-bindings-panel">
      {hasTemplateRows && <p className="ecr-ctor-hint">{t('piBinding.hint')}</p>}
      {hasTemplateRows && yearColumns.length > 0 && (
        <p className="ecr-ctor-hint" data-testid="pi-bindings-year-hint">
          {t('piBinding.yearCellsHint')}
        </p>
      )}

      {support.data !== undefined && !support.data.bindable && (
        <Alert color="statusWarning" role="status" data-testid="pi-bindings-not-supported">
          {t('piBinding.routedTable', { table: support.data.table })}
        </Alert>
      )}
      {support.isError && <ErrorAlert error={support.error} onRetry={() => void support.refetch()} />}
      {!hasTemplateRows && support.data?.bindable === true && (
        <Alert color="statusInfo" role="status" data-testid="pi-bindings-no-rows">
          {table.rowMode === 'Dynamic' &&
            (canEditTemplate === true
              ? t('piBinding.noTemplateRowsFree', {
                  setting: t('tableDef.rowMode'),
                  fixed: rowModeLabel('Fixed'),
                  mixed: rowModeLabel('Mixed'),
                })
              : t('piBinding.noTemplateRowsFreeAsk'))}
          {table.rowMode !== 'Dynamic' &&
            (canEditTemplate === true
              ? t('piBinding.noTemplateRowsYet', { tab: t('ctor.tab.rows') })
              : t('piBinding.noTemplateRowsYetAsk'))}
          {!canManage && <Text size="sm">{t('piBinding.askWhoBinds')}</Text>}
        </Alert>
      )}

      {canBind && (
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

      {hasTemplateRows && (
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
                    <BoundCount rowKey={row.rowKey} list={list} months={bindableColumns} />
                  </Table.Td>
                  <Table.Td>
                    {canBind && (
                      <Group justify="flex-start">
                        {monthColumns.length > 0 && (
                          <Button
                            size="xs"
                            variant="light"
                            onClick={() => openRow(row.rowKey, row.label ?? null)}
                            data-testid="pi-bindings-bind-row"
                          >
                            {t('piBinding.bindRow')}
                          </Button>
                        )}
                        {yearColumns.length === 1 && (
                          <Button
                            size="xs"
                            variant="light"
                            onClick={() => openCell(row.rowKey, row.label ?? null, yearColumns[0]!)}
                            data-testid="pi-bindings-bind-cell"
                          >
                            {t('piBinding.bindCell', { column: yearColumns[0]!.code })}
                          </Button>
                        )}
                        {yearColumns.length > 1 && (
                          <Menu position="bottom-start">
                            <Menu.Target>
                              <Button size="xs" variant="light" data-testid="pi-bindings-bind-cell-menu">
                                {t('piBinding.bindCellMenu')}
                              </Button>
                            </Menu.Target>
                            <Menu.Dropdown mah="60vh" style={{ overflowY: 'auto' }}>
                              {yearColumns.map((column) => (
                                <Menu.Item
                                  key={column.id}
                                  onClick={() => openCell(row.rowKey, row.label ?? null, column)}
                                  data-testid="pi-bindings-bind-cell"
                                >
                                  {t('piBinding.bindCell', { column: column.code })}
                                </Menu.Item>
                              ))}
                            </Menu.Dropdown>
                          </Menu>
                        )}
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
          <Table withTableBorder data-testid="pi-bindings-list">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('piBinding.col.row')}</Table.Th>
                <Table.Th>{t('piBinding.col.months')}</Table.Th>
                <Table.Th>{t('piBinding.col.tag')}</Table.Th>
                <Table.Th>{t('piBinding.aggregation')}</Table.Th>
                <Table.Th>{t('piBinding.col.window')}</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {groups.map((group) => (
                <GroupRows
                  key={group.key}
                  group={group}
                  rowName={rowName(group.rowKey)}
                  open={expanded.has(group.key)}
                  onToggle={() => toggle(group.key)}
                  canManage={canManage}
                  onEdit={openEdit}
                  onRemove={setRemoving}
                />
              ))}
            </Table.Tbody>
          </Table>
        )}
      </Stack>

      {binding.modal}
      {legacy.modal}

      <ConfirmModal
        opened={removing !== null}
        title={
          removing !== null && removing.length > 1
            ? t('piBinding.removeGroupTitle', { row: rowName(removing[0]!.rowKey), months: monthsSummary(removing) })
            : t('piBinding.removeTitle', {
                row: removing?.[0] === undefined ? '' : rowName(removing[0].rowKey),
                column: removing?.[0]?.columnCode ?? '',
              })
        }
        consequences={[t('piBinding.removeConsequence')]}
        verb={t('piBinding.remove')}
        isPending={removeLoading}
        onConfirm={() => removing !== null && remove.mutate(removing)}
        onClose={() => setRemoving(null)}
      />
    </Stack>
  );
}

/**
 * ✎ integ-pi-binding-next AC-2: a group of bindings in one line (months in short, tag, aggregation, window) and, expanded, a
 * line per month with edit and remove. "Remove all" removes the group with one confirmation.
 */
function GroupRows({
  group,
  rowName,
  open,
  onToggle,
  canManage,
  onEdit,
  onRemove,
}: {
  readonly group: BindingGroup;
  readonly rowName: string;
  readonly open: boolean;
  readonly onToggle: () => void;
  readonly canManage: boolean;
  readonly onEdit: (b: CellBinding) => void;
  readonly onRemove: (items: readonly CellBinding[]) => void;
}): JSX.Element {
  const first = group.bindings[0]!;
  const single = group.bindings.length === 1;

  return (
    <Fragment>
      <Table.Tr data-binding-group={group.key} data-binding-count={group.bindings.length}>
        <Table.Td>{rowName}</Table.Td>
        <Table.Td ff="monospace">{monthsSummary(group.bindings)}</Table.Td>
        <Table.Td ff="monospace">{first.sourceField}</Table.Td>
        <Table.Td>
          {first.aggregation}
          {first.isStep && (
            <Badge ml="xs" size="xs" variant="light">
              {t('piBinding.stepBadge')}
            </Badge>
          )}
        </Table.Td>
        <Table.Td>{windowSummary(first.window)}</Table.Td>
        <Table.Td>
          <Group justify="flex-end" gap="xs" wrap="nowrap">
            {single
              ? canManage && (
                  <Button size="xs" variant="subtle" onClick={() => onEdit(first)}>
                    {t('piBinding.edit')}
                  </Button>
                )
              : (
                  <Button
                    size="xs"
                    variant="subtle"
                    onClick={onToggle}
                    aria-expanded={open}
                    data-testid="pi-bindings-group-toggle"
                  >
                    {open ? t('piBinding.group.hide') : t('piBinding.group.show', { count: group.bindings.length })}
                  </Button>
                )}
            {canManage && (
              <Button size="xs" variant="subtle" color="statusError" onClick={() => onRemove(group.bindings)}>
                {single ? t('piBinding.remove') : t('piBinding.group.removeAll')}
              </Button>
            )}
          </Group>
        </Table.Td>
      </Table.Tr>
      {open &&
        !single &&
        group.bindings.map((b) => (
          <Table.Tr key={b.id} data-binding={b.id}>
            <Table.Td />
            <Table.Td ff="monospace">
              {b.monthNumber === null ? b.columnCode : `M${String(b.monthNumber)} · ${b.columnCode}`}
            </Table.Td>
            <Table.Td colSpan={3} />
            <Table.Td>
              {canManage && (
                <Group justify="flex-end" gap="xs" wrap="nowrap">
                  <Button size="xs" variant="subtle" onClick={() => onEdit(b)}>
                    {t('piBinding.edit')}
                  </Button>
                  <Button size="xs" variant="subtle" color="statusError" onClick={() => onRemove([b])}>
                    {t('piBinding.remove')}
                  </Button>
                </Group>
              )}
            </Table.Td>
          </Table.Tr>
        ))}
    </Fragment>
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
