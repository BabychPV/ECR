import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import { FrozenColumnsSelect } from '../FrozenColumnsSelect';
import type { TableQuery } from '../tableQuery';
import { columnTitles, titleText } from '../columnTitle';

/**
 * A tester's finding: in the table of a year «+ Filter» offered «Plan, Fact, Plan, Fact…» of all months, with nothing to tell one from another.
 * The group (or the month) stands beside the name wherever a column is chosen or named.
 */
type Column = readonly [code: string, header: string, group?: number];
const table = (groups: TableSliceDto['headerGroups'], columns: readonly Column[]): TableSliceDto =>
  ({
    columns: columns.map(([code, header, headerGroupId], i) => ({ code, header, headerGroupId: headerGroupId ?? null, dataType: 'Decimal', id: i, ordinal: i })) as unknown as ColumnDto[],
    headerGroups: groups,
    rows: [{ rowKey: 'r1', rowKind: 'Dynamic', label: null, ordinal: 0, isOrphaned: false, rowVersion: 'v', cells: {} }],
    periodKey: 202601, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {},
  }) as unknown as TableSliceDto;
const group = (id: number, label: string, parentId: number | null = null) => ({ id, code: `G${String(id)}`, label, ordinal: id, parentId });

/** Months over plan and fact; and another template: two levels, a group of one column with its own name, a column without a group. */
const Production = table([group(1, 'January'), group(2, 'February')], [['P1', 'Plan', 1], ['F1', 'Fact', 1], ['P2', 'Plan', 2], ['F2', 'Fact', 2]]);
const Water = table([group(1, 'Intake'), group(2, 'River', 1), group(3, 'Lake', 1), group(4, 'Loss')], [['OBJ', 'Object'], ['VR', 'Volume', 2], ['VL', 'Volume', 3], ['LOSS', 'Loss', 4]]);
/** No groups at all: the months are known from the template. */
const Flat = table([], [['A1', 'Amount'], ['A2', 'Amount'], ['NOTE', 'Note'], ['X1', 'Extra'], ['X2', 'Extra']]);

afterEach(cleanup);

function bar(slice: TableSliceDto, query: TableQuery = { filters: [], sort: [] }, months?: ReadonlyMap<string, { readonly monthNumber: number }>): void {
  const nothing = (): void => undefined;
  render(
    <MantineProvider>
      <TableQueryBar slice={slice} query={query} onChange={nothing} shown={1} total={1} staleCount={0} onRefresh={nothing} onEscape={nothing} context={{}} months={months} />
    </MantineProvider>,
  );
}
async function offered(): Promise<(string | null)[]> {
  fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
  await screen.findByLabelText('⟦grid.query.searchColumn⟧');

  return shown();
}
const shown = (): (string | null)[] => Array.from(document.querySelectorAll('[data-tq-column]')).map((one) => one.textContent);

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('columns of one name', () => {
  it('a year table: the month stands beside the name in «+ Filter», and is found by it', async () => {
    bar(Production);
    expect(await offered()).toEqual(['Plan · January', 'Fact · January', 'Plan · February', 'Fact · February']);

    fireEvent.change(screen.getByLabelText('⟦grid.query.searchColumn⟧'), { target: { value: 'febr' } });
    expect(shown()).toEqual(['Plan · February', 'Fact · February']);

    fireEvent.change(screen.getByLabelText('⟦grid.query.searchColumn⟧'), { target: { value: 'january fact' } });
    expect(shown()).toEqual(['Fact · January']);
  });

  it('groups of two levels; a group that only repeats the name is not said twice', async () => {
    bar(Water);
    expect(await offered()).toEqual(['Object', 'Volume · Intake / River', 'Volume · Intake / Lake', 'Loss']);
  });

  it('no groups: the month of the column, and the code where nothing else tells the columns apart', async () => {
    bar(Flat, undefined, new Map([['A1', { monthNumber: 1 }], ['A2', { monthNumber: 2 }], ['NOTE', { monthNumber: 3 }]]));
    expect(await offered()).toEqual(['Amount · January', 'Amount · February', 'Note', 'Extra · X1', 'Extra · X2']);
  });

  it('the marks of a filter and of a sort say which of them it is', () => {
    bar(Production, { filters: [{ col: 'P2', op: 'ge', v: '5' }], sort: [{ col: 'F1', dir: 'asc' }] });
    expect(document.querySelector('[data-tq-chip="P2"]')?.textContent).toContain('Plan · February');
    expect(document.querySelector('[data-tq-sort="F1"]')?.textContent).toContain('Fact · January');
  });

  it('the choice of frozen columns', () => {
    const titles = columnTitles(Production.columns, Production.headerGroups);
    render(
      <MantineProvider>
        <FrozenColumnsSelect columnNames={['Row', ...Production.columns.map((column) => titleText(titles.get(column.code)))]} override={undefined} onChange={() => undefined} />
      </MantineProvider>,
    );
    const names = screen.getAllByRole('option').map((one) => one.textContent);
    expect(names).toContain('⟦grid.frozenColumns.upTo (column=Plan · January)⟧');
    expect(new Set(names).size).toBe(names.length);
  });
});
