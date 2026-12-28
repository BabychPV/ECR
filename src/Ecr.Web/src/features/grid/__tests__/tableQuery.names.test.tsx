import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import type { QueryContext, QueryFilter } from '../tableQuery';

/** The rule of the grid (fx-head-preview-raw-codes) in the filter: a name, a soft «…» while it is on its way, or «Name not available» - never an identifier. */
const column = (code: string, dataType: string): ColumnDto =>
  ({ code, header: code, dataType, id: 1, ordinal: 1, scale: null, defaultValue: null, displayFormat: null, lookupRegistryDefId: dataType === 'Lookup' ? 7 : null, unitId: null, unitSymbol: null }) as unknown as ColumnDto;
const table = {
  columns: [column('REGION', 'Lookup'), column('UNIT', 'Unit'), column('NOTE', 'String')],
  rows: [{ rowKey: 'r1', rowKind: 'Dynamic', label: null, ordinal: 0, isOrphaned: false, rowVersion: 'v', cells: { REGION: 7525, UNIT: 41, NOTE: '7525' } }],
  periodKey: 202601, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {},
} as unknown as TableSliceDto;
type Distinct = NonNullable<Parameters<typeof TableQueryBar>[0]['loadDistinct']>;
const bar = (filters: readonly QueryFilter[], context: QueryContext, loadDistinct?: Distinct): void => {
  render(
    <MantineProvider>
      <TableQueryBar slice={table} query={{ filters, sort: [] }} onChange={vi.fn()} shown={1} total={1} staleCount={0} onRefresh={vi.fn()} onEscape={vi.fn()} context={context} {...(loadDistinct === undefined ? {} : { loadDistinct })} />
    </MantineProvider>,
  );
};
const chip = (code: string): string => document.querySelector(`[data-tq-chip="${code}"]`)?.textContent ?? '';
const list = async (code: string): Promise<string[]> => {
  fireEvent.click(document.querySelector(`[data-tq-chip="${code}"] button`) as HTMLElement);
  await waitFor(() => expect(screen.queryAllByRole('checkbox').length).toBeGreaterThan(0));

  return Array.from(document.querySelectorAll('[data-tq-editor] .mantine-Checkbox-label')).map((label) => label.textContent ?? '');
};
const chosen = (col: string, ...vs: string[]): QueryFilter => ({ col, op: 'in', vs });
afterEach(cleanup);

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('names in the filter', () => {
  it.each([['REGION', '7525'], ['UNIT', '41']])('%s without a name: said in words on the mark and in the list, never %s', async (code, id) => {
    bar([chosen(code, id)], {});
    expect(chip(code)).toContain('grid.nameUnknown');
    expect(chip(code)).not.toContain(id);
    expect(await list(code)).toEqual([expect.stringContaining('grid.nameUnknown')]);
  });

  it('a name is shown, one on its way is «…»', async () => {
    bar([chosen('REGION', '7525', '7526')], { labelOf: (_column, value) => (value === '7525' ? 'Atyrau' : '…') });
    expect(chip('REGION')).toContain('Atyrau, …');
    expect((await list('REGION')).join()).not.toMatch(/752/);
  });

  it('the list of the server: its name; a value it cannot name is said in words, also when the page still waits for it', async () => {
    const served: Distinct = () =>
      Promise.resolve({ cap: 200, totalDistinct: 2, truncated: false, values: [{ value: '7525', label: 'Atyrau', count: 3 }, { value: '7526', label: null, count: 1 }] });
    bar([chosen('REGION', '7525')], { labelOf: () => '…' }, served);
    const shown = await waitFor(async () => { const texts = await list('REGION'); expect(texts).toHaveLength(2); return texts; });
    expect(shown[0]).toContain('Atyrau');
    expect(shown[1]).toContain('grid.nameUnknown');
  });

  it('the value of a text column is its own name', () => {
    bar([{ col: 'NOTE', op: 'equals', v: '7525' }], {});
    expect(chip('NOTE')).toContain('7525');
  });
});
