import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { GridStatusBar } from '../GridStatusBar';
import { selectionStats } from '../selectionStats';
import { publishSelection } from '../selectionStore';
import { PlaceholderRow } from '../paging/pagedSource';
import { testTheme } from '@/test/render';

vi.mock('@/features/grid/selectionStats', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/grid/selectionStats')>();

  return { ...actual, selectionStats: vi.fn(actual.selectionStats) };
});

/** UI-23: the status bar under the grid. */

const slice = {
  tableInstanceId: 9,
  periodKey: 202610,
  columns: [
    { code: 'A', header: 'A', dataType: 'Decimal' },
    { code: 'B', header: 'B', dataType: 'Decimal' },
  ],
  rows: [{ rowKey: 'R1' }, { rowKey: 'R2' }],
} as unknown as TableSliceDto;

const rows = [
  { A: '1', B: '2' },
  { A: '3', B: '' },
];

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <GridStatusBar unitName={String} tableInstanceId={9} periodKey={202610} slice={slice} columns={[{ prop: 'A' }, { prop: 'B' }]} rows={rows} />
    </MantineProvider>,
  );
}

afterEach(() => {
  publishSelection(9, 202610, null);
});

describe('GridStatusBar', () => {
  it('без діапазону — розмір таблиці', () => {
    show();

    expect(screen.getByTestId('grid-status-size').textContent).toBe('⟦grid.status.size (rows=2, columns=2)⟧');
  });

  it('діапазон чисел — Average · Count · Sum; виділення іншого зрізу не чіпає', async () => {
    show();

    act(() => {
      publishSelection(9, 202611, { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 1 });
    });
    expect(screen.queryByTestId('grid-status-sum')).toBeNull();

    act(() => {
      publishSelection(9, 202610, { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 1 });
    });
    expect((await screen.findByTestId('grid-status-count')).textContent).toContain('3');
    expect(screen.getByTestId('grid-status-sum').textContent).toContain('6');
    expect(screen.getByTestId('grid-status-average').textContent).toContain('2');
  });

  /*
   * ⛔ C1-05: the selection sum was computed on EVERY render of the parent. A repaint with the same inputs
   * (selection, slice, columns, rows unchanged) must not recompute anything.
   */
  it('перемальовка батька з тими самими входами не перераховує підсумок виділення', async () => {
    const columns = [{ prop: 'A' }, { prop: 'B' }];
    // A new element on every call (like a parent repaint), the inputs are the same references.
    const tree = (): JSX.Element => (
      <MantineProvider theme={testTheme}>
        <GridStatusBar unitName={String} tableInstanceId={9} periodKey={202610} slice={slice} columns={columns} rows={rows} />
      </MantineProvider>
    );
    const view = render(tree());
    act(() => {
      publishSelection(9, 202610, { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 1 });
    });
    expect((await screen.findByTestId('grid-status-sum')).textContent).toContain('6');

    vi.mocked(selectionStats).mockClear();
    view.rerender(tree());
    view.rerender(tree());

    expect(vi.mocked(selectionStats)).not.toHaveBeenCalled();
  });
});

/** A long table: rows not loaded are placeholders; what the bar says must not be a number of the rows scrolled to. */
describe('GridStatusBar: a long table', () => {
  const long = { ...slice, rows: [...slice.rows, { rowKey: 'G', rowKind: 'Group' }, ...Array.from({ length: 97 }, () => PlaceholderRow)] } as unknown as TableSliceDto;
  const models = long.rows.map((_, index) => rows[index] ?? {});
  const totals = new Map([['A', { sum: '500', count: 100 }], ['B', { sum: '7', count: 100 }]]);
  const showLong = (note: string | null = null): void => {
    render(
      <MantineProvider theme={testTheme}>
        <GridStatusBar unitName={String} tableInstanceId={9} periodKey={202610} slice={long} columns={[{ prop: 'A' }, { prop: 'B' }]} rows={models} totals={totals} totalsNote={note} />
      </MantineProvider>,
    );
  };
  const select = (toRow: number, toColumn: number): void => {
    act(() => publishSelection(9, 202610, { fromRow: 0, toRow, fromColumn: 0, toColumn }));
  };

  it('whole columns: the numbers of all rows, not of the loaded ones', async () => {
    showLong();
    select(99, 0);
    expect((await screen.findByTestId('grid-status-sum')).textContent).toContain('500');
    expect(screen.getByTestId('grid-status-count').textContent).toContain('100');
    expect(screen.getByTestId('grid-status-average').textContent).toMatch(/\s5$/);
    expect(screen.queryByTestId('grid-status-partial')).toBeNull();
    select(99, 1);
    await waitFor(() => expect(screen.getByTestId('grid-status-count').textContent).toContain('200'));
    expect(screen.getByTestId('grid-status-sum').textContent).toContain('507');
  });

  it('whole columns while the numbers are not there: the reason, no number of the loaded rows', async () => {
    showLong('Totals are loading');
    select(99, 0);
    expect((await screen.findByTestId('grid-status-partial')).textContent).toBe('Totals are loading');
    expect(screen.queryByTestId('grid-status-sum')).toBeNull();
  });

  it('a part of the rows, some not loaded: the sum says that it is of the loaded rows only', async () => {
    showLong();
    select(50, 0);
    expect((await screen.findByTestId('grid-status-sum')).textContent).toContain('4');
    expect(screen.getByTestId('grid-status-partial').textContent).toBe('⟦grid.status.loadedOnly⟧');
  });

  it('the size counts every row and is not split by kinds that are not known yet', () => {
    showLong();
    expect(screen.getByTestId('grid-status-size').textContent).toBe('⟦grid.status.size (rows=100, columns=2)⟧');
  });
});
