import { beforeAll, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import { GridStatusBar } from '../GridStatusBar';
import { applyQuery, type QueryContext, type QueryFilter, type TableQuery } from '../tableQuery';

/**
 * fx-table-filter-freeze-counts (owner 22.12: «either take the number away or count it right»): the number next to a value and «N of M
 * rows» against a plain reference count - a loop over the rows with the conditions written by hand, no engine.
 */
const Types: Readonly<Record<string, string>> = {
  REGION: 'Lookup', PERMIT: 'Lookup', UNIT: 'Unit', ACTIVE: 'Bool', QTY: 'Decimal', PIECES: 'Int', NAME: 'String', DAY: 'Date', SUM: 'Formula', CALC: 'Calculated',
};
const columns = Object.entries(Types).map(([code, dataType], i) => ({
  code, dataType, defaultValue: null, displayFormat: null, header: code, id: i, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
  lookupRegistryDefId: null, ordinal: i, unitId: null, unitSymbol: null, scale: null,
})) as unknown as ColumnDto[];

type Shape = 'flat' | 'groups' | 'nested groups';
function slice(count: number, shape: Shape): TableSliceDto {
  const rows = Array.from({ length: count }, (_, i) => {
    const kind = shape === 'flat' ? 'Dynamic' : i % 25 === 0 ? 'Group' : i % 25 === 24 ? 'Balance' : i % 25 === 23 ? 'Note' : 'Item';
    const data = kind === 'Dynamic' || kind === 'Item';
    const cells = data
      ? {
          REGION: String(1 + (i % 3)), PERMIT: i % 11 === 0 ? null : String(1 + ((i * 7) % 12)), UNIT: String(1 + (i % 4)), ACTIVE: i % 5 !== 0,
          QTY: String(i % 100), PIECES: String(i % 9), NAME: `pump ${String(i % 8)}`, DAY: `2026-0${String(1 + (i % 9))}-05`, SUM: String(i % 50), CALC: String(i % 40),
        }
      : { REGION: '1', PERMIT: '1', QTY: '5' }; // structure rows have values too, and must not be counted

    return {
      rowKey: `r${String(i)}`, rowKind: kind, label: null, ordinal: i, isOrphaned: false, rowVersion: 'v', cells,
      ...(shape === 'nested groups' ? { parentRowKey: kind === 'Group' ? (i % 100 === 0 ? null : `r${String(i - (i % 100))}`) : `r${String(i - (i % 25))}` } : {}),
    };
  }) as unknown as RowDto[];

  return { columns, rows, periodKey: 202601, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {} } as unknown as TableSliceDto;
}

type Cells = Record<string, unknown>;
const isData = (row: RowDto): boolean => row.rowKind === 'Dynamic' || row.rowKind === 'Item';
/** The conditions of the test, written by hand. */
const Plain: Readonly<Record<string, { filter: QueryFilter; test: (cells: Cells) => boolean }>> = {
  REGION: { filter: { col: 'REGION', op: 'in', vs: ['2'] }, test: (c) => c['REGION'] === '2' },
  PERMIT: { filter: { col: 'PERMIT', op: 'in', vs: ['5', '8', '4', ''] }, test: (c) => ['5', '8', '4'].includes(String(c['PERMIT'])) || c['PERMIT'] === null },
  UNIT: { filter: { col: 'UNIT', op: 'in', vs: ['1', '2'] }, test: (c) => c['UNIT'] === '1' || c['UNIT'] === '2' },
  ACTIVE: { filter: { col: 'ACTIVE', op: 'in', vs: ['true'] }, test: (c) => c['ACTIVE'] === true },
  QTY: { filter: { col: 'QTY', op: 'ge', v: '40' }, test: (c) => Number(c['QTY']) >= 40 },
  PIECES: { filter: { col: 'PIECES', op: 'le', v: '6' }, test: (c) => Number(c['PIECES']) <= 6 },
  NAME: { filter: { col: 'NAME', op: 'contains', v: 'pump 1' }, test: (c) => c['NAME'] === 'pump 1' },
  DAY: { filter: { col: 'DAY', op: 'between', v: '2026-02-01', v2: '2026-06-30' }, test: (c) => String(c['DAY']) >= '2026-02-01' && String(c['DAY']) <= '2026-06-30' },
  SUM: { filter: { col: 'SUM', op: 'lt', v: '30' }, test: (c) => Number(c['SUM']) < 30 },
  CALC: { filter: { col: 'CALC', op: 'gt', v: '3' }, test: (c) => Number(c['CALC']) > 3 },
};
const query = (codes: readonly string[]): TableQuery => ({ filters: codes.map((code) => Plain[code]!.filter), sort: [] });

/** Reference: how many rows each value of `code` would show with the conditions of all the other columns. */
function reference(rows: readonly RowDto[], code: string, active: readonly string[]): Map<string, number> {
  const counts = new Map<string, number>();
  for (const row of rows.filter(isData)) {
    const cells = row.cells as Cells;
    const raw = cells[code];
    const value = raw === null || raw === undefined ? '' : String(raw);
    const shown = active.filter((other) => other !== code).every((other) => Plain[other]!.test(cells));
    counts.set(value, (counts.get(value) ?? 0) + (shown ? 1 : 0));
  }

  return counts;
}

function bar(table: TableSliceDto, active: TableQuery, more: QueryContext = {}): void {
  // The numbers are told apart by the names of the values: here a value is its own name (without one the list says «Name not available»).
  const context: QueryContext = { labelOf: (_column, value) => value, ...more };
  const result = applyQuery(table, active, context);
  render(
    <MantineProvider>
      <TableQueryBar slice={table} query={active} onChange={vi.fn()} shown={result.matched} total={result.total} staleCount={0} onRefresh={vi.fn()} onEscape={vi.fn()} context={context} />
    </MantineProvider>,
  );
}

async function numbersOf(code: string): Promise<[string, number, boolean][]> {
  // A column with a condition is opened by its mark: «+ Filter» doesn't offer it again (fx-filter-list-hides-filtered-columns).
  const mark = document.querySelector(`[data-tq-chip="${code}"] button`);
  if (mark !== null) fireEvent.click(mark);
  else {
    fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    fireEvent.click(await waitFor(() => { const el = document.querySelector(`[data-tq-column="${code}"]`); expect(el).not.toBeNull(); return el as HTMLElement; }));
  }
  await waitFor(() => expect(screen.queryAllByRole('checkbox').length).toBeGreaterThan(0));

  return Array.from(document.querySelectorAll('[data-tq-editor] .mantine-Checkbox-root')).map((root) => {
    const [, value = '', count = ''] = /^(.*) \((\d+)\)$/.exec(root.textContent ?? '') ?? [];

    return [value === '⟦grid.query.emptyValue⟧' ? '' : value, Number(count), root.classList.contains('ecr-tq-zero') && root.querySelector('[data-tq-zero]') !== null];
  });
}

const cases: readonly (readonly [string, readonly string[]])[] = [
  ['PERMIT', []],
  ['PERMIT', ['REGION']],
  ['REGION', ['REGION', 'PERMIT']], // its own condition is left out
  ['PERMIT', ['REGION', 'QTY']],
  ['PERMIT', ['REGION', 'PERMIT', 'QTY']],
  ['UNIT', ['REGION', 'NAME', 'DAY']],
  ['ACTIVE', ['PIECES', 'SUM', 'CALC']],
];

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('numbers next to the values of a list filter', () => {
  for (const shape of ['flat', 'groups', 'nested groups'] as const) {
    for (const count of [600, 2600]) { // at once and in slices
      it.each(cases)(`${shape}, ${String(count)} rows: %s with the conditions %j — as in the reference count`, async (code, active) => {
        const table = slice(count, shape);
        bar(table, query(active));
        const numbers = await numbersOf(code);

        expect(new Map(numbers.map(([value, n]) => [value, n]))).toEqual(reference(table.rows, code, active));
        // Values that would show nothing: last, grey, still there.
        expect(numbers.map(([, n]) => n)).toEqual(numbers.map(([, n]) => n).sort((a, b) => b - a));
        for (const [value, n, grey] of numbers) expect(grey, value).toBe(n === 0);
      });
    }
  }

  it('an unsaved edit counts with its new value', async () => {
    const table = slice(600, 'flat');
    const pending = new Map([['r1:PERMIT', { value: '99' }]]);
    bar(table, query([]), { pending });
    expect((await numbersOf('PERMIT')).find(([value]) => value === '99')?.[1]).toBe(1);
  });
});

describe('a list with more than 200 values', () => {
  // 1,000 permits: the frequent ones first, the rare one last; it exists in one row only.
  const table = ((): TableSliceDto => {
    const base = slice(3000, 'flat');

    return { ...base, rows: base.rows.map((row, i) => ({ ...row, cells: { ...row.cells, PERMIT: i === 2999 ? '777777' : String(1000 + (i % 999)) } })) };
  })();
  const texts = (): string[] => Array.from(document.querySelectorAll('[data-tq-editor] .mantine-Checkbox-label')).map((label) => label.textContent ?? '');
  const note = (): string => document.querySelector('[data-tq-values-shown]')?.textContent ?? '';
  const type = (value: string): void => { fireEvent.change(document.querySelector('[data-tq-value-search]') as HTMLInputElement, { target: { value } }); };

  it('says «200 of N», and the search goes over all N; a chosen value stays in sight', async () => {
    bar(table, query([]));
    await numbersOf('PERMIT');
    expect(texts()).toHaveLength(200);
    expect(note()).toBe('⟦grid.query.valuesShown (shown=200, total=1000)⟧');
    expect(texts()).not.toContain('777777 (1)');

    type('7777');
    expect(texts()).toEqual(['777777 (1)']);
    expect(note()).toBe('⟦grid.query.valuesFound (total=1)⟧');
    fireEvent.click(screen.getByRole('checkbox', { name: '777777 (1)' }));

    type('no such');
    expect(note()).toBe('⟦grid.query.noValues⟧');
    expect(texts()).toEqual(['777777 (1)']); // chosen: it can still be taken off
    type('');
    expect(texts()[0]).toBe('777777 (1)');
    expect(texts()).toHaveLength(201);
  });

  it('a short list has neither the note nor the search', async () => {
    bar(slice(600, 'flat'), query([]));
    await numbersOf('PERMIT');
    expect(document.querySelector('[data-tq-value-search]')).toBeNull();
    expect(note()).toBe('');
  });
});

describe('«N of M rows» and the status bar count rows of data', () => {
  for (const shape of ['flat', 'groups', 'nested groups'] as const) {
    it.each([[['REGION', 'PERMIT']], [['REGION', 'PERMIT', 'QTY']]])(`${shape}: conditions %j`, (active) => {
      const table = slice(1000, shape);
      const data = table.rows.filter(isData);
      const shown = data.filter((row) => active.every((code) => Plain[code]!.test(row.cells as Cells))).length;
      bar(table, query(active));
      const key = shape === 'flat' ? 'grid.query.count' : 'grid.query.countData';
      expect(document.querySelector('[data-tq-count]')?.textContent).toBe(`⟦${key} (shown=${String(shown)}, total=${String(data.length)})⟧`);

      const order = applyQuery(table, query(active)).order;
      const byKey = new Map(table.rows.map((row) => [row.rowKey, row]));
      const view = { ...table, rows: order.map((key2) => byKey.get(key2)!) };
      render(
        <MantineProvider>
          <GridStatusBar unitName={String} tableInstanceId={1} periodKey={202601} slice={view} columns={[]} rows={[]} />
        </MantineProvider>,
      );
      const status = screen.getByTestId('grid-status-size').textContent ?? '';
      expect(status).toContain(`rows=${String(shown)},`);
      const structure = view.rows.length - shown;
      expect(status.includes('grid.query.structureRows')).toBe(structure > 0);
      if (structure > 0) expect(status).toContain(`count=${String(structure)}`);
    });
  }
});

/** The table for the owner: three filters one after another, the screen against the reference. */
it('three filters one after another: the printed table', async () => {
  const table = slice(6430, 'flat');
  const lines: string[] = [];
  const steps = ['REGION', 'PERMIT', 'QTY'];
  for (let n = 1; n <= steps.length; n += 1) {
    const active = steps.slice(0, n);
    const shown = table.rows.filter((row) => active.every((code) => Plain[code]!.test(row.cells as Cells))).length;
    const result = applyQuery(table, query(active));
    lines.push(`| ${active.join(' + ')} | ${String(result.matched)} of ${String(result.total)} | ${String(shown)} of ${String(table.rows.length)} |`);
    expect([result.matched, result.total]).toEqual([shown, table.rows.length]);
  }
  bar(table, query(steps));
  const own = await numbersOf('PERMIT');
  const expected = reference(table.rows, 'PERMIT', steps);
  for (const [value, n] of own) lines.push(`| value ${value === '' ? '(empty)' : value} of PERMIT | ${String(n)} | ${String(expected.get(value))} |`);
  process.stdout.write(`[counts]\n${lines.join('\n')}\n`);
  expect(new Map(own.map(([value, n]) => [value, n]))).toEqual(expected);
});
