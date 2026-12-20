import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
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
import { liveCells } from '../matrixSelection';

/**
 * The mapping matrix and the cell editor. The texts are real, from the seed `RDS-report-datasets-ui.sql`: a key that
 * is not in the seed would show as `⟦key⟧` and the test would not find the label.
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
  const [selection, setSelection] = useState<readonly CellRef[]>([]);
  const column = selected === null ? undefined : spec.columns.find((item) => item.code === selected.column);
  const source = selected === null ? undefined : spec.sources[selected.source - 1];

  return (
    <TestProviders>
      <MappingMatrix
        spec={spec}
        selected={selected}
        readOnly={readOnly}
        onSelect={setSelected}
        selection={selection}
        onSelectionChange={setSelection}
        onMapsChange={(changes) => setSpec((current) => changes.reduce((next, item) => setMap(next, [item.cell], item.map), current))}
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
            onChange={(map) =>
              setSpec((current) => {
                const targets = liveCells(current, selection);
                return setMap(current, targets.length > 0 ? targets : [selected], map);
              })
            }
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

  it('Shift + клік виділяє прямокутник, і редактор пише в усі його клітинки', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    await user.click(screen.getByRole('button', { name: 'Source, source 2. Land.Intake2: Not set' }));
    await user.keyboard('{Shift>}');
    await user.click(screen.getByRole('button', { name: 'Volume, source 2. Land.Intake2: Not set' }));
    await user.keyboard('{/Shift}');

    expect(document.querySelectorAll('[aria-pressed="true"]')).toHaveLength(2);
    expect(document.querySelector('[data-matrix-status]')?.textContent).toBe('Cells selected: 2. The cell editor writes to all of them.');

    await user.click(screen.getByRole('textbox', { name: 'Value comes from' }));
    await user.click(await screen.findByRole('option', { name: 'Constant' }));
    await user.type(screen.getByRole('textbox', { name: 'Value' }), '0');

    expect(specNow().sources[1]?.map).toEqual({
      Source: { kind: 'Constant', value: '0' },
      Volume: { kind: 'Constant', value: '0' },
    });
  });

  it('стовпець першого джерела копіюється в друге через буфер', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    const from = screen.getByRole('button', { name: 'Source, source 1. Land.Intake: Source' });
    await user.click(from);
    await user.keyboard('{Shift>}{ArrowDown}{/Shift}');
    expect(document.querySelectorAll('[aria-pressed="true"]')).toHaveLength(2);

    // ⚠ `user.copy()` without selected text sends no event at all, so the buffer is our own, the event is direct.
    const buffer = new Map<string, string>();
    const clipboardData = {
      setData: (type: string, value: string) => buffer.set(type, value),
      getData: (type: string) => buffer.get(type) ?? '',
    };
    fireEvent.copy(document.activeElement ?? document.body, { clipboardData });
    expect(buffer.get('text/plain')).toBe('Source\nVolume');

    const target = screen.getByRole('button', { name: 'Source, source 2. Land.Intake2: Not set' });
    await user.click(target);
    fireEvent.paste(target, { clipboardData });

    expect(specNow().sources[1]?.map).toEqual({
      Source: { kind: 'Column', column: 'Source' },
      Volume: { kind: 'Column', column: 'Volume' },
    });
  });

  it('вставка join1.X у джерело без join1 нічого не мапить і показує коротке повідомлення', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    const target = screen.getByRole('button', { name: 'Source, source 2. Land.Intake2: Not set' });
    await user.click(target);
    const clipboardData = { getData: () => 'join1.Code' };
    fireEvent.paste(target, { clipboardData });

    expect(specNow().sources[1]?.map ?? {}).toEqual({});
    expect(document.querySelector('[data-matrix-paste-skipped]')?.textContent).toBe(
      'Skipped 1 pasted cell(s): they refer to a join (for example join1) that this source does not have.',
    );
  });

  it('Delete очищує виділені клітинки, а стрілка веде до сусідньої', async () => {
    const user = userEvent.setup();
    render(<Harness />);

    await user.click(screen.getByRole('button', { name: 'Source, source 1. Land.Intake: Source' }));
    await user.keyboard('{ArrowDown}');
    const volume = screen.getByRole('button', { name: 'Volume, source 1. Land.Intake: Volume' });
    expect(document.activeElement).toBe(volume);
    expect(volume.getAttribute('aria-pressed')).toBe('true');

    await user.keyboard('{Delete}');
    expect(Object.keys(specNow().sources[0]?.map ?? {})).toEqual(['Source']);
  });

  it('у режимі перегляду вставка й очищення нічого не змінюють', async () => {
    const user = userEvent.setup();
    render(<Harness readOnly />);

    await user.click(screen.getByRole('button', { name: 'Source, source 1. Land.Intake: Source' }));
    const before = JSON.stringify(specNow());
    await user.keyboard('{Delete}');
    await user.paste('= 1');
    expect(JSON.stringify(specNow())).toBe(before);
    expect(document.querySelector('[data-matrix-drag]')).toBeNull();
  });
});
