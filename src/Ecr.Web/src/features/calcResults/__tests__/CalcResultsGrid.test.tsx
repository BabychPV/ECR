import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { CalcResultsGrid, RowHeight, versionLabel, type ResultLabels } from '../CalcResultsGrid';
import { resolvePage, type GridItem } from '../model';
import { yearRowsFixture, yearSummaryFixture } from './fixture';

const labels: ResultLabels = {
  equipment: (row) => row.outputCode,
  output: (row) => row.outputCode,
  outputText: (row) => row.outputCode,
  unit: () => 't',
  month: (month) => `M${String(month)}`,
  period: (month) => `M${String(month)} 2026`,
};

// ✎ docvalue-missing-message (3): version "V3" does not become "vV3". Mutation: return `v${version}` — goes red.
describe('versionLabel', () => {
  it('додає «v» лише версії без префікса; «V3»/«v3» — одна літера', () => {
    expect(versionLabel('2.0')).toBe('v2.0');
    expect(versionLabel('V3')).toBe('V3');
    expect(versionLabel('v3')).toBe('V3');
  });
});

/** Total row width in columns (taking colSpan into account). */
function width(row: HTMLTableRowElement): number {
  return Array.from(row.cells).reduce((sum, cell) => sum + cell.colSpan, 0);
}

const summary = yearSummaryFixture();
const table = summary.tables[0]!;
const row = resolvePage(table, yearRowsFixture('10'))[0]!;

function show(items: GridItem[], onMore = vi.fn(), loading: ReadonlySet<string> = new Set()): HTMLElement {
  render(
    <CalcResultsGrid
      months={summary.months}
      year={summary.year}
      items={items}
      collapsed={new Set()}
      open={new Set([table.key])}
      loading={loading}
      labels={labels}
      pickedMonth={null}
      onToggle={() => undefined}
      onToggleTable={() => undefined}
      onMore={onMore}
      onMonth={() => undefined}
      onValue={() => undefined}
    />,
  );
  return screen.getByTestId('calc-results-grid');
}

describe('CalcResultsGrid', () => {
  it('розпірки віртуалізації займають усі колонки рядка (вихід, одиниця, 12 місяців, сума)', () => {
    // Enough rows so that after scrolling both the top and the bottom spacer exist.
    const items: GridItem[] = [
      { kind: 'sheet', key: 's', table },
      ...Array.from({ length: 300 }, (_, i): GridItem => ({ kind: 'output', key: `o${String(i)}`, row })),
    ];
    const grid = show(items);
    fireEvent.scroll(grid, { target: { scrollTop: 100 * RowHeight } });

    const tableElement = grid.querySelector('table')!;
    const header = tableElement.tHead!.rows[0]!;
    expect(width(header)).toBe(15);

    const body = Array.from(tableElement.tBodies[0]!.rows);
    const spacers = body.filter((r) => r.getAttribute('aria-hidden') === 'true');
    expect(spacers).toHaveLength(2);
    for (const r of body) expect(width(r)).toBe(width(header));
  });

  it('aria-rowcount і aria-rowindex — по всіх рядках переліку, включно зі смугами й рядком «ще»', () => {
    const items: GridItem[] = [
      { kind: 'sheet', key: 's', table },
      { kind: 'table', key: table.key, table },
      { kind: 'output', key: row.id, row },
      { kind: 'more', key: 'm', table, loaded: 1, total: 3 },
    ];
    const grid = show(items);
    const tableElement = grid.querySelector('table')!;
    expect(tableElement.getAttribute('aria-rowcount')).toBe('5');
    expect(Array.from(tableElement.tBodies[0]!.rows).map((r) => r.getAttribute('aria-rowindex'))).toEqual(['2', '3', '4', '5']);
  });

  it('рядок «ще» у видимій області просить наступну сторінку; поки сторінка читається — лише стан', () => {
    const items: GridItem[] = [
      { kind: 'table', key: table.key, table },
      { kind: 'more', key: 'm', table, loaded: 200, total: 450 },
    ];
    const onMore = vi.fn();
    show(items, onMore);
    expect(onMore).toHaveBeenCalledWith(table.key, 200);
  });

  // fx-common-column-added-mid-year. MUTATION: treat the state `l` as `a` - red.
  it('names the months approved before the column was added in their cells and next to the total', () => {
    const late = { ...row, states: 'vvlnnnnnnnnl' };
    const grid = show([{ kind: 'output', key: late.id, row: late }]);

    const marked = Array.from(grid.querySelectorAll('[data-cr-late]')).map((cell) => cell.getAttribute('data-cr-late'));
    expect(marked).toEqual(['3', '12']);
    const total = grid.querySelector('[data-cr-total-without]');
    expect(total?.getAttribute('data-cr-total-without')).toBe('3,12');
    expect(total?.textContent).toContain('2/12');
  });

  it('says nothing next to the total when every month has the column', () => {
    const grid = show([{ kind: 'output', key: row.id, row }]);
    expect(grid.querySelector('[data-cr-total-without]')).toBeNull();
    expect(grid.querySelector('[data-cr-late]')).toBeNull();
  });

  it('поки сторінка читається, рядок «ще» не просить її вдруге', () => {
    const onMore = vi.fn();
    const grid = show([{ kind: 'more', key: 'm', table, loaded: 0, total: 3 }], onMore, new Set([table.key]));
    expect(onMore).not.toHaveBeenCalled();
    expect(grid.querySelector('[role="status"]')).not.toBeNull();
  });
});
