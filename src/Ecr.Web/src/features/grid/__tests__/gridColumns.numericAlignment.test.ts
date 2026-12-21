import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { declared, gridCascade, resolveVar, type El } from './cssCascade';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';
import { TotalsRowKey, columnTotals } from '../gridTotals';

/**
 * Number alignment and availability of the full value (`U-05`).
 *
 * ⛔ Measured in the browser: `.rgCell { text-align: left }` - numbers stood
 * on the left, so the order of magnitude in a column could not be read at all; and cell
 * `C1` had `scrollWidth 176px` against `clientWidth 140px`, i.e. the value
 * was not fully visible, and the sign of this is an ellipsis.
 *
 * ⚠ There are two different assertions here, and both are needed: `gridColumns` provides the CLASS (by
 * the `dataType` from the server, not by how the value looks), and the stylesheet provides the
 * RULE that must win over the package rule. A green first one without the second
 * would mean a class that does nothing.
 */

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Колонка 1',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function slice(columns: ColumnDto[], cells: Record<string, unknown> = {}): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns,
    rows: [
      {
        rowKey: 'R1',
        ordinal: 1,
        rowKind: 'Item',
        label: null,
        rowVersion: '0x01',
        cells,
        isOrphaned: false,
      },
    ],
    cellPermissions: {},
    cellConfirmations: {},
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

type Props = Record<string, unknown>;

function built(data: TableSliceDto, saveErrorByCell = new Map<string, string>()) {
  return gridColumns(data, false, NoLocalFlags, {}, noRequiredInput, saveErrorByCell);
}

/** Properties of the `R1` row cell (or the totals row) in column `code`. */
function cellProps(
  columns: ReturnType<typeof gridColumns>,
  code: string,
  model: Record<string, unknown> = { __rowKey: 'R1' },
): Props {
  const found = columns.find((c) => c.prop === code);
  if (found === undefined || typeof found.cellProperties !== 'function') {
    throw new Error(`Немає колонки ${code} або в неї немає cellProperties`);
  }

  return found.cellProperties({ model, prop: code } as never) as Props;
}

/** Properties of the column HEADER `code`; `null` - none at all. */
function headerProps(columns: ReturnType<typeof gridColumns>, code: string): Props | null {
  const found = columns.find((c) => c.prop === code);
  if (found === undefined) throw new Error(`Немає колонки ${code}`);

  return typeof found.columnProperties === 'function'
    ? ((found.columnProperties({} as never) ?? {}) as Props)
    : null;
}

describe('gridColumns — числова колонка вирівнюється праворуч (U-05)', () => {
  it('клас дає ТИП колонки з сервера, а не вигляд значення', () => {
    /*
     * ⛔ Mutation boundary: the text column holds a number, the numeric one
     * holds text that `coerce` left as is until the `ECR-CELL-0422` response. A guess
     * by the look of the value would align these two cells the other way round.
     */
    const data = slice(
      [column({ code: 'C1', dataType: 'Decimal' }), column({ code: 'C2', dataType: 'String' })],
      { C1: 'н/д', C2: '4242' },
    );
    const columns = built(data);

    expect(String(cellProps(columns, 'C1')['class'] ?? '')).toContain('ecr-cell-numeric');
    expect(String(cellProps(columns, 'C2')['class'] ?? '')).not.toContain('ecr-cell-numeric');
  });

  it.each(['Decimal', 'Int', 'Formula', 'Calculated'] as const)(
    'колонка «%s» — праворуч',
    (dataType) => {
      const columns = built(slice([column({ dataType })]));

      expect(String(cellProps(columns, 'C1')['class'] ?? '')).toContain('ecr-cell-numeric');
    },
  );

  it.each(['String', 'Date', 'Bool', 'Lookup'] as const)('колонка «%s» — ліворуч', (dataType) => {
    const columns = built(slice([column({ dataType })]));

    expect(String(cellProps(columns, 'C1')['class'] ?? '')).not.toContain('ecr-cell-numeric');
  });

  it('стан комірки не втрачає вирівнювання, а вирівнювання — стану', () => {
    // Read-only cell: the state class and the alignment class sit side by side.
    const data = slice([column({ isReadOnly: true })]);
    const props = cellProps(built(data), 'C1');

    expect(String(props['class'] ?? '')).toContain('ecr-cell--read-only');
    expect(String(props['class'] ?? '')).toContain('ecr-cell-numeric');
  });

  it('рядок підсумків вирівняний так само, як колонка під ним', () => {
    const data = slice([column()], { C1: '1234.5' });
    const columns = built(data);
    const props = cellProps(columns, 'C1', { __rowKey: TotalsRowKey });

    expect(props['data-grid-totals']).toBe('cell');
    expect(String(props['class'] ?? '')).toContain('ecr-cell-numeric');
    // Mirror: totals for this column are computed at all - otherwise
    // the assertion above would check a row the user does not see.
    expect(columnTotals(data).has('C1')).toBe(true);
  });

  it('Total of a column without a unit says that the rows may have different ones; with a unit it does not', () => {
    const data = slice([column({ code: 'C1' }), column({ code: 'C2', unitSymbol: 't' })], { C1: '5', C2: '7' });
    const columns = gridColumns(data, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map(), columnTotals(data));
    const title = (code: string): string => String(cellProps(columns, code, { __rowKey: TotalsRowKey })['title'] ?? '');

    expect(title('C1')).toContain('grid.totalsCellHint');
    expect(title('C1')).toContain('grid.totalsNoUnitHint');
    expect(title('C2')).toContain('grid.totalsCellHint');
    expect(title('C2')).not.toContain('grid.totalsNoUnitHint');
  });

  it('pinned total row cell shows the read-only mark and says why it cannot be typed into', () => {
    // ✎ UAT-p3 #2: the empty totals cell next to "Total" (a column with no sum) had neither a lock nor a hint,
    // and typing silently did nothing. Now - the same readOnly state as other read-only cells.
    const data = slice([column({ code: 'C1' }), column({ code: 'C2', dataType: 'String' })], { C1: '5', C2: 'x' });
    const columns = built(data);

    const plain = cellProps(columns, 'C2', { __rowKey: TotalsRowKey });
    expect(String(plain['class'] ?? '')).toContain('ecr-cell--read-only');
    expect(plain['data-cell-state']).toBe('readOnly');
    expect(String(plain['title'] ?? '')).toContain('grid.totalsReadOnlyHint');

    const summed = cellProps(columns, 'C1', { __rowKey: TotalsRowKey });
    expect(String(summed['class'] ?? '')).toContain('ecr-cell--read-only');
    expect(String(summed['class'] ?? '')).toContain('ecr-cell-numeric');
    expect(String(summed['title'] ?? '')).toContain('grid.totalsReadOnlyHint');

    // The editor does not open on a total (typing is not accepted) - as before.
    const found = columns.find((c) => c.prop === 'C2');
    const readonly = found?.readonly;
    expect(typeof readonly === 'function' ? readonly({ model: { __rowKey: TotalsRowKey } } as never) : readonly).toBe(true);
  });

  it('заголовок числової колонки — теж праворуч, і підказка вимоги не губиться', () => {
    const plain = headerProps(built(slice([column()])), 'C1');

    expect(String(plain?.['class'] ?? '')).toBe('ecr-header-numeric');

    const required = headerProps(built(slice([column({ isRequired: true })])), 'C1');

    expect(String(required?.['class'] ?? '')).toBe('ecr-header-numeric');
    expect(String(required?.['title'] ?? '')).not.toBe('');

    // Mirror: a text column without a requirement gets no properties at all.
    expect(headerProps(built(slice([column({ dataType: 'String' })])), 'C1')).toBeNull();
  });
});

describe('gridColumns — повне значення доступне, коли комірка вужча за нього (U-05)', () => {
  it('підказка числової комірки несе значення повністю', () => {
    const long = '1234.1234567890123456';
    const columns = built(slice([column({ scale: 16 })], { C1: long }));
    const title = String(cellProps(columns, 'C1', { __rowKey: 'R1', C1: long })['title'] ?? '');

    // ⚠ Comparison by DIGITS: the hint contains the presentation with locale
    // separators, and a literal string would tie the test to `Intl`, not to the point -
    // "no digit was lost".
    expect(title.replace(/[^\d]/g, '')).toBe(long.replace(/[^\d]/g, ''));
  });

  it('⛔ підказка ПОМИЛКИ збереження йде першою і не губить значення (CL-24, B-10)', () => {
    /*
     * There is a single `title` on the element, so both texts go in it: the server's rejection
     * reason comes first (start of the string), and the full value is appended in parentheses.
     * Previously the value of such a cell was not available at all (only in the formula bar),
     * even though it was cut off by "…" (B-10).
     */
    const saveErrors = new Map([['R1:C1', 'Колонка «C1» очікує число.']]);
    const long = '1234.1234567890123456';
    const columns = built(slice([column({ scale: 16 })], { C1: long }), saveErrors);
    const title = String(cellProps(columns, 'C1', { __rowKey: 'R1', C1: long })['title'] ?? '');

    expect(title.startsWith('Колонка «C1» очікує число.')).toBe(true);
    expect(title.replace(/[^\d]/g, '').endsWith(long.replace(/[^\d]/g, ''))).toBe(true);
  });

  it('помилка без значення (порожня комірка) лишається чистим текстом помилки', () => {
    const saveErrors = new Map([['R1:C1', 'Колонка «C1» очікує число.']]);
    const columns = built(slice([column()], { C1: null }), saveErrors);

    expect(cellProps(columns, 'C1', { __rowKey: 'R1', C1: null })['title']).toBe('Колонка «C1» очікує число.');
  });

  it('порожня комірка підказки не отримує', () => {
    const columns = built(slice([column()], { C1: null }));

    expect(cellProps(columns, 'C1', { __rowKey: 'R1', C1: null })['title']).toBeUndefined();
  });
});

describe('Таблиця стилів: клас вирівнювання справді перемагає пакет (U-05)', () => {
  const rules = gridCascade();
  const root: El = { tag: 'html', isRoot: true, attrs: { 'data-mantine-color-scheme': 'light' } };

  function chain(tail: El[]): El[] {
    return [root, { tag: 'revo-grid', attrs: { theme: 'compact' } }, ...tail];
  }

  it('комірка з класом — праворуч; без класу — як було, ліворуч', () => {
    const numeric = chain([
      { tag: 'revogr-data' },
      { tag: 'div', classes: ['rgRow'] },
      { tag: 'div', classes: ['rgCell', 'ecr-cell-numeric'] },
    ]);
    const plain = chain([
      { tag: 'revogr-data' },
      { tag: 'div', classes: ['rgRow'] },
      { tag: 'div', classes: ['rgCell'] },
    ]);

    expect(declared(rules, numeric, 'text-align')).toBe('right');

    // ⚠ The mirror is exact: without the class the cell has NO OWN rule at all -
    // it INHERITS left alignment from the package's `revogr-data`.
    expect(declared(rules, plain, 'text-align')).toBeNull();
    // RevoGrid 4.35: `text-align: var(--rg-theme-cell-text-align)`, which the compact theme resolves to `left`.
    const data = chain([{ tag: 'revogr-data' }]);
    expect(declared(rules, data, 'text-align')).toBe('var(--rg-theme-cell-text-align)');
    expect(resolveVar(rules, data, 'var(--rg-theme-cell-text-align)')).toBe('left');
  });

  it('заголовок із класом — праворуч', () => {
    const header = chain([
      { tag: 'revogr-header' },
      { tag: 'div', classes: ['header-rgRow'] },
      { tag: 'div', classes: ['rgHeaderCell', 'ecr-header-numeric'] },
    ]);

    expect(declared(rules, header, 'text-align')).toBe('right');
    // ⚠ `.rgHeaderCell` is `display: flex`, so `text-align` alone is not enough.
    expect(declared(rules, header, 'justify-content')).toBe('flex-end');
  });
});
