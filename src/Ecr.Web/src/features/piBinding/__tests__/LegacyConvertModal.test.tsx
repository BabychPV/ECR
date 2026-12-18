import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { ConvertLegacyMapsRequest, ConvertLegacyMapsResult, LegacyMapConversionRow } from '../bindingApi';

const convertLegacyMaps = vi.fn<(request: ConvertLegacyMapsRequest) => Promise<ConvertLegacyMapsResult>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  convertLegacyMaps: (request: ConvertLegacyMapsRequest) => convertLegacyMaps(request),
}));

import { LegacyConvertModal } from '../LegacyConvertModal';

function row(id: number, ok: boolean, extra: Partial<LegacyMapConversionRow> = {}): LegacyMapConversionRow {
  return {
    fieldMapId: id,
    sourceEntityId: 7,
    sourceField: `Flare_0${String(id)}`,
    fieldMapIsActive: true,
    tableDefId: 40,
    tableCode: 'EMISSIONS',
    columnDefId: 100 + id,
    columnCode: `M${String(id)}`,
    monthNumber: id,
    rowKey: 'FLARE_01',
    aggregation: ok ? 'Sum' : null,
    isStep: false,
    ok,
    errorCode: ok ? null : 'ECR-INT-0422',
    messageKey: ok ? null : 'err.ECR-INT-0422.legacyAggregationUnsupported',
    params: ok ? null : { transform: 'Scale10' },
    manualCells: ok ? id : 0,
    bindingId: null,
    ...extra,
  } as LegacyMapConversionRow;
}

const dry: ConvertLegacyMapsResult = {
  dryRun: true,
  convertible: 2,
  converted: 0,
  manualCellsKept: 3,
  rows: [row(1, true), row(2, true), row(3, false)],
};

describe('LegacyConvertModal (D-603 крок 10)', () => {
  beforeEach(() => {
    convertLegacyMaps.mockReset();
  });

  it('пробний запуск: рядок на мапінг, відмова з текстом, застосування лише вибраних', async () => {
    convertLegacyMaps.mockImplementation(async (request) =>
      request.dryRun ? dry : { ...dry, dryRun: false, converted: 1, manualCellsKept: 2 },
    );
    const onClose = vi.fn();
    renderWithQuery(<LegacyConvertModal scope={{ sourceEntityId: 7 }} opened onClose={onClose} />);

    const table = await screen.findByTestId('legacy-convert-rows');
    expect(convertLegacyMaps).toHaveBeenCalledWith({
      sourceEntityId: 7,
      tableDefId: null,
      templateVersionId: null,
      fieldMapIds: null,
      dryRun: true,
    });
    expect(within(table).getAllByRole('checkbox')).toHaveLength(2);
    const refused = table.querySelector('[data-field-map="3"]');
    expect(refused?.getAttribute('data-ok')).toBe('false');

    // Зняти позначку з першого — переводиться лише другий.
    fireEvent.click(within(table).getAllByRole('checkbox')[0]!);
    fireEvent.click(screen.getByTestId('legacy-convert-apply'));

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(convertLegacyMaps).toHaveBeenLastCalledWith({
      sourceEntityId: 7,
      tableDefId: null,
      templateVersionId: null,
      fieldMapIds: [2],
      dryRun: false,
    });
  });

  it('нема мапінгів — порожній стан, дія недоступна', async () => {
    convertLegacyMaps.mockResolvedValue({ dryRun: true, convertible: 0, converted: 0, manualCellsKept: 0, rows: [] });
    renderWithQuery(<LegacyConvertModal scope={{ tableDefId: 40 }} opened onClose={() => undefined} />);

    expect(await screen.findByTestId('legacy-convert-empty')).toBeTruthy();
    expect(screen.getByTestId<HTMLButtonElement>('legacy-convert-apply').disabled).toBe(true);
  });

  it('перемикач меж: уся версія шаблону — новий пробний запуск', async () => {
    convertLegacyMaps.mockResolvedValue(dry);
    renderWithQuery(
      <LegacyConvertModal
        scope={{ tableDefId: 40 }}
        wider={{ templateVersionId: 5 }}
        opened
        onClose={() => undefined}
      />,
    );
    await screen.findByTestId('legacy-convert-rows');

    fireEvent.click(within(screen.getByTestId('legacy-convert-scope')).getAllByRole('radio')[1]!);

    await waitFor(() =>
      expect(convertLegacyMaps).toHaveBeenLastCalledWith(expect.objectContaining({ templateVersionId: 5, dryRun: true })),
    );
  });
});
