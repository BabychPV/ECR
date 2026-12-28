import type { JSX } from 'react';
import { Button, Group, Table, Text } from '@mantine/core';
import { ReorderCell, ReorderableRows } from '@/features/templates/ReorderControls';
import { rowKindLabel } from '@/features/templates/enumLabels';
import { useUnitOptions } from '@/features/templates/useUnitOptions';
import { unitSymbol } from '@/features/units/unitFormat';
import { t } from '@/shared/i18n';
import type { TemplateRow, TemplateTable } from './ctorModel';

/**
 * Rows of a FIXED table (the "Rows" tab of the constructor, `UI-36`).
 *
 * ⚠ Extracted from `TemplateVersionPage.tsx` without a behaviour change. A dynamic table
 * (`RowMode.Dynamic`) does not get here: the domain (`TableDef.AddRow`) rejects its
 * rows by a template, they appear during work.
 */
export interface RowsTableProps {
  readonly table: TemplateTable;
  readonly canEditStructure: boolean;
  readonly reorderPending: boolean;
  readonly deletingRowKey: string | null;
  readonly onReorder: (from: number, to: number) => void;
  readonly onAdd: () => void;
  readonly onEdit: (row: TemplateRow) => void;
  readonly onDelete: (row: TemplateRow) => void;
  readonly onFormula: (row: TemplateRow) => void;
  /** The "Rows" heading over the table; in the tab its role is taken by the tab itself. */
  readonly withTitle?: boolean;
}

export function RowsTable({
  table,
  canEditStructure,
  reorderPending,
  deletingRowKey,
  onReorder,
  onAdd,
  onEdit,
  onDelete,
  onFormula,
  withTitle = true,
}: RowsTableProps): JSX.Element {
  // Only a table whose rows have units asks for their names.
  const { units } = useUnitOptions(table.rows.some((row) => row.unitId != null));
  const unitOf = (unitId: number | null | undefined): string => {
    if (unitId == null) return '—';
    if (units.data === undefined) return units.isError ? t('grid.nameUnknown') : '…';
    const unit = units.data.find((known) => known.id === unitId);

    return unit === undefined ? t('grid.nameUnknown') : unitSymbol(unit);
  };

  return (
    <>
      <Group justify={withTitle ? 'space-between' : 'flex-end'} mt="sm">
        {withTitle && (
          <Text fw={600} size="sm" c="dimmed">
            {t('rows.title')}
          </Text>
        )}
        {canEditStructure && (
          <Button size="xs" variant="default" onClick={onAdd}>
            {t('rows.add')}
          </Button>
        )}
      </Group>

      {table.rows.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('rows.empty')}
        </Text>
      ) : (
        <Table striped withTableBorder mt="xs">
          <Table.Thead>
            <Table.Tr>
              {canEditStructure && <Table.Th>{t('reorder.column')}</Table.Th>}
              <Table.Th>{t('rows.label')}</Table.Th>
              <Table.Th>{t('rows.rowKind')}</Table.Th>
              <Table.Th>{t('rows.unit')}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {/* AN-15: the row order — `RowDef.Ordinal` via `PATCH …/presentation` (`reorder.ts`). */}
            <ReorderableRows items={table.rows} enabled={canEditStructure && !reorderPending} onMove={onReorder}>
              {(row, index, drag) => (
                <Table.Tr key={row.rowKey} {...drag.targetProps(index)}>
                  {canEditStructure && (
                    <Table.Td>
                      <ReorderCell
                        index={index}
                        count={table.rows.length}
                        name={row.label ?? row.rowKey}
                        disabled={reorderPending}
                        onMove={onReorder}
                        drag={drag}
                      />
                    </Table.Td>
                  )}
                  <Table.Td>
                    {row.label ?? row.rowKey}{' '}
                    <Text span c="dimmed">
                      ({row.rowKey})
                    </Text>
                  </Table.Td>
                  <Table.Td>{rowKindLabel(row.rowKind)}</Table.Td>
                  <Table.Td>{unitOf(row.unitId)}</Table.Td>
                  <Table.Td>
                    {canEditStructure && (
                      <Group gap="xs" wrap="nowrap" justify="flex-end">
                        <Button size="xs" variant="subtle" onClick={() => onEdit(row)}>
                          {t('rows.edit')}
                        </Button>
                        <Button
                          size="xs"
                          variant="subtle"
                          color="statusError"
                          loading={deletingRowKey === row.rowKey}
                          onClick={() => onDelete(row)}
                        >
                          {t('rows.delete')}
                        </Button>
                        <Button size="xs" variant="subtle" onClick={() => onFormula(row)}>
                          {t('formulas.edit')}
                        </Button>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              )}
            </ReorderableRows>
          </Table.Tbody>
        </Table>
      )}
    </>
  );
}
