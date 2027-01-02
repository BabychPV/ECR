import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { catalogText } from '@/test/__tests__/a11yFixtures';
import { contractColumnsText, contractSelectText } from '../contractText';
import { DatasetContractDialog } from '../DatasetContractDialog';
import { specFromTable, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';

/** Dataset contract: view name, columns, query template and copying. Texts — from the seed. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => catalogText(key, params),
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

  it('F399: rows of a permit have no project and no month, so the query asks for the state of the permit', () => {
    const table = published();
    const permit = { ...table.sources[0]!, shape: 'Permit' as const };

    const alone = contractSelectText('ds_WaterIntake', { ...table, sources: [permit] });
    expect(alone).toContain('    [_PermitStatus],\n    [Source]');
    expect(alone).toContain("WHERE [_PermitStatus] = N'Active'");
    expect(alone).not.toContain('_ProjectCode');

    // F448: an entry of a registry has no state of a permit either.
    const registry = contractSelectText('ds_WaterIntake', { ...table, sources: [{ ...permit, shape: 'Registry' as const }] });
    expect(registry).toBe('SELECT\n    [Source],\n    [Volume]\nFROM rpt.[ds_WaterIntake];');
    expect(contractSelectText('ds_WaterIntake', { ...table, sources: [{ ...permit, shape: 'PermitTable' as const }] })).toBe(alone);

    const both = contractSelectText('ds_WaterIntake', { ...table, sources: [...table.sources, permit] });
    expect(both).toContain('[_PermitStatus]');
    expect(both).toContain('WHERE [_ProjectCode] = @ProjectCode');
  });

  it('колонки текстом — код і тип через табуляцію', () => {
    expect(contractColumnsText(published())).toBe('Source\tText\nVolume\tNumber');
  });
});

describe('DatasetContractDialog', () => {
  it.each([true, false])('F399: explains the state of a permit only where a source starts from one (%s)', (permit) => {
    const spec = published();
    const shown = permit ? { ...spec, sources: [{ ...spec.sources[0]!, shape: 'Permit' as const }] } : spec;
    render(
      <TestProviders>
        <DatasetContractDialog opened viewName="ds_WaterIntake" revision={1} spec={shown} onClose={() => undefined} />
      </TestProviders>,
    );

    expect(screen.queryAllByText(catalogText('reportDatasets.contract.permitStatus'))).toHaveLength(permit ? 1 : 0);
  });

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
