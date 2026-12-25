import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { EcrApiError } from '@/api/client';
import { renderWithQuery } from '@/test/render';
import type { CellBinding, CreateCellBindingsRequest } from '../bindingApi';

const createCellBindings = vi.fn<(request: CreateCellBindingsRequest) => Promise<unknown>>();
const updateCellBinding = vi.fn<(id: number, request: unknown) => Promise<unknown>>();
const deactivateCellBinding = vi.fn<(id: number) => Promise<void>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  createCellBindings: (request: CreateCellBindingsRequest) => createCellBindings(request),
  updateCellBinding: (id: number, request: unknown) => updateCellBinding(id, request),
  deactivateCellBinding: (id: number) => deactivateCellBinding(id),
  previewCellWindow: async () => ({ year: 2026, timeZoneId: 'UTC', months: [] }),
  fetchCellBindingSupport: async () => ({ bindable: true, reasonKey: null, table: 'T' }),
}));
vi.mock('@/features/piData/api', () => ({ fetchRawTags: async () => ({ tags: [] }) }));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: async () => [],
}));

import { BindingModal } from '../BindingModal';
import type { BindingMonthColumn, BindingTarget } from '../bindingModel';
import { CalendarWindow } from '../windowPresets';

const months: BindingMonthColumn[] = Array.from({ length: 12 }, (_, i) => ({
  id: 100 + i + 1,
  code: `M${String(i + 1)}`,
  monthNumber: i + 1,
  isFormula: i + 1 === 2,
  isNumeric: true,
}));

const taken = { id: 9, rowKey: 'FLARE_01', columnDefId: 105, isActive: true } as CellBinding;

const target: BindingTarget = {
  tableDefId: 40,
  rowKey: 'FLARE_01',
  rowLabel: 'Flare 1',
  monthColumns: months,
  columnDefId: 107,
  existing: [taken],
  initialSource: { sourceEntityId: 7, sourceField: 'Flare_01.Volume' },
};

function refusedRow() {
  return new EcrApiError({
    title: 'Unprocessable',
    status: 422,
    errorCode: 'ECR-INT-0422',
    correlationId: 'c-1',
    extensions2: { messageKey: 'err.ECR-INT-0422.bindingDocumentRow', rowKey: 'FLARE_01' },
  });
}

const dryRunOk = {
  dryRun: true,
  bindings: [],
  fieldMap: { created: true, id: null, isActive: true, sourceEntityId: 7, sourceField: 'Flare_01.Volume' },
  windowPreview: { year: 2026, timeZoneId: 'UTC', months: [] },
  columns: [],
  manualCells: 0,
};

/** `dryRun` response with a per-column summary: `legacy` — columns already populated by a field mapping. */
function dryRunWith(ids: readonly number[], legacy: readonly number[]) {
  return {
    ...dryRunOk,
    columns: ids.map((id) => {
      const code = `M${String(id - 100)}`;
      const refused = legacy.includes(id);

      return {
        columnDefId: id,
        columnCode: code,
        monthNumber: id - 100,
        ok: !refused,
        errorCode: refused ? 'ECR-INT-0409' : null,
        messageKey: refused ? 'err.ECR-INT-0409.bindingTargetHasLegacyMap' : null,
        params: refused ? { column: code, rowKey: 'FLARE_01' } : null,
      };
    }),
  };
}

function mount(over: Partial<BindingTarget> = {}) {
  const onClose = vi.fn();
  const onSaved = vi.fn();
  renderWithQuery(
    <MemoryRouter>
      <BindingModal target={{ ...target, ...over }} opened onClose={onClose} onSaved={onSaved} />
    </MemoryRouter>,
  );

  return { onClose, onSaved };
}

/**
 * ✎ D-603 step 8: «Bind to PI…» — a dry run of the row with PER-MONTH refusals (server catalog keys), then
 * one `POST` per row M1..M12 with the months that passed.
 *
 * Mutation proof: in `checkRow` do not unfold the response `columns` — M3 does not appear among refusals, and
 * `POST` goes with 10 columns; `targetColumns` without `applyToRow` — only M7 in the request.
 */
describe('features/piBinding/BindingModal', () => {
  beforeEach(() => {
    createCellBindings.mockReset();
    updateCellBinding.mockReset();
    deactivateCellBinding.mockReset();
  });

  it('says before the choice that the binding acts in all documents of the template', async () => {
    mount();

    const scope = await screen.findByTestId('binding-scope');
    expect(scope.textContent).toBe('⟦piBinding.scopeAllDocuments⟧');
    // Before the first field, not under the button that saves.
    expect(scope.compareDocumentPosition(screen.getByTestId('binding-check')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(createCellBindings).not.toHaveBeenCalled();
  });

  it('dryRun: ОДИН запит — формула й зайнята комірка відомі наперед, legacy-мапінг — з підсумку колонок сервера', async () => {
    createCellBindings.mockImplementationOnce(async (request) => dryRunWith(request.columnDefIds, [103, 109]));
    mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    const result = await screen.findByTestId('binding-check-result');

    // The dry-run request is one, without M2 (formula) and M5 (occupied): 10 columns; all server refusals come from one response.
    expect(createCellBindings).toHaveBeenCalledTimes(1);
    expect(createCellBindings.mock.calls[0]![0].columnDefIds).toHaveLength(10);
    expect(createCellBindings.mock.calls[0]![0].dryRun).toBe(true);

    const conflictOf = (month: number) =>
      within(result).getAllByRole('row').find((r) => r.getAttribute('data-month') === String(month))!.getAttribute('data-conflict');
    expect(conflictOf(2)).toBe('err.ECR-INT-0409.bindingTargetIsFormula');
    expect(conflictOf(3)).toBe('err.ECR-INT-0409.bindingTargetHasLegacyMap');
    expect(conflictOf(9)).toBe('err.ECR-INT-0409.bindingTargetHasLegacyMap');
    expect(conflictOf(5)).toBe('err.ECR-INT-0409.bindingCellTaken');
    expect(conflictOf(1)).toBe('');
    // Refusal text comes from the server catalog with parameters (column code).
    expect(within(result).getAllByText(/bindingTargetHasLegacyMap/)[0]!.textContent).toContain('M3');
    expect(screen.getByTestId('binding-confirm').textContent).toContain('8');
  });

  it('dryRun: відмова не про колонку — помилкою, без повторів і без підтвердження', async () => {
    createCellBindings.mockRejectedValueOnce(refusedRow());
    mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    await screen.findByTestId('binding-check-result');

    expect(createCellBindings).toHaveBeenCalledTimes(1);
    expect(screen.getByTestId('binding-confirm').hasAttribute('disabled')).toBe(true);
  });

  it('says before the write how many numbers of people stay, and nothing when there are none', async () => {
    createCellBindings.mockResolvedValueOnce({ ...dryRunOk, manualCells: 3 }).mockResolvedValueOnce(dryRunOk);
    mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    expect((await screen.findByTestId('binding-manual-cells')).textContent).toBe('⟦piBinding.manualCellsStay (count=3)⟧');

    fireEvent.click(screen.getByTestId('binding-check'));
    await waitFor(() => expect(screen.queryByTestId('binding-manual-cells')).toBeNull());
  });

  it('підтвердження: один POST рядка M1..M12 без відмовлених місяців, dryRun=false', async () => {
    createCellBindings
      .mockResolvedValueOnce(dryRunOk)
      .mockResolvedValueOnce({ ...dryRunOk, dryRun: false, bindings: Array.from({ length: 10 }, () => ({})) });
    const { onClose, onSaved } = mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    await screen.findByTestId('binding-check-result');
    // ✎ D-603: a dry run is not yet a write (the document grid does not reread the slice).
    expect(onSaved).not.toHaveBeenCalled();
    fireEvent.click(screen.getByTestId('binding-confirm'));

    await waitFor(() => expect(createCellBindings).toHaveBeenCalledTimes(2));
    const request = createCellBindings.mock.calls[1]![0];
    expect(request).toEqual({
      rowKey: 'FLARE_01',
      sourceEntityId: 7,
      sourceField: 'Flare_01.Volume',
      aggregation: 'Sum',
      isStep: false,
      allowManualOverride: true,
      window: CalendarWindow,
      columnDefIds: [101, 103, 104, 106, 107, 108, 109, 110, 111, 112],
      dryRun: false,
    });
    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(onSaved).toHaveBeenCalledTimes(1);
  });

  it('«застосувати до M1..M12» знято — лише клікнута комірка', async () => {
    createCellBindings.mockResolvedValueOnce(dryRunOk);
    mount();

    fireEvent.click(await screen.findByTestId('binding-apply-row'));
    fireEvent.click(screen.getByTestId('binding-check'));

    await waitFor(() => expect(createCellBindings).toHaveBeenCalledTimes(1));
    expect(createCellBindings.mock.calls[0]![0].columnDefIds).toEqual([107]);
  });

  it('правка: PUT з rowVersion; «Зняти прив\'язку» — лише після підтвердження', async () => {
    const binding = {
      id: 31,
      rowKey: 'FLARE_01',
      columnDefId: 104,
      columnCode: 'M4',
      monthNumber: 4,
      sourceEntityId: 7,
      sourceField: 'Flare_01.Volume',
      aggregation: 'Avg',
      isStep: true,
      allowManualOverride: false,
      isActive: true,
      rowVersion: 'AAAAAAAAB9E=',
      tableDefId: 40,
      entityFieldMapId: 5,
      window: CalendarWindow,
    } as CellBinding;
    updateCellBinding.mockResolvedValue(binding);
    deactivateCellBinding.mockResolvedValue(undefined);
    mount({ binding, columnDefId: 104 });

    expect(screen.queryByTestId('binding-check')).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: /piBinding\.save/ }));
    await waitFor(() => expect(updateCellBinding).toHaveBeenCalledTimes(1));
    expect(updateCellBinding.mock.calls[0]).toEqual([
      31,
      { aggregation: 'Avg', isStep: true, allowManualOverride: false, rowVersion: 'AAAAAAAAB9E=', window: CalendarWindow },
    ]);
  });

  it('зняття: DELETE лише після підтвердження', async () => {
    const binding = {
      id: 32,
      rowKey: 'FLARE_01',
      columnDefId: 104,
      columnCode: 'M4',
      sourceEntityId: 7,
      sourceField: 'Flare_01.Volume',
      aggregation: 'Sum',
      isStep: false,
      allowManualOverride: true,
      isActive: true,
      rowVersion: 'AA==',
      window: CalendarWindow,
    } as CellBinding;
    deactivateCellBinding.mockResolvedValue(undefined);
    mount({ binding, columnDefId: 104 });

    const [open] = await screen.findAllByRole('button', { name: /piBinding\.remove/ });
    fireEvent.click(open!);
    expect(deactivateCellBinding).not.toHaveBeenCalled();

    const confirm = (await screen.findByTestId('confirm-consequences')).closest('section, [role="dialog"]') as HTMLElement;
    fireEvent.click(within(confirm).getByRole('button', { name: /piBinding\.remove/ }));
    await waitFor(() => expect(deactivateCellBinding).toHaveBeenCalledWith(32));
  });
});
