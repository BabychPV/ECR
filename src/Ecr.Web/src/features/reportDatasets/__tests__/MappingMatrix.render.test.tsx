import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { addSource, newSource, setMap, specFromTable, updateSource, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { MappingMatrix } from '../MappingMatrix';

/**
 * Швидкість вводу в редакторі набору. Знайдено людиною на стенді: у наборі з двох сотень колонок кожне натискання
 * клавіші в будь-якому полі перемальовувало всі рядки матриці. Тут рахується, скільки разів матриця малює напис
 * клітинки (`mapText` кличе лише рядок): незачеплений рядок не має малюватися знову.
 */
const drawn = vi.hoisted(() => ({ count: 0 }));

vi.mock('@/features/reportDatasets/draftModel', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/reportDatasets/draftModel')>();
  return {
    ...actual,
    mapText: (...args: Parameters<typeof actual.mapText>) => {
      drawn.count += 1;
      return actual.mapText(...args);
    },
  };
});

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));

afterEach(cleanup);

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    { name: 'Source', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false },
    { name: 'Volume', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false },
    { name: 'Note', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false },
  ],
};

function start(): DatasetSpec {
  const ref = { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' as const };
  return addSource(specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema), newSource({ ...ref, tableCode: 'Intake2' }));
}

const noop = (): void => undefined;

function Harness(): JSX.Element {
  const [spec, setSpec] = useState(start);
  return (
    <TestProviders>
      <button type="button" onClick={() => setSpec((current) => ({ ...current, consumer: `${current.consumer ?? ''}x` }))}>
        type-in-general
      </button>
      <button
        type="button"
        onClick={() => setSpec((current) => setMap(current, [{ column: 'Volume', source: 2 }], { kind: 'Column', column: 'Volume' }))}
      >
        map-one-cell
      </button>
      <button type="button" onClick={() => setSpec((current) => updateSource(current, 2, { label: `${current.sources[1]?.label ?? ''}y` }))}>
        type-in-label
      </button>
      <MappingMatrix
        spec={spec}
        selected={null}
        readOnly={false}
        onSelect={noop}
        onAddColumn={noop}
        onUpdateColumn={noop}
        onRemoveColumn={noop}
        onMoveColumn={noop}
      />
    </TestProviders>
  );
}

describe('MappingMatrix: що перемальовується', () => {
  it('поле поза матрицею і поле коду нової колонки не малюють рядки знову', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    // Три колонки, зіставлені в джерелі 1: по одному напису на рядок.
    expect(drawn.count).toBe(3);

    drawn.count = 0;
    await user.click(screen.getByRole('button', { name: 'type-in-general' }));
    await user.type(screen.getByRole('textbox', { name: 'New column code' }), 'Extra');
    expect(drawn.count).toBe(0);
  });

  it('зміна однієї клітинки малює лише її рядок, зміна підпису джерела — усі', async () => {
    const user = userEvent.setup();
    drawn.count = 0;
    render(<Harness />);
    drawn.count = 0;

    await user.click(screen.getByRole('button', { name: 'map-one-cell' }));
    // Рядок Volume: клітинка джерела 1 і щойно задана клітинка джерела 2.
    expect(drawn.count).toBe(2);
    expect(screen.getByRole('button', { name: /^Volume, source 2\. Land\.Intake2: Volume$/ })).toBeTruthy();

    drawn.count = 0;
    await user.click(screen.getByRole('button', { name: 'type-in-label' }));
    // Підпис джерела входить у назву кожної клітинки для читача екрана — тут рядки малюються знову, і це правильно.
    expect(drawn.count).toBe(4);
  });
});
