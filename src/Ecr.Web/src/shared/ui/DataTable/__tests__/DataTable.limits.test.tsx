import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, screen } from '@testing-library/react';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { renderWithMantine } from '@/test/render';

/**
 * Three `DataTable` limits that screens worked around with their own code:
 *
 *   1. a number was formatted in ANY column, even without `num` — the identifier
 *      `1234` became `1,234`;
 *   2. `num` glued alignment to rounding to three decimals — the multiplier
 *      `0.4535923700` became `0.454`, and there was nothing to opt out with;
 *   3. the initial order had to be presorted in the screen, and the header kept
 *      silent about it (`aria-sort="none"` on a sorted column).
 *
 * ⛔ Every assertion below has a mutation in `DataTable.tsx` on which it fails;
 * the mutations are named alongside. Screen mutations (`render: (x) => x.id` instead of
 * `String(x.id)`) do not fit here: the `render` result goes to the screen bypassing the
 * set's formatting, so such edits do not touch the path being verified.
 */

interface Row {
  readonly key: string;
  readonly id: number;
  readonly group: string;
  readonly factor: string;
  readonly count: number;
}

function row(key: string, id: number, group: string, factor: string, count = 0): Row {
  return { key, id, group, factor, count };
}

function renderedOrder(): string[] {
  return Array.from(document.querySelectorAll('tbody tr')).map(
    (tr) => tr.getAttribute('data-row-key') ?? '',
  );
}

function headerOf(label: string): HTMLElement {
  const th = screen.getByRole('button', { name: label }).closest('th');

  expect(th, `колонки «${label}» немає в шапці`).not.toBeNull();
  return th as HTMLElement;
}

afterEach(cleanup);

describe('Межа 1: число форматується лише у величини (`num`)', () => {
  it('ідентифікатор 1234 у колонці без `num` показується як 1234, не 1,234', () => {
    /*
     * ⚠ Exactly four digits: at `7` the digit group separator does not appear, and
     * the assertion would be green even without the fix.
     *
     * ⛔ Mutation proof: in `Cell` return an unconditional
     * `if (typeof raw === 'number') return <>{formatNumber(raw)}</>;` — the cell
     * will show `1,234`, and both lines below fail.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={[{ key: 'id', label: 'Id' }]}
        rows={[row('a', 1234, 'G', '1')]}
        rowKey={(r) => r.key}
      />,
    );

    expect(screen.getByText('1234')).toBeDefined();
    expect(screen.queryByText('1,234')).toBeNull();
  });

  it('дзеркало: лічильник, що сказав `num`, роздільники розрядів зберігає', () => {
    /*
     * ⛔ Mutation proof: replace `magnitude ? formatNumber(raw) : String(raw)`
     * with just `String(raw)` — `1,234` disappears, and the line fails (together with
     * the «mirror (G)» in `DataTable.decimal.test.tsx`). That is, the fix did not
     * «remove number formatting», but tied it to `num`.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={[{ key: 'count', label: 'Count', num: true }]}
        rows={[row('a', 1, 'G', '1', 1234)]}
        rowKey={(r) => r.key}
      />,
    );

    expect(screen.getByText('1,234')).toBeDefined();
  });
});

describe('Межа 2: `exact` — числова колонка без округлення', () => {
  /**
   * ⛔ 20 significant digits — `double` is guaranteed to corrupt them. Measured (Node 24):
   *     String(Number('1234.5678901234567891'))  // '1234.567890123457'
   *     new Intl.NumberFormat('en').format(Number(...))  // '1,234.568'
   * That is, any path via `number` or via `Intl` would give different text.
   */
  const Twenty = '1234.5678901234567891';

  /** Unit multiplier with the column scale: `Number(...)` gives `0.45359237`. */
  const Factor = '0.4535923700';

  const columns: readonly DataTableColumn<Row>[] = [
    { key: 'factor', label: 'Factor', num: true, exact: true },
  ];

  it('рядок сервера показується повністю, включно з масштабом колонки', () => {
    /*
     * ⛔ Mutation proof: in `Cell` remove the branch
     * `if (magnitude && column.exact === true)` — the cell goes through
     * `formatDecimal(raw, undefined, CellFractionCeiling)` and shows `0.454` and
     * `1,234.568`; both `getByText` calls fail.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={columns}
        rows={[row('a', 1, 'G', Factor), row('b', 2, 'G', Twenty)]}
        rowKey={(r) => r.key}
      />,
    );

    expect(screen.getByText(Factor)).toBeDefined();
    expect(screen.getByText(Twenty)).toBeDefined();

    // And proof that the input is non-trivial: via `number` both values change.
    expect(String(Number(Twenty))).toBe('1234.567890123457');
    expect(String(Number(Factor))).toBe('0.45359237');
  });

  it('`exact` зберігає від `num` вирівнювання праворуч і моноширинність', () => {
    renderWithMantine(
      <DataTable<Row>
        columns={columns}
        rows={[row('a', 1, 'G', Factor)]}
        rowKey={(r) => r.key}
      />,
    );

    const td = screen.getByText(Factor).closest('td');

    expect(td?.style.textAlign || td?.getAttribute('align')).toBe('right');
  });

  it('дзеркало: звичайна `num`-колонка округлює, як і раніше (дефолт не змінено)', () => {
    /*
     * ⛔ Mutation proof: make the `exact` branch unconditional for `num`
     * (`if (magnitude)` instead of `if (magnitude && column.exact === true)`) —
     * `0.454` disappears, and the line fails. The default of three decimals is an open decision
     * of the human, and `exact` must be an opt-out of ONE column, not of all.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={[{ key: 'factor', label: 'Factor', num: true }]}
        rows={[row('a', 1, 'G', Factor), row('b', 2, 'G', Twenty)]}
        rowKey={(r) => r.key}
      />,
    );

    expect(screen.getByText('0.454')).toBeDefined();
    expect(screen.getByText('1,234.568')).toBeDefined();
    expect(screen.queryByText(Factor)).toBeNull();
  });
});

describe('Межа 3: `defaultSort` — порядок і `aria-sort` на старті', () => {
  /**
   * ⚠ The server order does NOT match any expected one: otherwise «sorted»
   * and «as it arrived» would look the same.
   */
  const rows: readonly Row[] = [
    row('b2', 1, 'B', '2'),
    row('a9', 2, 'A', '9'),
    row('b1', 3, 'B', '10'),
    row('a1', 4, 'A', '0.5'),
  ];

  const columns: readonly DataTableColumn<Row>[] = [
    { key: 'group', label: 'Group' },
    { key: 'factor', label: 'Factor', num: true },
  ];

  it('таблиця відкривається відсортованою, і шапка про це каже', () => {
    /*
     * ⛔ Mutation proof: `useState<SortState | null>(null)` instead of
     * `useState(defaultSort ?? null)` — the order stays the server one
     * (`b2, a9, b1, a1`), `aria-sort` is `none`; both assertions fail.
     *
     * ⚠ The numeric order `0.5, 2, 9, 10` does not match the text one
     * (`0.5, 10, 2, 9`): `defaultSort` goes through the same comparator as a click.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={columns}
        rows={rows}
        rowKey={(r) => r.key}
        defaultSort={{ key: 'factor', direction: 'asc' }}
      />,
    );

    expect(renderedOrder()).toEqual(['a1', 'b2', 'a9', 'b1']);
    expect(headerOf('Factor').getAttribute('aria-sort')).toBe('ascending');
    expect(headerOf('Group').getAttribute('aria-sort')).toBe('none');
  });

  it('спадання на старті — теж правда в шапці', () => {
    renderWithMantine(
      <DataTable<Row>
        columns={columns}
        rows={rows}
        rowKey={(r) => r.key}
        defaultSort={{ key: 'factor', direction: 'desc' }}
      />,
    );

    expect(renderedOrder()).toEqual(['b1', 'a9', 'b2', 'a1']);
    expect(headerOf('Factor').getAttribute('aria-sort')).toBe('descending');
  });

  it('клац продовжує цикл ВІД початкового стану; третій — порядок сервера', () => {
    renderWithMantine(
      <DataTable<Row>
        columns={columns}
        rows={rows}
        rowKey={(r) => r.key}
        defaultSort={{ key: 'factor', direction: 'asc' }}
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: 'Factor' }));
    expect(headerOf('Factor').getAttribute('aria-sort')).toBe('descending');
    expect(renderedOrder()).toEqual(['b1', 'a9', 'b2', 'a1']);

    fireEvent.click(screen.getByRole('button', { name: 'Factor' }));
    expect(headerOf('Factor').getAttribute('aria-sort')).toBe('none');
    expect(renderedOrder()).toEqual(['b2', 'a9', 'b1', 'a1']);
  });

  it('кортеж у `sortValue`: група, усередині неї — друге поле', () => {
    /*
     * ⛔ Mutation proof: in the tuple branch of `compareKeys` limit the loop to the first
     * element (`index < 1` instead of `index < Math.max(…)`) — inside a group
     * the server order stays (`a9` before `a1`, `b2` before `b1`), and the line
     * fails. Together with it `UnitsPage.kitTable` «rows go by
     * dimension, within it — by code» fails.
     */
    renderWithMantine(
      <DataTable<Row>
        columns={[
          { key: 'group', label: 'Group', sortValue: (r) => [r.group, r.key] },
          { key: 'factor', label: 'Factor', num: true },
        ]}
        rows={rows}
        rowKey={(r) => r.key}
        defaultSort={{ key: 'group', direction: 'asc' }}
      />,
    );

    expect(renderedOrder()).toEqual(['a1', 'a9', 'b1', 'b2']);
    expect(headerOf('Group').getAttribute('aria-sort')).toBe('ascending');
  });
});

describe('Підсвітка рядка — токен теми (batch-2-a, дефект 5)', () => {
  it('рядок під курсором фарбується `--ecr-hover`, а не сірим Mantine `dark-5`', () => {
    /*
     * ⛔ Mutation proof: remove `highlightOnHoverColor` in `DataTable.tsx` — the variable
     * disappears, and in the dark theme the muted second row lies on #3b3b3b again (4.34:1).
     */
    renderWithMantine(
      <DataTable<Row>
        columns={[{ key: 'id', label: 'Id' }]}
        rows={[row('a', 1, 'g', '1')]}
        rowKey={(r) => r.key}
      />,
    );

    const table = document.querySelector('table');
    expect(table?.style.getPropertyValue('--table-highlight-on-hover-color')).toBe('var(--ecr-hover)');
  });
});
