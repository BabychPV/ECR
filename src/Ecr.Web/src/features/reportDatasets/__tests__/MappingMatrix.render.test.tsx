import { useState, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { addSource, newSource, setMap, specFromTable, updateSource, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { MappingMatrix } from '../MappingMatrix';

/**
 * Input speed in the dataset editor. Found by a person on the stand: in a dataset of two hundred columns every key
 * press in any field redrew all matrix rows. Here we count how many times the matrix draws a cell
 * label (`mapText` is called only by a row): an untouched row must not be redrawn.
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

beforeEach(() => {
  drawn.count = 0;
});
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
    // Three columns mapped in source 1: one label per row.
    expect(drawn.count).toBe(3);

    drawn.count = 0;
    await user.click(screen.getByRole('button', { name: 'type-in-general' }));
    await user.type(screen.getByRole('textbox', { name: 'New column code' }), 'Extra');
    expect(drawn.count).toBe(0);
  });

  it('зміна однієї клітинки малює лише її рядок, зміна підпису джерела — усі', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    drawn.count = 0;

    await user.click(screen.getByRole('button', { name: 'map-one-cell' }));
    // The Volume row: the source 1 cell and the just-set source 2 cell.
    expect(drawn.count).toBe(2);
    expect(screen.getByRole('button', { name: /^Volume, source 2\. Land\.Intake2: Volume$/ })).toBeTruthy();

    drawn.count = 0;
    await user.click(screen.getByRole('button', { name: 'type-in-label' }));
    // The source label is part of the name of each cell for the screen reader — rows are redrawn here, and that is correct.
    expect(drawn.count).toBe(4);
  });
});
