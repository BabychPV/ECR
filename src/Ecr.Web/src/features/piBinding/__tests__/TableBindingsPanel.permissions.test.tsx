import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import { TableWorkspace } from '@/features/templates/ctor/TableWorkspace';

const fetchCellBindings = vi.fn<(tableDefId: number) => Promise<unknown>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  fetchCellBindings: (id: number) => fetchCellBindings(id),
  deactivateCellBinding: vi.fn(),
  fetchCellBindingSupport: async () => ({ bindable: true, reasonKey: null, table: 'Flares' }),
}));

import { TableBindingsPanel } from '../TableBindingsPanel';
import { CalendarWindow } from '../windowPresets';

const month = (n: number) => ({
  id: 100 + n,
  code: `M${String(n)}`,
  dataType: 'Decimal',
  formulaExpression: null,
  isMonthColumn: true,
  monthNumber: n,
});

const table = {
  id: 40,
  code: 'Flares',
  nameL10n: { values: { en: 'Flares' } },
  ordinal: 1,
  rowMode: 'Fixed',
  rows: [{ rowKey: 'FLARE_01', label: 'Flare 1', ordinal: 0 }],
  columns: Array.from({ length: 12 }, (_, i) => month(i + 1)),
} as unknown as TemplateTable;

const binding = {
  id: 31,
  rowKey: 'FLARE_01',
  columnDefId: 104,
  columnCode: 'M4',
  monthNumber: 4,
  sourceField: 'Flare_01.Volume',
  aggregation: 'Sum',
  isStep: false,
  isActive: true,
  window: CalendarWindow,
};

function workspace(
  rights: { view?: boolean; manage?: boolean; editTemplate?: boolean },
  shown: TemplateTable = table,
  tab: 'columns' | 'pi' = 'columns',
) {
  renderWithQuery(
    <TableWorkspace
      templateVersionId={7}
      located={{ sheet: { code: 'S', nameL10n: { values: { en: 'Sheet' } } } as never, sheetNo: 1, table: shown, no: '1.1' }}
      tab={tab}
      onTab={vi.fn()}
      treeToggle={null}
      columns={null}
      rows={null}
      canEditStructure={false}
      deleting={false}
      deletingRuleCode={null}
      onProperties={vi.fn()}
      onConditionalFormat={vi.fn()}
      onDelete={vi.fn()}
      onAddColumn={vi.fn()}
      onFormula={vi.fn()}
      onAddRule={vi.fn()}
      onManageGroups={vi.fn()}
      canEditPresentation={rights.editTemplate === true}
      onDeleteRule={vi.fn()}
      canViewPiBindings={rights.view === true}
      canManagePiBindings={rights.manage === true}
    />,
  );
}

/**
 * ✎ D-603 step 8: the «Bind to PI…» entry in the builder — visible only with the right the bindings API asks for:
 * the list (`GET`) — `Integration.View`/`Manage`, actions — only `Integration.Manage`.
 *
 * Mutation proof: `canManage={props.canManagePiBindings === true}` → `true` in `TableWorkspace` (or remove
 * `canManage &&` in the panel) breaks «without Manage — view only».
 */
describe('features/piBinding — права входу з конструктора таблиці', () => {
  beforeEach(() => {
    fetchCellBindings.mockReset();
    fetchCellBindings.mockResolvedValue([binding]);
  });

  it('без права інтеграції вкладки «PI» немає', () => {
    workspace({});

    expect(screen.queryByRole('tab', { name: /piBinding\.tab/ })).toBeNull();
  });

  it('з Integration.View вкладка є', () => {
    workspace({ view: true });

    expect(screen.getByRole('tab', { name: /piBinding\.tab/ })).toBeTruthy();
  });

  it('без Manage — лише перегляд: ні «Прив\'язати до PI…», ні правки, ні зняття', async () => {
    renderWithQuery(<TableBindingsPanel table={table} canManage={false} />);

    await screen.findByTestId('pi-bindings-list');
    expect(fetchCellBindings).toHaveBeenCalledWith(40);
    expect(screen.queryByRole('button', { name: /piBinding\.bindRow/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /piBinding\.edit/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /piBinding\.remove/ })).toBeNull();
  });

  it('з Manage — дія рядка, правка й зняття прив\'язки', async () => {
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    await screen.findByTestId('pi-bindings-list');
    expect(screen.getByRole('button', { name: /piBinding\.bindRow/ })).toBeTruthy();
    expect(screen.getByRole('button', { name: /piBinding\.edit/ })).toBeTruthy();
    expect(screen.getAllByRole('button', { name: /piBinding\.remove/ }).length).toBeGreaterThan(0);
  });

  it.each([true, false])('F203: the tab knows whether this person may change the template (%s)', async (editTemplate) => {
    fetchCellBindings.mockResolvedValue([]);
    workspace({ view: true, manage: true, editTemplate }, { ...table, rows: [] } as unknown as TemplateTable, 'pi');

    const said = (await screen.findByTestId('pi-bindings-no-rows')).textContent ?? '';
    expect(said).toContain('piBinding.noTemplateRowsYet');
    expect(said.includes('Ask')).toBe(!editTemplate);
  });
});
