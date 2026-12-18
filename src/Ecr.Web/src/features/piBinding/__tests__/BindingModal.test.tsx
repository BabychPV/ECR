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

function legacyMap(column: string) {
  return new EcrApiError({
    title: 'Conflict',
    status: 409,
    errorCode: 'ECR-INT-0409',
    correlationId: 'c-1',
    extensions2: { messageKey: 'err.ECR-INT-0409.bindingTargetHasLegacyMap', column, rowKey: 'FLARE_01' },
  });
}

const dryRunOk = {
  dryRun: true,
  bindings: [],
  fieldMap: { created: true, id: null, isActive: true, sourceEntityId: 7, sourceField: 'Flare_01.Volume' },
  windowPreview: { year: 2026, timeZoneId: 'UTC', months: [] },
};

function mount(over: Partial<BindingTarget> = {}) {
  const onClose = vi.fn();
  renderWithQuery(
    <MemoryRouter>
      <BindingModal target={{ ...target, ...over }} opened onClose={onClose} />
    </MemoryRouter>,
  );

  return { onClose };
}

/**
 * ✎ D-603 крок 8: «Прив'язати до PI…» — пробний запуск рядка з відмовами ПО МІСЯЦЯХ (ключі каталогу сервера), потім
 * один `POST` на рядок M1..M12 з тими місяцями, що пройшли.
 *
 * Мутаційний доказ: прибрати повтор без відмовленої колонки в `checkRow` — M3 не з'являється серед відмов, а
 * `POST` іде з 10 колонками; `targetColumns` без `applyToRow` — у запиті лише M7.
 */
describe('features/piBinding/BindingModal', () => {
  beforeEach(() => {
    createCellBindings.mockReset();
    updateCellBinding.mockReset();
    deactivateCellBinding.mockReset();
  });

  it('dryRun: відмови по місяцях — формула й зайнята комірка відомі наперед, legacy-мапінг — від сервера', async () => {
    createCellBindings.mockRejectedValueOnce(legacyMap('M3')).mockResolvedValueOnce(dryRunOk);
    mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    const result = await screen.findByTestId('binding-check-result');

    // Перший пробний запит — без M2 (формула) і M5 (зайнято): 10 колонок; другий — ще без M3.
    expect(createCellBindings).toHaveBeenCalledTimes(2);
    expect(createCellBindings.mock.calls[0]![0].columnDefIds).toHaveLength(10);
    expect(createCellBindings.mock.calls[0]![0].dryRun).toBe(true);
    expect(createCellBindings.mock.calls[1]![0].columnDefIds).not.toContain(103);
    expect(createCellBindings.mock.calls[1]![0].columnDefIds).toHaveLength(9);

    const conflictOf = (month: number) =>
      within(result).getAllByRole('row').find((r) => r.getAttribute('data-month') === String(month))!.getAttribute('data-conflict');
    expect(conflictOf(2)).toBe('err.ECR-INT-0409.bindingTargetIsFormula');
    expect(conflictOf(3)).toBe('err.ECR-INT-0409.bindingTargetHasLegacyMap');
    expect(conflictOf(5)).toBe('err.ECR-INT-0409.bindingCellTaken');
    expect(conflictOf(1)).toBe('');
    // Текст відмови — каталогом сервера з параметрами (код колонки).
    expect(within(result).getByText(/bindingTargetHasLegacyMap/).textContent).toContain('M3');
  });

  it('підтвердження: один POST рядка M1..M12 без відмовлених місяців, dryRun=false', async () => {
    createCellBindings
      .mockResolvedValueOnce(dryRunOk)
      .mockResolvedValueOnce({ ...dryRunOk, dryRun: false, bindings: Array.from({ length: 10 }, () => ({})) });
    const { onClose } = mount();

    fireEvent.click(await screen.findByTestId('binding-check'));
    await screen.findByTestId('binding-check-result');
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
