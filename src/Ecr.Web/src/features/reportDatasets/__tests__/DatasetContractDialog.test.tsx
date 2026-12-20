import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { contractColumnsText, contractSelectText } from '../contractText';
import { DatasetContractDialog } from '../DatasetContractDialog';
import { specFromTable, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';

/** Dataset contract: view name, columns, query template and copying. Texts — from the seed. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    { name: 'Source', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false },
    { name: 'Volume', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false },
  ],
};

function published(): DatasetSpec {
  return specFromTable('WaterIntake', { en: 'Water intake' }, null, { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' }, schema);
}

afterEach(cleanup);

describe('contractText', () => {
  it('заготовка: службові колонки, колонки набору по порядку, фільтри за службовими', () => {
    expect(contractSelectText('ds_WaterIntake', published())).toBe(
      [
        'SELECT',
        '    [_ProjectCode],',
        '    [_PeriodKey],',
        '    [_Status],',
        '    [_SourceOrdinal],',
        '    [Source],',
        '    [Volume]',
        'FROM rpt.[ds_WaterIntake]',
        'WHERE [_ProjectCode] = @ProjectCode',
        '  AND [_PeriodKey] BETWEEN @PeriodFrom AND @PeriodTo -- yyyymm, e.g. 202601',
        '  AND [_IsArchived] = 0;',
      ].join('\n'),
    );
  });

  it('колонки текстом — код і тип через табуляцію', () => {
    expect(contractColumnsText(published())).toBe('Source\tText\nVolume\tNumber');
  });
});

describe('DatasetContractDialog', () => {
  it('показує вʼюху, колонки й копіює заготовку', async () => {
    const user = userEvent.setup();
    const writeText = vi.spyOn(navigator.clipboard, 'writeText').mockResolvedValue();
    render(
      <TestProviders>
        <DatasetContractDialog opened viewName="ds_WaterIntake" revision={3} spec={published()} onClose={() => undefined} />
      </TestProviders>,
    );

    expect(await screen.findByText('Contract of revision 3')).toBeTruthy();
    expect(screen.getByText('rpt.ds_WaterIntake')).toBeTruthy();
    expect(screen.getByText('Columns: 2')).toBeTruthy();
    expect(screen.getByRole('rowheader', { name: 'Volume' })).toBeTruthy();

    await user.click(screen.getByRole('button', { name: 'Copy query' }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(contractSelectText('ds_WaterIntake', published())));
  });
});
