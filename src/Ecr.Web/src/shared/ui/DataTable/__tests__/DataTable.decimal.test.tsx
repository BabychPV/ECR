import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, screen } from '@testing-library/react';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { renderWithMantine } from '@/test/render';

/**
 * Decimals in `DataTable` after `e470777a`: the server returns `decimal` as a STRING, because
 * `JSON.parse` irreversibly loses the 16th digit.
 *
 * ⛔ There are two consequences, and both are silent. The comparison `typeof a === 'number'` in
 * `compareKeys` no longer fires — the decimal column goes through
 * `Intl.Collator`, i.e. it sorts as TEXT (`'10' < '9'`). The display
 * `typeof raw === 'number'` in `Cell` likewise does not fire — the cell
 * keeps the raw `9007199254740993.5` without digit group separators.
 *
 * ⚠ The numbers here are chosen so that `double` is GUARANTEED to corrupt them: otherwise
 * the mutation «pass the row through `Number`» would stay green and prove
 * nothing (`String(Number('0.4535923700000001')) === '0.4535923700000001'`).
 */

/** List row: `amount` arrives as a string, `count` as a real number. */
interface Reading {
  readonly id: string;
  readonly code: string;
  readonly amount: string;
  readonly count: number;
}

/**
 * ⛔ `9007199254740993.5` is chosen deliberately: it is `2^53 + 1` with a half, i.e.
 * the first place where IEEE-754 no longer has a way to distinguish neighbouring values.
 * `Number('9007199254740993.5')` gives `9007199254740994` — and `String(...)` of
 * it returns `'9007199254740994'`, so neither display nor comparison via
 * `number` survives this input.
 */
const Exact = '9007199254740993.5';

/** What `double` turns `Exact` into before any formatting. */
const Lossy = '9,007,199,254,740,994';

/** What `Exact` must look like on screen (product locale — `en`). */
const Shown = '9,007,199,254,740,993.5';

const columns: readonly DataTableColumn<Reading>[] = [
  { key: 'code', label: 'Код' },
  { key: 'amount', label: 'Обсяг', num: true },
  { key: 'count', label: 'Кількість', num: true },
];

/**
 * ⚠ The order deliberately does NOT match any expected one: the array arrives «as
 * the server returned it», and any sorting must change it.
 *
 * ⚠ `'007'` in the text column is not decoration: it is a string that
 * `normalizeDecimal` would quite legitimately reduce to `'7'`. It is here so the numeric
 * behaviour does not spill onto a column it does not belong to.
 */
const rows: readonly Reading[] = [
  { id: 'a', code: '007', amount: '9', count: 7 },
  { id: 'b', code: '010', amount: '10', count: 12 },
  { id: 'c', code: '009', amount: '9.5000000000', count: 3 },
];

function renderedOrder(): string[] {
  return Array.from(document.querySelectorAll('tbody tr')).map(
    (row) => row.getAttribute('data-row-key') ?? '',
  );
}

function sortBy(label: string): void {
  fireEvent.click(screen.getByRole('button', { name: label }));
}

afterEach(cleanup);

describe('Середовище: Intl приймає рядок', () => {
  it('Intl.NumberFormat.format форматує десятковий РЯДОК, не лише number', () => {
    /*
     * ⛔ This is not a platform check «just in case», but the basis for
     * the type cast in `DataTable.tsx`: `tsconfig.json` is set to `lib:
     * ES2022`, where the `format(string)` overload does not exist yet, so the compiler does not know about
     * this capability and cannot confirm it. If ICU ever stops
     * accepting a string, exactly this line will fail — with the name of the cause, not ten
     * assertions about markup.
     */
    const intl = new Intl.NumberFormat('en');
    const format = intl.format as unknown as (value: string) => string;

    expect(format(Exact)).toBe(Shown);

    // And proof that the input is really non-trivial: via `number` the same value
    // loses both the fractional part and the last digit of the integer part.
    expect(intl.format(Number(Exact))).toBe(Lossy);
  });
});

describe('Показ: десяткове з рядка доходить до екрана без втрати знаків', () => {
  it('випадок А: числова колонка форматується локаллю, а не лишається сирою', () => {
    renderWithMantine(
      <DataTable<Reading>
        columns={columns}
        rows={[{ id: 'a', code: 'X', amount: Exact, count: 1 }]}
        rowKey={(row) => row.id}
      />,
    );

    /*
     * ⛔ Mutation proof #1: in `Cell` remove the `column.num === true` branch
     * together with `formatDecimal` — the cell will show the raw `9007199254740993.5`.
     * ⛔ Mutation proof #2: replace `formatDecimal(canonical)` with
     * `formatNumber(Number(canonical))` — it will show `9,007,199,254,740,994`.
     */
    expect(screen.getByText(Shown)).toBeDefined();
    expect(screen.queryByText(Exact)).toBeNull();
    expect(screen.queryByText(Lossy)).toBeNull();
  });

  it('хвіст нулів масштабу колонки не їде на екран', () => {
    renderWithMantine(
      <DataTable<Reading>
        columns={columns}
        rows={[{ id: 'a', code: 'X', amount: '5.0000000000', count: 1 }]}
        rowKey={(row) => row.id}
      />,
    );

    // `decimal(28,16)` carries the COLUMN's scale, not the value's: the same unit
    // arrives as `'5'` or `'5.0000000000'` depending on where it was
    // read from. On screen it is the same number.
    expect(screen.getByText('5')).toBeDefined();
    expect(screen.queryByText('5.0000000000')).toBeNull();
  });

  it('дзеркало (Г): текстова колонка числового поводження НЕ отримує', () => {
    renderWithMantine(
      <DataTable<Reading> columns={columns} rows={rows} rowKey={(row) => row.id} />,
    );

    /*
     * ⛔ Mutation proof: remove the `column.num === true` condition in `Cell` —
     * `'007'` turns into `7`, and this line fails. A code column is not numeric
     * just because its value looks like a number.
     */
    expect(screen.getByText('007')).toBeDefined();
    expect(screen.getByText('009')).toBeDefined();
  });

  it('дзеркало (Г): колонка справжніх `number` форматується як раніше', () => {
    renderWithMantine(
      <DataTable<Reading>
        columns={columns}
        rows={[{ id: 'a', code: 'X', amount: '1', count: 1234567 }]}
        rowKey={(row) => row.id}
      />,
    );

    // The `typeof raw === 'number'` branch stays first and unchanged.
    expect(screen.getByText('1,234,567')).toBeDefined();
  });
});

describe('Сортування: десяткова колонка — числом, а не текстом', () => {
  it('випадок Б: за спаданням `9` стоїть ПІСЛЯ `10`', () => {
    renderWithMantine(
      <DataTable<Reading> columns={columns} rows={rows} rowKey={(row) => row.id} />,
    );

    sortBy('Обсяг');
    sortBy('Обсяг');

    /*
     * ⛔ Mutation proof: in `compareKeys` remove the `if (numeric)` block (or
     * pass `false` instead of `column.num === true`) — the comparison goes through
     * `Intl.Collator`, and in descending order you get `['c', 'a', 'b']`: `'9.5'` > `'9'`
     * > `'10'` as text. This is exactly how the column looked after `e470777a`.
     *
     * ⚠ `'9.5000000000'` against `'9'` checks the second half as well: numeric
     * order cannot be obtained by comparing lengths or via `Intl.Collator` with
     * `numeric: true` (it compares `5` with `25` segment by segment and puts `1.5`
     * below `1.25`).
     */
    expect(renderedOrder()).toEqual(['b', 'c', 'a']);
  });

  it('за зростанням порядок дзеркальний', () => {
    renderWithMantine(
      <DataTable<Reading> columns={columns} rows={rows} rowKey={(row) => row.id} />,
    );

    sortBy('Обсяг');

    expect(renderedOrder()).toEqual(['a', 'c', 'b']);
  });

  it('останній знак вирішує порядок: через `number` ці два значення РІВНІ', () => {
    /*
     * ⛔ This is the subtlest assertion in the file, and it is the only one that catches the mutation «compare
     * via `Number`». Measured right here (Node 24, V8):
     *     Number('9007199254740993') === Number('9007199254740992')  // true
     * Both give `9007199254740992` — `2^53`, the first integer after which
     * IEEE-754 has no way to distinguish neighbours. So a comparator on `double`
     * will return `0`, the stable sort will keep the server order, and the line
     * below will fail. `bigint` in `compareDecimals` sees the difference.
     *
     * ⚠ The row order here is DELIBERATELY the reverse of the expected one: otherwise «nothing
     * was reordered» and «reordered correctly» would look the same.
     */
    renderWithMantine(
      <DataTable<Reading>
        columns={columns}
        rows={[
          { id: 'big', code: 'X', amount: '9007199254740993', count: 1 },
          { id: 'small', code: 'Y', amount: '9007199254740992', count: 1 },
        ]}
        rowKey={(row) => row.id}
      />,
    );

    sortBy('Обсяг');
    expect(renderedOrder()).toEqual(['small', 'big']);

    sortBy('Обсяг');
    expect(renderedOrder()).toEqual(['big', 'small']);

    // And on screen these two numbers are different too — via `number` both would show up
    // as `9,007,199,254,740,992`.
    expect(screen.getByText('9,007,199,254,740,993')).toBeDefined();
    expect(screen.getByText('9,007,199,254,740,992')).toBeDefined();
  });

  it('дзеркало (Г): колонка справжніх `number` сортується як раніше', () => {
    renderWithMantine(
      <DataTable<Reading> columns={columns} rows={rows} rowKey={(row) => row.id} />,
    );

    sortBy('Кількість');

    // 3, 7, 12 — numeric order. Text order would give `12, 3, 7`.
    expect(renderedOrder()).toEqual(['c', 'a', 'b']);
  });

  it('дзеркало (Г): текстова колонка лишається за колатором', () => {
    renderWithMantine(
      <DataTable<Reading> columns={columns} rows={rows} rowKey={(row) => row.id} />,
    );

    sortBy('Код');

    // `'007' < '009' < '010'` — both as text and as numbers; what matters here is that
    // the numeric branch did NOT intervene and did not strip the leading zeros.
    expect(renderedOrder()).toEqual(['a', 'c', 'b']);
  });

  it('значення, яке десятковим не є, з числової колонки не зникає', () => {
    renderWithMantine(
      <DataTable<Reading>
        columns={columns}
        rows={[
          { id: 'junk', code: 'Y', amount: 'н/д', count: 1 },
          { id: 'num', code: 'X', amount: '2', count: 1 },
        ]}
        rowKey={(row) => row.id}
      />,
    );

    sortBy('Обсяг');

    /*
     * ⛔ Mutation proof: in `compareKeys` return `order ?? 0` instead of
     * falling back to the collator — a «number, non-number» pair will give `0`, the stable
     * sort will keep the server order (`['junk', 'num']`), and the line fails.
     * `compareDecimals` returns `null` precisely so that such a value does not drop out of
     * the order, not so that it is hidden.
     */
    expect(renderedOrder()).toEqual(['num', 'junk']);
    expect(screen.getByText('н/д')).toBeDefined();
  });
});
