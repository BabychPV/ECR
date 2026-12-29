import { Suspense, useState, type JSX } from 'react';
import { Badge, Button, Checkbox, Group, Paper, Table, Text } from '@mantine/core';
import type { TemplateColumnDto } from '@/api/types';
import { columnOffersFormula } from '@/features/templates/column';
import { ReorderCell, ReorderableRows } from '@/features/templates/ReorderControls';
import { dataTypeLabel } from '@/features/templates/enumLabels';
import { localized } from '@/shared/i18n/localized';
import { hasTotal } from '@/features/grid/totalTypes';
import { t } from '@/shared/i18n';
import { groupPath } from './columnGroupPath';
import type { TemplateTable } from './ctorModel';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * ⚠ A lazy chunk (route budget D-132, 250 KB gzip): the dialog is needed only after "Edit selected…", and a static
 * import added it to the `TemplateVersionPage` graph (251.5 KB). The same technique as in the page editors.
 */
const BulkGroupDialog = lazyPart(async () => ({
  default: (await import('./BulkGroupDialog')).BulkGroupDialog,
}));

/**
 * Columns of one table of a template version (the "Columns" tab of the constructor, `UI-36`).
 *
 * ⚠ Extracted from `TemplateVersionPage.tsx` without a behaviour change: the state and mutations
 * stay on the page, here — only the row markup and callbacks.
 *
 * ✎ 10.11 (PERMITES §3 plan, mockup `?dialog=edit-selected`, KIT §6.5.1): the "Group" column (the heading
 * group path) and row selection with the panel "N selected · Edit selected… · Clear selection". The selection is the local
 * state of the table; the bulk edit is `BulkGroupDialog`, one all-or-nothing PATCH.
 */
export interface ColumnsTableProps {
  readonly table: TemplateTable;
  /** The version and its current look revision — for the bulk edit with `expectedPresentationRevision`. */
  readonly templateVersionId: number;
  readonly presentationRevision: number;
  /** `Template.Edit`: перестановка й «Appearance» законні й в опублікованій версії (`ФВ-7.2`). */
  readonly canEditPresentation: boolean;
  /** `Template.Edit` AND `isEditable` of the version: structure (edit, delete, formula). */
  readonly canEditStructure: boolean;
  readonly reorderPending: boolean;
  readonly deletingCode: string | null;
  readonly onReorder: (from: number, to: number) => void;
  readonly onUsage: (column: TemplateColumnDto) => void;
  readonly onPresentation: (column: TemplateColumnDto) => void;
  readonly onEdit: (column: TemplateColumnDto) => void;
  readonly onDelete: (column: TemplateColumnDto) => void;
  readonly onFormula: (column: TemplateColumnDto) => void;
}

export function ColumnsTable({
  table,
  templateVersionId,
  presentationRevision,
  canEditPresentation,
  canEditStructure,
  reorderPending,
  deletingCode,
  onReorder,
  onUsage,
  onPresentation,
  onEdit,
  onDelete,
  onFormula,
}: ColumnsTableProps): JSX.Element {
  const [picked, setPicked] = useState<ReadonlySet<number>>(new Set());
  const [bulkOpen, setBulkOpen] = useState(false);

  // After the structure is re-read, vanished columns drop out of the selection by themselves.
  const selected = table.columns.filter((column) => picked.has(column.id));
  const allPicked = table.columns.length > 0 && selected.length === table.columns.length;

  const toggle = (id: number, on: boolean): void => {
    setPicked((previous) => {
      const next = new Set(previous);
      if (on) next.add(id);
      else next.delete(id);
      return next;
    });
  };

  const clear = (): void => setPicked(new Set());

  return (
    <>
      {canEditPresentation && selected.length > 0 && (
        <Paper withBorder p="xs" mt="xs" role="toolbar" aria-label={t('columns.bulkToolbar')} data-columns-bulk="bar">
          <Group gap="sm" wrap="wrap">
            <Text fw={600} size="sm" role="status" aria-live="polite">
              {t('columns.selectedCount', { count: selected.length })}
            </Text>
            <Button size="xs" onClick={() => setBulkOpen(true)} data-columns-bulk="edit">
              {t('columns.editSelected')}
            </Button>
            <Button size="xs" variant="subtle" onClick={clear}>
              {t('columns.clearSelection')}
            </Button>
          </Group>
        </Paper>
      )}

      <Table striped withTableBorder mt="xs">
        <Table.Thead>
          <Table.Tr>
            {canEditPresentation && (
              <Table.Th w={36}>
                <Checkbox
                  aria-label={t('columns.selectAll')}
                  checked={allPicked}
                  indeterminate={selected.length > 0 && !allPicked}
                  onChange={(event) => setPicked(event.currentTarget.checked ? new Set(table.columns.map((c) => c.id)) : new Set())}
                />
              </Table.Th>
            )}
            {canEditPresentation && <Table.Th>{t('reorder.column')}</Table.Th>}
            <Table.Th>{t('version.column')}</Table.Th>
            <Table.Th>{t('version.type')}</Table.Th>
            <Table.Th>{t('version.unit')}</Table.Th>
            <Table.Th>{t('colgroups.field')}</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          <ReorderableRows items={table.columns} enabled={canEditPresentation && !reorderPending} onMove={onReorder}>
            {(column, index, drag) => (
              <Table.Tr key={column.id} {...drag.targetProps(index)}>
                {canEditPresentation && (
                  <Table.Td>
                    <Checkbox
                      aria-label={t('columns.selectOne', { name: localized(column.headerL10n) || column.code })}
                      checked={picked.has(column.id)}
                      onChange={(event) => toggle(column.id, event.currentTarget.checked)}
                    />
                  </Table.Td>
                )}
                {canEditPresentation && (
                  <Table.Td>
                    <ReorderCell
                      index={index}
                      count={table.columns.length}
                      name={localized(column.headerL10n) || column.code}
                      disabled={reorderPending}
                      onMove={onReorder}
                      drag={drag}
                    />
                  </Table.Td>
                )}
                <Table.Td>
                  {localized(column.headerL10n) || column.code}{' '}
                  <Text span c="dimmed">
                    ({column.code})
                  </Text>
                  {column.isHidden && (
                    <Badge ml="xs" size="xs" variant="outline">
                      {t('version.hidden')}
                    </Badge>
                  )}
                  {hasTotal(column.dataType) && column.showTotal === false && (
                    <Badge ml="xs" size="xs" variant="outline">
                      {t('columns.noTotal')}
                    </Badge>
                  )}
                </Table.Td>
                <Table.Td>
                  {dataTypeLabel(column.dataType)}
                  {column.isReadOnly && (
                    <Badge ml="xs" size="xs" variant="light">
                      {t('version.readOnly')}
                    </Badge>
                  )}
                </Table.Td>
                <Table.Td>{column.unitSymbol ?? '—'}</Table.Td>
                <Table.Td data-column-group={column.code}>
                  {column.headerGroupId == null ? (
                    '—'
                  ) : (
                    <Text span size="sm" c="dimmed">
                      {groupPath(table.headerGroups, column.headerGroupId)}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap="xs" wrap="nowrap" justify="flex-end">
                    {/* ⛔ ФВ-8.14: кнопка є для КОЖНОЇ колонки завжди — `total: 0` теж відповідь. */}
                    <Button size="xs" variant="subtle" data-column-usage="trigger" onClick={() => onUsage(column)}>
                      {t('registries.tabUsage')}
                    </Button>
                    {/* ⚠ An edit here does not need a new version: the label, order, format and
                        видимість — презентаційний шар (`ФВ-7.2`). */}
                    {canEditPresentation && (
                      <Button size="xs" variant="subtle" onClick={() => onPresentation(column)}>
                        {t('version.presentation')}
                      </Button>
                    )}
                    {canEditStructure && (
                      <>
                        <Button size="xs" variant="subtle" onClick={() => onEdit(column)}>
                          {t('columns.edit')}
                        </Button>
                        <Button
                          size="xs"
                          variant="subtle"
                          color="statusError"
                          loading={deletingCode === column.code}
                          onClick={() => onDelete(column)}
                        >
                          {t('columns.delete')}
                        </Button>
                        {/* p3-1110: the column formula — only on a computed column (ColumnDef.IsComputed, the server
                            refuses ECR-TMPL-4227) or to remove an existing one. */}
                        {columnOffersFormula(column) && (
                          <Button size="xs" variant="subtle" onClick={() => onFormula(column)} data-column-formula="trigger">
                            {t('formulas.edit')}
                          </Button>
                        )}
                      </>
                    )}
                  </Group>
                </Table.Td>
              </Table.Tr>
            )}
          </ReorderableRows>
        </Table.Tbody>
      </Table>

      {bulkOpen && (
        <Suspense fallback={null}>
        <BulkGroupDialog
          templateVersionId={templateVersionId}
          presentationRevision={presentationRevision}
          columns={selected}
          headerGroups={table.headerGroups}
          opened={bulkOpen}
          onClose={() => setBulkOpen(false)}
          onApplied={clear}
        />
        </Suspense>
      )}
    </>
  );
}
