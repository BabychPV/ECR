import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import {
  addColumn,
  addSource,
  mapOf,
  moveColumn,
  newSource,
  removeColumn,
  setMap,
  specFromTable,
  updateColumn,
  type CellRef,
  type DatasetSourceSchema,
  type DatasetSpec,
} from '../draftModel';
import { MappingCellEditor } from '../MappingCellEditor';
import { MappingMatrix } from '../MappingMatrix';

/**
 * Матриця відповідностей і редактор клітинки. Тексти — справжні, із сіду `RDS-report-datasets-ui.sql`: ключ, якого
 * в сіді немає, показався б як `⟦ключ⟧` і тест не знайшов би напису.
 */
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
    {
      name: 'Source',
      kind: 'Text',
      typeName: 'nvarchar',
      isService: false,
      isCompanion: false,
    },
    {
      name: 'Volume',
      kind: 'Number',
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    },
  ],
};

function start(): DatasetSpec {
  const ref = {
    templateCode: 'Land',
    sheetCode: 'Water',
    tableCode: 'Intake',
    shape: 'Wide' as const,
  };
  return addSource(
    specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema),
    newSource({ ...ref, tableCode: 'Intake2' }),
  );
}

function Harness({ readOnly = false }: { readonly readOnly?: boolean }): JSX.Element {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false } } }));
  const [spec, setSpec] = useState(start);
  const [selected, setSelected] = useState<CellRef | null>(null);
  const column = selected === null ? undefined : spec.columns.find((item) => item.code === selected.column);
  const source = selected === null ? undefined : spec.sources[selected.source - 1];

  return (
    <TestProviders>
      <MappingMatrix
        spec={spec}
        selected={selected}
        readOnly={readOnly}
        onSelect={setSelected}
        onAddColumn={(next) => setSpec((current) => addColumn(current, next))}
        onUpdateColumn={(code, patch) => setSpec((current) => updateColumn(current, code, patch))}
        onRemoveColumn={(code) => setSpec((current) => removeColumn(current, code))}
        onMoveColumn={(code, toIndex) => setSpec((current) => moveColumn(current, code, toIndex))}
      />
      {selected !== null && column !== undefined && source !== undefined && (
        <QueryClientProvider client={client}>
          <MappingCellEditor
            column={column}
            source={source}
            map={mapOf(spec, selected)}
            sourceColumns={schema.columns}
            readOnly={readOnly}
            onChange={(map) => setSpec((current) => setMap(current, [selected], map))}
          />
        </QueryClientProvider>
      )}
      <output data-testid="spec">{JSON.stringify(spec)}</output>
    </TestProviders>
  );
}

function specNow(): DatasetSpec {
  return JSON.parse(screen.getByTestId('spec').textContent ?? '') as DatasetSpec;
}

describe('MappingMatrix', () => {
  it('показує відповідності першого джерела і позначає незаповнені клітинки другого', () => {
    render(<Harness />);

    expect(
      screen.getByRole('button', {
        name: 'Volume, source 1. Land.Intake: Volume',
      }),
    ).toBeTruthy();
    expect(
      screen.getByRole('button', {
        name: 'Volume, source 2. Land.Intake2: Not set',
      }),
    ).toBeTruthy();
    expect(document.querySelectorAll('[data-unmapped]')).toHaveLength(2);
  });

  it('клік виділяє клітинку, а редактор ставить їй сталу', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    const cell = screen.getByRole('button', {
      name: 'Volume, source 2. Land.Intake2: Not set',
    });
    await user.click(cell);
    expect(cell.getAttribute('aria-pressed')).toBe('true');

    await user.click(screen.getByRole('textbox', { name: 'Value comes from' }));
    await user.click(await screen.findByRole('option', { name: 'Constant' }));
    await user.type(screen.getByRole('textbox', { name: 'Value' }), '0');

    expect(specNow().sources[1]?.map).toEqual({
      Volume: { kind: 'Constant', value: '0' },
    });
    expect(
      screen.getByRole('button', {
        name: 'Volume, source 2. Land.Intake2: = 0',
      }),
    ).toBeTruthy();
  });

  it('додає колонку з коректним кодом і не дає додати зайнятий', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    const code = screen.getByRole('textbox', { name: 'New column code' });
    const add = screen.getByRole('button', { name: 'Add column' });

    await user.type(code, 'volume');
    expect(add.hasAttribute('disabled')).toBe(true);
    expect(screen.getByText('The dataset already has this column.')).toBeTruthy();

    await user.clear(code);
    await user.type(code, 'Note{Enter}');
    expect(specNow().columns.map((column) => column.code)).toEqual(['Source', 'Volume', 'Note']);
  });

  it('переставляє і прибирає колонку кнопками рядка', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    await user.click(screen.getByRole('button', { name: 'Move Volume up' }));
    expect(specNow().columns.map((column) => column.code)).toEqual(['Volume', 'Source']);

    await user.click(screen.getByRole('button', { name: 'Remove column Source' }));
    const spec = specNow();
    expect(spec.columns.map((column) => column.code)).toEqual(['Volume']);
    expect(Object.keys(spec.sources[0]?.map ?? {})).toEqual(['Volume']);
  });

  it('у режимі перегляду немає дій з колонками', () => {
    render(<Harness readOnly />);

    expect(screen.queryByRole('button', { name: 'Add column' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Remove column Source' })).toBeNull();
  });
});
