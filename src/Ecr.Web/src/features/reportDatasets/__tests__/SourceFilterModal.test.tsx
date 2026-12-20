import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { specFromTable, updateSource, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { SourceFilterModal } from '../SourceFilterModal';

/** Source row filter: conditions by columns and template versions. Texts — from the seed. */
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

function base(): DatasetSpec {
  return specFromTable('WaterIntake', { en: 'Water intake' }, null, { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' }, schema);
}

function Harness({ initial, columns = true }: { readonly initial: DatasetSpec; readonly columns?: boolean }): JSX.Element {
  const [spec, setSpec] = useState(initial);
  return (
    <TestProviders>
      <SourceFilterModal
        opened
        spec={spec}
        ordinal={1}
        sourceColumns={columns ? schema.columns : undefined}
        readOnly={false}
        onClose={() => undefined}
        onChange={setSpec}
      />
      <output data-testid="spec">{JSON.stringify(spec)}</output>
    </TestProviders>
  );
}

function sourceNow(): DatasetSpec['sources'][number] | undefined {
  return (JSON.parse(screen.getByTestId('spec').textContent ?? '') as DatasetSpec).sources[0];
}

afterEach(cleanup);

describe('SourceFilterModal', () => {
  it('додає умову «дорівнює» з колонкою і значенням', async () => {
    const user = userEvent.setup();
    render(<Harness initial={base()} columns={false} />);

    expect(screen.getByText('No conditions: all rows are taken.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Add condition' }));
    await user.type(screen.getByRole('textbox', { name: 'Column of condition 1' }), 'Source');
    await user.type(screen.getByRole('textbox', { name: 'Value of condition 1' }), 'River');

    expect(sourceNow()?.rowFilter).toEqual([{ column: 'Source', op: 'eq', values: ['River'] }]);
  });

  it('«не порожньо» прибирає значення, а видалення останньої умови лишає відбір порожнім', async () => {
    const user = userEvent.setup();
    const initial = updateSource(base(), 1, { rowFilter: [{ column: 'Source', op: 'in', values: ['River', 'Lake'] }] });
    render(<Harness initial={initial} />);

    await user.click(screen.getByRole('textbox', { name: 'Comparison of condition 1' }));
    await user.click(await screen.findByRole('option', { name: 'Is not empty' }));
    expect(sourceNow()?.rowFilter).toEqual([{ column: 'Source', op: 'notEmpty' }]);

    await user.click(screen.getByRole('button', { name: 'Remove condition 1' }));
    expect(sourceNow()?.rowFilter).toBeNull();
  });

  it('позначає колонку, якої в джерелі немає, і записує версії шаблону', async () => {
    const user = userEvent.setup();
    const initial = updateSource(base(), 1, { rowFilter: [{ column: 'Gone', op: 'notEmpty' }] });
    render(<Harness initial={initial} />);

    expect(screen.getByText('The source has no such column.')).toBeTruthy();

    await user.type(screen.getByRole('textbox', { name: 'Template versions' }), '3{Enter}');
    expect(sourceNow()?.templateVersions).toEqual(['3']);
  });
});
