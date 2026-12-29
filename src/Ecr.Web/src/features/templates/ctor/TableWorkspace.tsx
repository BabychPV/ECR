import { Suspense, type JSX, type ReactNode } from 'react';
import { Button, Code, Group, Skeleton, Table, Tabs, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { listValidationRules, validationRulesKey } from '@/features/templates/validationRuleApi';
import { rowModeLabel } from '@/features/templates/enumLabels';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { cellFormulasOf, formulasOf, type CtorTab, type FormulaTarget, type LocatedTable } from './ctorModel';
import { FormulaManualOverrideToggle } from '@/features/templates/FormulaManualOverrideToggle';
import { permitSheetBindingsEnabled } from '@/features/permits/permitFeatures';
import { sheetNameOf, tableNameOf } from './CtorTree';
import { lazyPart } from '@/shared/ui/lazyPart';

// ⚠ Both tabs are separate chunks (the 250 KB route budget, `D-132`): the same module
// is already lazy in the page dialogs, so no second code appears in the bundle.
const ValidationRuleList = lazyPart(async () => ({
  default: (await import('@/features/templates/ValidationRuleList')).ValidationRuleList,
}));
const TablePreview = lazyPart(async () => ({
  default: (await import('@/features/templates/TablePreview')).TablePreview,
}));
// The "Permit binding" tab (PM-11): a separate chunk, needed only by whoever opened it.
const PermitBindingPanel = lazyPart(async () => ({
  default: (await import('@/features/permits/bindings/PermitBindingPanel')).PermitBindingPanel,
}));
// ✎ D-603 step 8: the "PI" tab is a separate chunk; the binding dialog inside is another, lazy one (`useBindingModal`).
const TableBindingsPanel = lazyPart(async () => ({
  default: (await import('@/features/piBinding/TableBindingsPanel')).TableBindingsPanel,
}));

export interface TableWorkspaceProps {
  readonly templateVersionId: number;
  readonly located: LocatedTable;
  readonly tab: CtorTab;
  readonly onTab: (tab: CtorTab) => void;
  /** The tree switch (a narrow screen) — on the left in the workspace header, as in the mockup. */
  readonly treeToggle: ReactNode;
  /** The "Columns" tab: the page's `ColumnsTable`. */
  readonly columns: ReactNode;
  /** The "Rows" tab: the page's `RowsTable`; `null` — the table is dynamic. */
  readonly rows: ReactNode;
  readonly canEditStructure: boolean;
  readonly deleting: boolean;
  readonly deletingRuleCode: string | null;
  readonly onProperties: () => void;
  readonly onConditionalFormat: () => void;
  /** The "Column groups" dialog (a presentation operation — available on a published version too). */
  readonly onManageGroups: () => void;
  readonly canEditPresentation: boolean;
  /**
   * ✎ D-461: the `Template.Edit` right — the "Allow manual value" switch (works on a published version too).
   * Absent — like `canEditPresentation`.
   */
  readonly canToggleManualOverride?: boolean;
  /**
   * ✎ D-603 step 8: the right to see cell bindings to PI (`Integration.View` or `Integration.Manage`) — the "PI" tab.
   * Absent — no tab.
   */
  readonly canViewPiBindings?: boolean;
  /** ✎ D-603 step 8: `Integration.Manage` — "Bind to PI…", editing and unbinding. */
  readonly canManagePiBindings?: boolean;
  readonly onDelete: () => void;
  readonly onAddColumn: () => void;
  readonly onFormula: (target: FormulaTarget) => void;
  readonly onAddRule: () => void;
  readonly onDeleteRule: (code: string) => void;
}

/**
 * The workspace of the chosen table (`UI-36`): the header "1.1 Name · sheet" with the table
 * actions and the tabs Columns / Rows / Formulas / Validation rules / Preview
 * (mockup `screens-templates.js`, `ctor-columns` … `ctor-preview`).
 *
 * ⚠ ONE table is mounted: on a version with 91 tables and ~3000 columns the tree
 * plus one table replaces a stack of collapsed items (`LazyTableSlots` is no longer needed here).
 */
export function TableWorkspace(props: TableWorkspaceProps): JSX.Element {
  const { templateVersionId, located, onTab, canEditStructure } = props;
  // PERMIT-USAGE item 1 (human 30.10): the "Permit binding" tab is hidden by a flag; `?tab=permit` then shows "Columns".
  const permitTab = permitSheetBindingsEnabled();
  const piTab = props.canViewPiBindings === true || props.canManagePiBindings === true;
  const tab: CtorTab =
    (props.tab === 'permit' && !permitTab) || (props.tab === 'pi' && !piTab) ? 'columns' : props.tab;
  const { table, sheet, no } = located;
  const formulas = formulasOf(table);
  const cellFormulas = cellFormulasOf(table);
  const canToggleOverride = props.canToggleManualOverride ?? props.canEditPresentation;

  // The rule counter — only when the list is already loaded (an open tab or the cache):
  // a separate request on every table choice for the sake of a number is not needed.
  const rules = useQuery({
    queryKey: validationRulesKey(templateVersionId, table.id),
    queryFn: () => listValidationRules(templateVersionId, table.id),
    enabled: false,
  });

  const count = (n: number | undefined): ReactNode =>
    n === undefined ? null : (
      <Text span size="xs" c="dimmed" ml="xs" ff="monospace">
        {n}
      </Text>
    );

  return (
    <section aria-labelledby="ctor-table-title" data-testid="ctor-table" data-table-id={table.id}>
      <div className="ecr-ctor-pane-h">
        {props.treeToggle}
        <span className="ecr-ctor-chip">{no}</span>
        <h2 id="ctor-table-title">{tableNameOf(table)}</h2>
        <span className="ecr-ctor-meta">
          {sheetNameOf(sheet)} · {table.code} · {rowModeLabel(table.rowMode)}
        </span>
        {canEditStructure && (
          <div className="ecr-ctor-actions">
            <Button size="xs" variant="subtle" onClick={props.onProperties}>
              {t('ctor.tableProperties')}
            </Button>
            <Button size="xs" variant="subtle" onClick={props.onConditionalFormat}>
              {t('conditionalFormat.title')}
            </Button>
            <Button size="xs" variant="subtle" color="statusError" loading={props.deleting} onClick={props.onDelete}>
              {t('tableDef.delete')}
            </Button>
          </div>
        )}
      </div>

      <div className="ecr-ctor-body">
        <Tabs value={tab} onChange={(value) => onTab((value ?? 'columns') as CtorTab)} keepMounted={false}>
          <Tabs.List mb="sm">
            <Tabs.Tab value="columns">
              {t('ctor.tab.columns')}
              {count(table.columns.length)}
            </Tabs.Tab>
            <Tabs.Tab value="rows">
              {t('ctor.tab.rows')}
              {count(table.rowMode === 'Dynamic' ? undefined : table.rows.length)}
            </Tabs.Tab>
            <Tabs.Tab value="formulas">
              {t('ctor.tab.formulas')}
              {count(formulas.length + cellFormulas.length)}
            </Tabs.Tab>
            <Tabs.Tab value="rules">
              {t('ctor.tab.rules')}
              {count(rules.data?.length)}
            </Tabs.Tab>
            <Tabs.Tab value="preview">{t('ctor.tab.preview')}</Tabs.Tab>
            {permitTab && <Tabs.Tab value="permit">{t('ctor.tab.permit')}</Tabs.Tab>}
            {piTab && <Tabs.Tab value="pi">{t('piBinding.tab')}</Tabs.Tab>}
          </Tabs.List>

          <Tabs.Panel value="columns">
            <Group justify="space-between" align="center" wrap="nowrap">
              <p className="ecr-ctor-hint">{t('ctor.columnsHint')}</p>
              <Group gap="xs" wrap="nowrap">
                {props.canEditPresentation && (
                  <Button variant="default" onClick={props.onManageGroups} data-testid="manage-column-groups">
                    {t('colgroups.manage')}
                  </Button>
                )}
                {canEditStructure && (
                  <Button variant="default" onClick={props.onAddColumn}>
                    {t('columns.add')}
                  </Button>
                )}
              </Group>
            </Group>
            {props.columns}
          </Tabs.Panel>

          <Tabs.Panel value="rows">
            {props.rows === null ? <p className="ecr-ctor-hint">{t('ctor.rowsDynamic')}</p> : props.rows}
          </Tabs.Panel>

          <Tabs.Panel value="formulas">
            <p className="ecr-ctor-hint">{t('ctor.formulasHint')}</p>
            {formulas.length === 0 && cellFormulas.length === 0 ? (
              <Text size="sm" c="dimmed">
                {t('ctor.formulasEmpty')}
              </Text>
            ) : (
              <Table striped withTableBorder data-testid="ctor-formulas">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('ctor.formulaTarget')}</Table.Th>
                    <Table.Th>{t('ctor.formulaExpression')}</Table.Th>
                    <Table.Th>{t('formulas.manualOverrideColumn')}</Table.Th>
                    <Table.Th />
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {formulas.map((target) => {
                    const key = target.kind === 'Column' ? `c:${target.column.code}` : `r:${target.row.rowKey}`;
                    const name =
                      target.kind === 'Column'
                        ? localized(target.column.headerL10n) || target.column.code
                        : (target.row.label ?? target.row.rowKey);
                    const code =
                      target.kind === 'Column'
                        ? [target.column.code, target.column.unitSymbol].filter(Boolean).join(' · ')
                        : `${t('ctor.formulaRow')} · ${target.row.rowKey}`;

                    return (
                      <Table.Tr key={key}>
                        <Table.Td>
                          <Text size="sm">{name}</Text>
                          <Text size="xs" c="dimmed">
                            {code}
                          </Text>
                        </Table.Td>
                        <Table.Td>
                          <Code>{target.expression}</Code>
                        </Table.Td>
                        <Table.Td>
                          {/* ✎ D-461: only column and cell formulas — a row formula in input columns is edited
                              even without the flag (human decision 30.10), the switch there would change nothing. */}
                          {target.kind === 'Column' &&
                            target.column.formulaId !== null &&
                            target.column.formulaId !== undefined && (
                              <FormulaManualOverrideToggle
                                templateVersionId={templateVersionId}
                                formulaId={target.column.formulaId}
                                allow={target.column.allowManualOverride === true}
                                disabled={!canToggleOverride}
                              />
                            )}
                        </Table.Td>
                        <Table.Td>
                          {canEditStructure && (
                            <Group justify="flex-end">
                              <Button size="xs" variant="subtle" onClick={() => props.onFormula(target)}>
                                {t('formulas.edit')}
                              </Button>
                            </Group>
                          )}
                        </Table.Td>
                      </Table.Tr>
                    );
                  })}
                  {cellFormulas.map(({ formula, column, row }) => (
                    <Table.Tr key={`cell:${formula.formulaId}`} data-cell-formula={formula.formulaId}>
                      <Table.Td>
                        <Text size="sm">
                          {column === null ? formula.columnDefId : localized(column.headerL10n) || column.code}
                          {' · '}
                          {row?.label ?? formula.rowKey}
                        </Text>
                        <Text size="xs" c="dimmed">
                          {t('formulas.cellTarget')} · {column?.code ?? formula.columnDefId} · {formula.rowKey}
                        </Text>
                      </Table.Td>
                      <Table.Td>
                        <Code>{formula.expression}</Code>
                      </Table.Td>
                      <Table.Td>
                        <FormulaManualOverrideToggle
                          templateVersionId={templateVersionId}
                          formulaId={formula.formulaId}
                          allow={formula.allowManualOverride}
                          disabled={!canToggleOverride}
                        />
                      </Table.Td>
                      <Table.Td />
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}
          </Tabs.Panel>

          <Tabs.Panel value="rules">
            <Group justify="space-between" align="center" wrap="nowrap">
              <p className="ecr-ctor-hint">{t('ctor.rulesHint')}</p>
              {canEditStructure && (
                <Button variant="default" onClick={props.onAddRule}>
                  {t('ctor.addRule')}
                </Button>
              )}
            </Group>
            <Suspense fallback={<Skeleton height={80} radius="sm" />}>
              <ValidationRuleList
                templateVersionId={templateVersionId}
                tableDefId={table.id}
                disabled={!canEditStructure}
                deletingCode={props.deletingRuleCode}
                onDelete={props.onDeleteRule}
              />
            </Suspense>
          </Tabs.Panel>

          <Tabs.Panel value="preview">
            <Suspense fallback={<Skeleton height={160} radius="sm" />}>
              <TablePreview templateVersionId={templateVersionId} table={table} />
            </Suspense>
          </Tabs.Panel>

          {permitTab && (
            <Tabs.Panel value="permit">
              <p className="ecr-ctor-hint">{t('ctor.permitHint')}</p>
              <Suspense fallback={<Skeleton height={160} radius="sm" />}>
                <PermitBindingPanel templateVersionId={templateVersionId} table={table} canEdit={canEditStructure} />
              </Suspense>
            </Tabs.Panel>
          )}

          {piTab && (
            <Tabs.Panel value="pi">
              <Suspense fallback={<Skeleton height={160} radius="sm" />}>
                <TableBindingsPanel
                  table={table}
                  canManage={props.canManagePiBindings === true}
                  canEditTemplate={props.canEditPresentation}
                  templateVersionId={templateVersionId}
                />
              </Suspense>
            </Tabs.Panel>
          )}
        </Tabs>
      </div>
    </section>
  );
}
