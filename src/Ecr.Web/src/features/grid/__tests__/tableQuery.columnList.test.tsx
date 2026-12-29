import { useState, type JSX } from 'react';
import { beforeAll, describe, expect, it } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import type { QueryFilter, TableQuery } from '../tableQuery';

/**
 * fx-filter-list-hides-filtered-columns (owner 23.12, on the stand: «Region is one of Mangistau» was set, and «+ Filter» offered Region again):
 * a column with a condition is not offered a second time; its condition is changed on its mark; without the condition the column is back.
 */
const table = (columns: Readonly<Record<string, string>>): TableSliceDto =>
  ({
    columns: Object.entries(columns).map(([header, dataType], i) => ({
      code: header.toUpperCase().replace(/\s/g, '_'), header, dataType, id: i, ordinal: i, scale: null, defaultValue: null, displayFormat: null, lookupRegistryDefId: null, unitId: null, unitSymbol: null,
    })) as unknown as ColumnDto[],
    rows: [{ rowKey: 'r1', rowKind: 'Dynamic', label: null, ordinal: 0, isOrphaned: false, rowVersion: 'v', cells: { REGION: '1', NAME: 'a', AMOUNT: '5' } }],
    periodKey: 202601, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {},
  }) as unknown as TableSliceDto;

/** The table of the owner's picture, and another one: a number, a text and a date. */
const Sources = table({ Region: 'Lookup', 'Region code': 'String', Permit: 'Lookup', Amount: 'Decimal' });
const Pumps = table({ Name: 'String', Amount: 'Decimal', Day: 'Date' });
const region: QueryFilter = { col: 'REGION', op: 'in', vs: ['1'] };
const name: QueryFilter = { col: 'NAME', op: 'contains', v: 'a' };
const amount = (op: 'ge' | 'le', v: string): QueryFilter => ({ col: 'AMOUNT', op, v });

function Bar({ slice, start }: { readonly slice: TableSliceDto; readonly start: TableQuery }): JSX.Element {
  const [query, setQuery] = useState(start);
  const nothing = (): void => undefined;

  return (
    <MantineProvider>
      <TableQueryBar slice={slice} query={query} onChange={setQuery} shown={1} total={1} staleCount={0} onRefresh={nothing} onEscape={nothing} context={{}} />
    </MantineProvider>
  );
}

const opened = (): Promise<HTMLElement> => screen.findByLabelText('⟦grid.query.searchColumn⟧');
async function openList(slice: TableSliceDto, filters: readonly QueryFilter[], sort: TableQuery['sort'] = []): Promise<void> {
  render(<Bar slice={slice} start={{ filters, sort }} />);
  fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
  await opened();
}
const offered = (): string[] => Array.from(document.querySelectorAll('[data-tq-column]')).map((one) => one.textContent ?? '');
const searchFor = (text: string): void => { fireEvent.change(screen.getByLabelText('⟦grid.query.searchColumn⟧'), { target: { value: text } }); };
const said = (): string | null => document.querySelector('[data-tq-taken]')?.textContent ?? null;

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('«+ Filter» offers only the columns without a condition', () => {
  it('Region is filtered: it is not offered; the condition removed on its mark - it is offered again', async () => {
    await openList(Sources, [region]);
    expect(offered()).toEqual(['Region code', 'Permit', 'Amount']);
    expect(said()).toBeNull();

    fireEvent.click(document.querySelector('[data-tq-chip="REGION"] button:last-of-type') as HTMLElement);
    if (document.querySelector('[data-tq-column]') === null) fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    await opened();
    expect(offered()).toEqual(['Region', 'Region code', 'Permit', 'Amount']);
  });

  it('a wide table: fifty columns are offered and the line says of how many; a narrow search has no line', async () => {
    await openList(table(Object.fromEntries(Array.from({ length: 53 }, (_, n) => [`Gas ${String(n + 1)}`, 'Decimal']))), []);
    expect(offered()).toHaveLength(50);
    expect(document.querySelector('[data-list-part]')?.textContent).toContain('common.listPart (shown=50, total=53)');

    searchFor('gas 53');
    expect(offered()).toEqual(['Gas 53']);
    expect(document.querySelector('[data-list-part]')).toBeNull();
  });

  it('another table: a text and a number column, several conditions; a sort alone hides nothing', async () => {
    await openList(Pumps, [name, amount('ge', '1')], [{ col: 'DAY', dir: 'asc' }]);
    expect(offered()).toEqual(['Day']);
  });

  it('two conditions on one column (a saved view): both marks work, the column is offered only after the last one is gone', async () => {
    await openList(Pumps, [amount('ge', '1'), amount('le', '9')]);
    expect(document.querySelectorAll('[data-tq-chip="AMOUNT"]')).toHaveLength(2);
    expect(offered()).toEqual(['Name', 'Day']);

    fireEvent.click(document.querySelectorAll('[data-tq-chip="AMOUNT"] button:first-of-type')[1] as HTMLElement);
    await waitFor(() => expect((document.querySelector('input[data-tq-value], [data-tq-value] input') as HTMLInputElement | null)?.value).toBe('9'));
  });

  it('a search for a filtered column says that it is filtered already; for an unknown one - that there is none', async () => {
    await openList(Sources, [region]);
    searchFor('region');
    expect(offered()).toEqual(['Region code']);
    expect(said()).toBe('⟦grid.query.alreadyFiltered (columns=Region)⟧');

    searchFor('zzz');
    expect(said()).toBeNull();
    expect(screen.getByText('⟦grid.query.noColumns⟧')).toBeTruthy();
  });

  it('only the filtered column matches: the hint stands instead of «no column»', async () => {
    await openList(Pumps, [name]);
    searchFor('nam');
    expect(offered()).toEqual([]);
    expect(said()).toBe('⟦grid.query.alreadyFiltered (columns=Name)⟧');
    expect(screen.queryByText('⟦grid.query.noColumns⟧')).toBeNull();
  });

  it('every column has a condition: a clear text, the search field has the focus', async () => {
    await openList(Pumps, [name, amount('ge', '1'), { col: 'DAY', op: 'notEmpty' }]);
    expect(offered()).toEqual([]);
    expect(said()).toBe('⟦grid.query.allFiltered⟧');
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText('⟦grid.query.searchColumn⟧')));
  });
});

/**
 * The bar of a long table knows only its loaded rows; the server filters all of them. Nothing the values are filled with may take away an
 * operator the column needs, and what was applied stays what it was.
 */
describe('the operators of a formula column', () => {
  const formula = (values: readonly (string | null)[]): TableSliceDto => {
    const base = table({ Total: 'Formula' });
    const row = base.rows[0];

    return {
      ...base,
      rows: values.map((value, i) => ({ ...row, rowKey: value === null ? '' : `r${String(i)}`, cells: value === null ? {} : { TOTAL: value } })),
    } as unknown as TableSliceDto;
  };
  const operators = (): string[] => Array.from(document.querySelectorAll('[data-tq-operator] option')).map((one) => (one as HTMLOptionElement).value);
  const NumberOps = ['eq', 'ne', 'lt', 'le', 'gt', 'ge', 'between'];
  const TextOps = ['contains', 'equals', 'startsWith'];
  async function choose(slice: TableSliceDto): Promise<void> {
    await openList(slice, []);
    fireEvent.click(document.querySelector('[data-tq-column="TOTAL"]') as HTMLElement);
    await waitFor(() => expect(operators().length).toBeGreaterThan(0));
  }

  it('the first rows are not loaded or empty: the kind comes from the ones that have a value', async () => {
    await choose(formula([...Array.from({ length: 60 }, () => null), '12.5', '7']));
    expect(operators()).toEqual([...NumberOps, 'empty', 'notEmpty']);
  });

  it('no value is known yet: the operators of numbers and of texts are offered', async () => {
    await choose(formula([null, '', null]));
    expect(operators()).toEqual([...NumberOps, ...TextOps, 'empty', 'notEmpty']);
  });

  it('a condition on numbers is changed after a text has appeared among the values: its operator is still in the list', async () => {
    render(<Bar slice={formula(['5', 'n/a'])} start={{ filters: [{ col: 'TOTAL', op: 'gt', v: '3' }], sort: [] }} />);
    fireEvent.click(document.querySelector('[data-tq-chip="TOTAL"] button') as HTMLElement);
    await waitFor(() => expect(operators()).toContain('gt'));
    expect((document.querySelector('[data-tq-operator]') as HTMLSelectElement).value).toBe('gt');
  });
});
