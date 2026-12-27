import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { renderWithQuery } from '@/test/render';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import type { CellBinding, CellWindow, CellWindowPreviewRequest } from '../bindingApi';

const fetchCellBindings = vi.fn<(tableDefId: number) => Promise<unknown>>();
const fetchCellBindingSupport = vi.fn<(tableDefId: number) => Promise<unknown>>();
const previewCellWindow = vi.fn<(request: CellWindowPreviewRequest) => Promise<unknown>>();
const createCellBindings = vi.fn<(request: unknown) => Promise<unknown>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  fetchCellBindings: (id: number) => fetchCellBindings(id),
  fetchCellBindingSupport: (id: number) => fetchCellBindingSupport(id),
  previewCellWindow: (request: CellWindowPreviewRequest) => previewCellWindow(request),
  createCellBindings: (request: unknown) => createCellBindings(request),
  deactivateCellBinding: vi.fn(),
  updateCellBinding: vi.fn(),
}));
vi.mock('@/features/piData/api', () => ({ fetchRawTags: async () => ({ tags: [] }) }));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: async () => [{ id: 7, code: 'FLARE_T', displayName: 'Flare stack T', dataSourceCode: 'PI_AIR', isActive: true }],
}));

import { BindingModal } from '../BindingModal';
import type { BindingMonthColumn, BindingTarget } from '../bindingModel';
import { TableBindingsPanel } from '../TableBindingsPanel';
import { CalendarWindow, MonthEndWindow } from '../windowPresets';
import { WindowEditor } from '../WindowEditor';

const months: BindingMonthColumn[] = Array.from({ length: 12 }, (_, i) => ({
  id: 101 + i,
  code: `M${String(i + 1)}`,
  monthNumber: i + 1,
  isFormula: false,
  isNumeric: true,
}));

const table = {
  id: 40,
  code: 'Flares',
  nameL10n: { values: { en: 'Flares' } },
  ordinal: 1,
  rowMode: 'Fixed',
  rows: [{ rowKey: 'FLARE_01', label: 'Flare 1', ordinal: 0 }],
  columns: months.map((m) => ({ id: m.id, code: m.code, dataType: 'Decimal', isMonthColumn: true, monthNumber: m.monthNumber })),
} as unknown as TemplateTable;

const bindingOf = (month: number, over: Partial<CellBinding> = {}): CellBinding =>
  ({
    id: 300 + month,
    rowKey: 'FLARE_01',
    columnDefId: 100 + month,
    columnCode: `M${String(month)}`,
    monthNumber: month,
    sourceEntityId: 7,
    sourceField: 'FlareDailyReport_V',
    aggregation: 'Sum',
    isStep: false,
    allowManualOverride: true,
    isActive: true,
    rowVersion: 'AA==',
    tableDefId: 40,
    entityFieldMapId: 5,
    window: CalendarWindow,
    ...over,
  }) as CellBinding;

/** Boundaries by the request's WINDOW: a calendar month gives "CAL-…", anything else "END-…". */
function yearFor(request: CellWindowPreviewRequest) {
  const calendar = request.window === null || request.window === undefined || request.window.startDay === 1;
  return {
    year: request.year,
    timeZoneId: 'UTC',
    months: Array.from({ length: 12 }, (_, i) => ({
      month: i + 1,
      localFrom: calendar ? `CAL-${String(i + 1)}` : `END-${String(i + 1)}`,
      localTo: calendar ? `CAL-${String(i + 2)}` : `END-${String(i + 2)}`,
      fromUtc: '',
      toUtc: '',
    })),
  };
}

beforeEach(() => {
  fetchCellBindings.mockReset();
  fetchCellBindingSupport.mockReset();
  previewCellWindow.mockReset();
  createCellBindings.mockReset();
  fetchCellBindingSupport.mockResolvedValue({ bindable: true, reasonKey: null, table: 'Flares' });
  previewCellWindow.mockImplementation(async (request) => yearFor(request));
});

/**
 * ✎ integ-pi-binding-next: defects from testers b88/b89 in the "PI" tab and the binding dialog.
 *
 * Mutations: in `TableBindingsPanel` `canBind = canManage` (without `bindable`) turns "Q-17 table" red; `groupBindings` →
 * one group per binding turns "12 months — one group" red; in `WindowEditor` `settled = true` turns "no flash" red.
 */
describe('features/piBinding — integ-pi-binding-next', () => {
  it('AC-1: Q-17 table (server decision) — an explanation, no "Bind to PI…" and no transfer', async () => {
    fetchCellBindings.mockResolvedValue([]);
    fetchCellBindingSupport.mockResolvedValue({ bindable: false, reasonKey: 'piBinding.routedTable', table: 'LAND_T1' });
    renderWithQuery(<TableBindingsPanel table={table} canManage templateVersionId={7} />);

    const alert = await screen.findByTestId('pi-bindings-not-supported');
    expect(alert.textContent).toContain('piBinding.routedTable');
    expect(alert.textContent).toContain('LAND_T1');
    expect(fetchCellBindingSupport).toHaveBeenCalledWith(40);
    expect(screen.queryByRole('button', { name: /piBinding\.bindRow/ })).toBeNull();
    expect(screen.queryByTestId('pi-bindings-convert-legacy')).toBeNull();
  });

  it('AC-1: the dialog from the grid on a Q-17 table — the explanation at once, no form and no "Check"', async () => {
    fetchCellBindingSupport.mockResolvedValue({ bindable: false, reasonKey: 'piBinding.routedTable', table: 'LAND_T1' });
    const target: BindingTarget = { tableDefId: 40, rowKey: 'FLARE_01', monthColumns: months, columnDefId: 101 };
    renderWithQuery(
      <MemoryRouter>
        <BindingModal target={target} opened onClose={vi.fn()} />
      </MemoryRouter>,
    );

    expect((await screen.findByTestId('binding-not-supported')).textContent).toContain('LAND_T1');
    expect(screen.queryByTestId('binding-check')).toBeNull();
    expect(screen.queryByTestId('window-editor')).toBeNull();
  });

  it('AC-R: a table without routing — the row action is there', async () => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    expect(await screen.findByRole('button', { name: /piBinding\.bindRow/ })).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-not-supported')).toBeNull();
  });

  it.each([
    { rowMode: 'Dynamic', rows: [], text: 'piBinding.noTemplateRowsFree' },
    { rowMode: 'Fixed', rows: [], text: 'piBinding.noTemplateRowsYet' },
    { rowMode: 'Mixed', rows: [], text: 'piBinding.noTemplateRowsYet' },
  ])('F203: $rowMode table without a row of the template — why nothing can be bound and what to do', async (over) => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(<TableBindingsPanel table={{ ...table, ...over } as unknown as TemplateTable} canManage />);

    expect((await screen.findByTestId('pi-bindings-no-rows')).textContent).toContain(over.text);
    expect(screen.queryByText(/piBinding\.hint/)).toBeNull();
    expect(screen.queryByTestId('pi-bindings-rows')).toBeNull();
  });

  it.each([
    { rowMode: 'Dynamic', canEditTemplate: true, text: 'piBinding.noTemplateRowsFree' },
    { rowMode: 'Dynamic', canEditTemplate: false, text: 'piBinding.noTemplateRowsFreeAsk' },
    { rowMode: 'Fixed', canEditTemplate: true, text: 'piBinding.noTemplateRowsYet' },
    { rowMode: 'Fixed', canEditTemplate: false, text: 'piBinding.noTemplateRowsYetAsk' },
  ])('F203: $rowMode table, may change the template: $canEditTemplate - the next step is one this person can do', async (over) => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(
      <TableBindingsPanel
        table={{ ...table, rowMode: over.rowMode, rows: [] } as unknown as TemplateTable}
        canManage
        canEditTemplate={over.canEditTemplate}
      />,
    );

    const said = (await screen.findByTestId('pi-bindings-no-rows')).textContent ?? '';
    expect(said).toContain(over.text);
    expect(said.includes('Ask')).toBe(!over.canEditTemplate);
  });

  it.each(
    ['Dynamic', 'Fixed'].flatMap((rowMode) =>
      [true, false].flatMap((canEditTemplate) => [true, false].map((canManage) => ({ rowMode, canEditTemplate, canManage }))),
    ),
  )('D05: $rowMode table, template $canEditTemplate, binding $canManage - who may not bind reads whom to ask', async (over) => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(
      <TableBindingsPanel
        table={{ ...table, rowMode: over.rowMode, rows: [] } as unknown as TemplateTable}
        canManage={over.canManage}
        canEditTemplate={over.canEditTemplate}
      />,
    );

    const said = (await screen.findByTestId('pi-bindings-no-rows')).textContent ?? '';
    expect(said.includes('⟦piBinding.askWhoBinds⟧')).toBe(!over.canManage);
  });

  it.each([
    { canEditTemplate: true, text: 'piBinding.noMonthColumns' },
    { canEditTemplate: false, text: 'piBinding.noMonthColumnsAsk' },
  ])('F203: a table without month columns, may change the template: $canEditTemplate - the same', async (over) => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(
      <TableBindingsPanel
        table={{ ...table, columns: [] } as unknown as TemplateTable}
        canManage
        canEditTemplate={over.canEditTemplate}
      />,
    );

    const said = (await screen.findByTestId('pi-bindings-no-months')).textContent ?? '';
    expect(said).toContain(over.text);
    expect(said.includes('Ask')).toBe(!over.canEditTemplate);
  });

  it('F203: until the server has said whether the table can be bound, the tab gives no reason', async () => {
    fetchCellBindings.mockResolvedValue([]);
    let answer: (support: unknown) => void = () => undefined;
    fetchCellBindingSupport.mockReturnValue(
      new Promise((resolve) => {
        answer = resolve;
      }),
    );
    renderWithQuery(<TableBindingsPanel table={{ ...table, rows: [] } as unknown as TemplateTable} canManage />);

    expect(await screen.findByTestId('pi-bindings-panel')).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-no-rows')).toBeNull();

    answer({ bindable: true, reasonKey: null, table: 'Flares' });
    expect(await screen.findByTestId('pi-bindings-no-rows')).toBeTruthy();
  });

  it('F203: when the question fails, the tab shows the failure and not a reason it does not know', async () => {
    fetchCellBindings.mockResolvedValue([]);
    fetchCellBindingSupport.mockRejectedValue(new Error('no answer'));
    renderWithQuery(<TableBindingsPanel table={{ ...table, rows: [] } as unknown as TemplateTable} canManage />);

    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-no-rows')).toBeNull();
  });

  it('F203: a table with a row of the template does not say that it has none', async () => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    expect(await screen.findByTestId('pi-bindings-rows')).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-no-rows')).toBeNull();
  });

  it('pi-binding-year: a table kept once a year offers its cells without a month column, an ordinary one does not', async () => {
    fetchCellBindings.mockResolvedValue([]);
    const noMonths = {
      ...table,
      columns: [
        { id: 201, code: 'NAME', dataType: 'String', formulaExpression: null, isMonthColumn: false, monthNumber: null },
        { id: 202, code: 'VOLUME', dataType: 'Decimal', formulaExpression: null, isMonthColumn: false, monthNumber: null },
        { id: 203, code: 'TOTAL', dataType: 'Decimal', formulaExpression: 'VOLUME*2', isMonthColumn: false, monthNumber: null },
      ],
    } as unknown as TemplateTable;

    fetchCellBindingSupport.mockResolvedValue({ bindable: true, reasonKey: null, table: 'Flares', yearCells: true });
    const { unmount } = renderWithQuery(<TableBindingsPanel table={noMonths} canManage />);
    const buttons = await screen.findAllByTestId('pi-bindings-bind-cell');
    expect(buttons).toHaveLength(1);
    expect(buttons[0]!.textContent).toContain('VOLUME');
    expect(screen.getByTestId('pi-bindings-year-hint').textContent).toContain('piBinding.yearCellsHint');
    expect(screen.queryByTestId('pi-bindings-bind-row')).toBeNull();
    unmount();

    fetchCellBindingSupport.mockResolvedValue({ bindable: true, reasonKey: null, table: 'Flares', yearCells: false });
    renderWithQuery(<TableBindingsPanel table={noMonths} canManage />);
    expect(await screen.findByTestId('pi-bindings-no-months')).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-bind-cell')).toBeNull();
  });

  it('pi-binding-year: many columns without a month — one menu per row, not a button per cell', async () => {
    fetchCellBindings.mockResolvedValue([]);
    const wide = {
      ...table,
      columns: Array.from({ length: 20 }, (_, i) => ({
        id: 300 + i, code: `V${i}`, dataType: 'Decimal', formulaExpression: null, isMonthColumn: false, monthNumber: null,
      })),
    } as unknown as TemplateTable;
    fetchCellBindingSupport.mockResolvedValue({ bindable: true, reasonKey: null, table: 'Flares', yearCells: true });
    renderWithQuery(<TableBindingsPanel table={wide} canManage />);

    const menus = await screen.findAllByTestId('pi-bindings-bind-cell-menu');
    expect(menus).toHaveLength(wide.rows.length);
    expect(screen.queryAllByTestId('pi-bindings-bind-cell')).toHaveLength(0);

    fireEvent.click(menus[0]!);
    const items = await screen.findAllByTestId('pi-bindings-bind-cell');
    expect(items).toHaveLength(20);
    expect(items[7]!.textContent).toContain('V7');
  });

  it('AC-2: 12 months with the same tag and window — one group "M1–M12", expands per month', async () => {
    fetchCellBindings.mockResolvedValue([
      ...Array.from({ length: 12 }, (_, i) => bindingOf(i + 1)),
      bindingOf(5, { id: 999, sourceField: 'Other_V', columnDefId: 999, columnCode: 'X5' }),
    ]);
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    await screen.findByTestId('pi-bindings-list');
    const groups = document.querySelectorAll('[data-binding-group]');
    expect(groups).toHaveLength(2);
    expect(groups[0]!.getAttribute('data-binding-count')).toBe('12');
    expect(groups[0]!.textContent).toContain('M1–M12');
    expect(document.querySelectorAll('[data-binding]')).toHaveLength(0);

    fireEvent.click(screen.getByTestId('pi-bindings-group-toggle'));
    expect(document.querySelectorAll('[data-binding]')).toHaveLength(12);
    expect(screen.getByRole('button', { name: /piBinding\.group\.removeAll/ })).toBeTruthy();
  });

  it('AC-2: editing one cell — the entity name, not the id, and the boundaries of its month only', async () => {
    const binding = bindingOf(4);
    renderWithQuery(
      <MemoryRouter>
        <BindingModal
          target={{ tableDefId: 40, rowKey: 'FLARE_01', monthColumns: months, columnDefId: 104, binding }}
          opened
          onClose={vi.fn()}
        />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByTestId('binding-source').textContent).toContain('Flare stack T'));
    const preview = await screen.findByTestId('window-preview');
    expect(preview.querySelectorAll('tbody tr')).toHaveLength(1);
    expect(preview.querySelector('tbody')!.textContent).toContain('M4');
  });

  it('AC-2: after "Check" the result scrolls into view and gets focus', async () => {
    const scroll = vi.spyOn(HTMLElement.prototype, 'scrollIntoView');
    createCellBindings.mockResolvedValue({
      dryRun: true,
      bindings: [],
      fieldMap: { created: false, id: 5, isActive: true, sourceEntityId: 7, sourceField: 'FlareDailyReport_V' },
      windowPreview: { year: 2026, timeZoneId: 'UTC', months: [] },
      columns: months.map((m) => ({
        columnDefId: m.id,
        columnCode: m.code,
        monthNumber: m.monthNumber,
        ok: true,
        errorCode: null,
        messageKey: null,
        params: null,
      })),
    });
    const target: BindingTarget = {
      tableDefId: 40,
      rowKey: 'FLARE_01',
      monthColumns: months,
      columnDefId: null,
      initialSource: { sourceEntityId: 7, sourceField: 'FlareDailyReport_V' },
    };
    renderWithQuery(
      <MemoryRouter>
        <BindingModal target={target} opened onClose={vi.fn()} />
      </MemoryRouter>,
    );

    const check = await screen.findByTestId('binding-check');
    await waitFor(() => expect((check as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(check);
    const result = await screen.findByTestId('binding-check-result');
    await waitFor(() => expect(scroll).toHaveBeenCalled());
    expect(scroll.mock.contexts.at(-1)).toBe(result);
    expect(document.activeElement).toBe(result);
    scroll.mockRestore();
  });

  it('AC-4 (LOW): right after choosing "N days" the table does not show the calendar month boundaries', async () => {
    function Harness() {
      const [value, setValue] = useState<CellWindow>(CalendarWindow);
      return <WindowEditor value={value} tableDefId={40} onChange={setValue} />;
    }
    renderWithQuery(<Harness />);
    await screen.findByText('CAL-1');

    fireEvent.click(screen.getByTestId('window-preset-monthEnd'));
    expect(screen.queryByText('CAL-1')).toBeNull();
    await screen.findByText('END-1');
    expect(previewCellWindow.mock.calls.at(-1)![0].window).toEqual(MonthEndWindow);
  });

  it('AC-4 (MED): N = 45 — a message with the range and a range hint, the window does not change', () => {
    const onChange = vi.fn();
    renderWithQuery(<WindowEditor value={MonthEndWindow} tableDefId={40} onChange={onChange} />);

    const start = screen.getByTestId('window-month-end-start');
    expect(screen.getAllByText(/piBinding\.window\.daysBeforeEndHint/)).toHaveLength(2);
    fireEvent.change(start, { target: { value: '45' } });

    expect(onChange).not.toHaveBeenCalled();
    expect(screen.getByText(/piBinding\.window\.daysBeforeEndRange.*max=28/)).toBeTruthy();
    fireEvent.blur(start);
    expect((start as HTMLInputElement).value).toBe('45');
  });
});
