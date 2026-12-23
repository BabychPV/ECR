import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { DefaultLanguage, setLanguage } from '@/shared/i18n';
import { normalizeDecimal } from '@/shared/format';
import type { ColumnDto, RegistryEntryDto, TableSliceDto } from '@/api/types';
import { cellText, sameCellValue } from '../cellValue';
import { captureEdit, coerce } from '../edits';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';
import { lookupCellDisplay } from '../LookupCellEditor';
import { decimalTextOf, roundToScale } from '../rounding';
import { columnTotals, totalsRow } from '../gridTotals';
import {
  cellKey,
  discardPendingRows,
  pendingSlice,
  putPendingEdit,
  resetPending,
} from '../pendingStore';
import type { PendingEdit } from '../useCellPatch';

/**
 * `decimal` arrives from the server as a STRING (commit `e470777a`).
 *
 * ⛔ Why this is the most expensive part of the transition for the grid: `RowDto.cells`
 * are typed as `{ [key: string]: unknown }`, so `tsc` sees NOTHING —
 * the value `5` and the value `"5.0000000000"` compile identically. All
 * assertions below are runtime and deliberately WITHOUT a render: the grid in jsdom is heavy, and
 * value equality, display format and request body composition do not depend on it.
 */

/** ICU non-breaking spaces → plain space: otherwise the failure is unreadable. */
function norm(text: string): string {
  return text.replace(/[   ]/g, ' ');
}

/**
 * A value that `double` GUARANTEED to corrupt, and what it turns it into.
 *
 * ⛔ Not just any "16 digits". `String(Number('1.2345678901234567'))` returns
 * the same string — with such input the "pass it through `Number`" mutation would stay
 * GREEN, i.e. the test would prove nothing. Here there are twenty significant digits, and
 * `Number` cuts the last three; a separate assertion below pins this.
 */
const Twenty = '1234.1234567890123456';
const TwentyThroughDouble = '1234.1234567890124';

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Обсяг',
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

function slice(cells: Record<string, unknown>, columns: ColumnDto[] = [column()]): TableSliceDto {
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
        rowVersion: '0x2A',
        cells,
        isOrphaned: false,
      },
    ],
    cellPermissions: {},
    cellConfirmations: {},
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

/** The text the grid will draw for cell `R1`/`C1`. */
function shownValue(data: TableSliceDto, value: unknown): string {
  const columns = gridColumns(data, false, NoLocalFlags, {}, noRequiredInput);
  const found = columns.find((c) => c.prop === 'C1');

  if (found === undefined) throw new Error('Немає колонки C1');
  if (typeof found.cellTemplate !== 'function') throw new Error('cellTemplate відсутній');

  // ⚠ RevoGrid calls the template exactly like this: hyperscript function and cell properties.
  // The decimal column template returns a STRING, so it does not need the hyperscript
  // function — and this is intentional: display is checked without the shadow DOM.
  return String(found.cellTemplate((() => null) as never, { value } as never, undefined as never));
}

beforeEach(() => {
  setLanguage('en');
  resetPending();
});

afterEach(() => {
  resetPending();
  setLanguage(DefaultLanguage);
  localStorage.clear();
});

describe('А: усі знаки доходять із відповіді до екрана', () => {
  it('замір: Number(...) на цьому вході ТАКИ псує значення', () => {
    // ⛔ Without this assertion the next two would prove less than they promise.
    expect(String(Number(Twenty))).toBe(TwentyThroughDouble);
  });

  it('значення зрізу малюється з усіма знаками — порівняння РЯДКІВ, не чисел', () => {
    // ⛔ Mutation boundary: going through `Number` would give `1,234.1234567890124`.
    // `toBeCloseTo` here would be green even on broken code.
    const data = slice({ C1: Twenty }, [column({ scale: 16 })]);

    expect(norm(shownValue(data, data.rows[0]?.cells.C1))).toBe('1,234.1234567890123456');
  });

  it('те саме казахською — роздільники локалі продукту, знаки на місці', () => {
    setLanguage('kz');
    const data = slice({ C1: Twenty }, [column({ scale: 16 })]);

    expect(norm(shownValue(data, data.rows[0]?.cells.C1))).toBe('1 234,1234567890123456');
  });
});

describe('Г (дзеркало): звичайні числа показуються як раніше', () => {
  it('масштаб 0 — жодних хвостових нулів', () => {
    const data = slice({ C1: '5.0000000000' }, [column({ scale: 0 })]);

    // ⛔ Before `e470777a` `JSON.parse` removed these zeros itself. The display must
    // stay the same — otherwise every integer cell of the sheet would become
    // `5.0000000000`.
    expect(shownValue(data, '5.0000000000')).toBe('5');
  });

  it('масштаб 2 — рівно те, що ввели', () => {
    const data = slice({ C1: '12.3400000000' }, [column({ scale: 2 })]);

    expect(shownValue(data, '12.3400000000')).toBe('12.34');
  });

  it('нечислове значення показується текстом, а не зникає', () => {
    // This is how what `coerce` did not recognize as a number gets into the grid:
    // the server will answer `ECR-CELL-0422`, and until then the operator must see their input.
    const data = slice({ C1: 'н/д' });

    expect(shownValue(data, 'н/д')).toBe('н/д');
    expect(shownValue(data, '')).toBe('');
  });

  it('текстова колонка шаблону не отримує взагалі', () => {
    const data = slice({ C1: '5.0000000000' }, [column({ dataType: 'String' })]);
    const columns = gridColumns(data, false, NoLocalFlags, {}, noRequiredInput);

    expect(columns.find((c) => c.prop === 'C1')?.cellTemplate).toBeUndefined();
  });
});

describe('Д: формат комірки — доповнення нулями до scale (лише показ)', () => {
  it('1.5 при scale = 4 → 1.5000; без scale — 1.5 (дзеркало)', () => {
    expect(shownValue(slice({ C1: '1.5' }, [column({ scale: 4 })]), '1.5')).toBe('1.5000');
    expect(shownValue(slice({ C1: '1.5' }, [column({ scale: null })]), '1.5')).toBe('1.5');
  });

  it('20 значущих цифр доповнюються без втрати — не Number().toFixed()', () => {
    // ⛔ Mutation boundary: `Number(x).toFixed(18)` would give different last digits.
    // ✎ 02.11: padding only up to `MaxPaddedScale` (6); `scale` 18 is the
    // storage precision, so the shortest exact notation is shown (`numberFormat.test.ts`).
    const long = '12345678901234567.5';
    const data = slice({ C1: long }, [column({ scale: 6 })]);

    expect(norm(shownValue(data, long))).toBe('12,345,678,901,234,567.500000');
    expect(norm(shownValue(slice({ C1: Twenty }, [column({ scale: 18 })]), Twenty))).toBe('1,234.1234567890123456');
  });

  it('від\'ємне, нуль, мова з комою', () => {
    const data = slice({ C1: '-2.5' }, [column({ scale: 3 })]);

    expect(shownValue(data, '-2.5')).toBe('-2.500');
    expect(shownValue(data, '0.0000000000')).toBe('0.000');
    setLanguage('kz');
    expect(norm(shownValue(data, '-1234.5'))).toBe('-1 234,500');
  });

  it('порожня комірка лишається порожньою; нечислове — як є', () => {
    const data = slice({ C1: null }, [column({ scale: 4 })]);

    expect(shownValue(data, null)).toBe('');
    expect(shownValue(data, undefined)).toBe('');
    expect(shownValue(data, 'н/д')).toBe('н/д');
  });

  it('експонентний запис не ламається: показується як є', () => {
    // `normalizeDecimal` does not accept exponents (the server does not print them).
    expect(shownValue(slice({ C1: '1e3' }, [column({ scale: 2 })]), '1e3')).toBe('1e3');
  });

  it('довший дріб НЕ обрізається показом: scale — нижня межа подачі', () => {
    /*
     * ✒ 2026-09-23 (`U-05`, coordinator clarification): this cancels the decision
     * of 2026-09-22 "exactly N digits is also the display rounding". The basis is not
     * taste but the server: `ColumnDef.Validate` item 7 checks the scale UNDER THE CONDITION
     * `DataType == CellDataType.Decimal`, so in a decimal column a value
     * longer than `scale` is not stored at all (`ECR-CELL-0422`) — display
     * rounding there was meaningless. But for `Formula`/`Calculated`
     * there is no check: the output is computed with the methodology BINDING's scale
     * (`NumericPolicy.RoundOutput`), which is not required to equal the receiving
     * column's `Scale`. So display rounding worked exactly where
     * the digits are genuine — and hid them.
     *
     * ⛔ Mutation boundary of the whole rule: put `roundDecimalText` back into
     * `cellDisplay` — and every assertion in this block turns red.
     */
    const formula = [column({ dataType: 'Formula', scale: 2 })];

    expect(shownValue(slice({ C1: '1.005' }, formula), '1.005')).toBe('1.005');
    expect(shownValue(slice({ C1: '-1.005' }, formula), '-1.005')).toBe('-1.005');
    expect(shownValue(slice({ C1: '1.23456' }, [column({ scale: 2 })]), '1.23456')).toBe('1.23456');
    // The clipboard keeps the full value — and now the screen does too.
    expect(cellText('1.005')).toBe('1.005');
  });

  it('20 значущих цифр доходять до екрана цілими, не через double', () => {
    // ⛔ Via `Number` the fraction would become ...0124 (13 digits), and truncating to
    // `scale` — ...012346. The correct answer is all twenty digits.
    const data = slice({ C1: Twenty }, [column({ dataType: 'Calculated', scale: 15 })]);

    expect(norm(shownValue(data, Twenty))).toBe('1,234.1234567890123456');
  });

  it('ціла колонка подається тим самим правилом, що й десяткова (U-05)', () => {
    /*
     * ⛔ This is exactly what produced two presentations of a number in one row: `Int` had no
     * template at all, so it was drawn without digit grouping, while the decimal
     * next to it was drawn with it.
     */
    const int = [column({ dataType: 'Int' })];

    expect(norm(shownValue(slice({ C1: 4242 }, int), 4242))).toBe('4,242');
    expect(norm(shownValue(slice({ C1: '4242' }, int), '4242'))).toBe('4,242');
    // Mirror: the lookup column of a numeric template does not get it — there it is `entryId`,
    // and a grouped `1,204` instead of the entry name would read as a measurement.
    const lookup = gridColumns(
      slice({ C1: 1204 }, [column({ dataType: 'Lookup' })]),
      false,
      NoLocalFlags,
      {},
      noRequiredInput,
    ).find((c) => c.prop === 'C1');

    expect(lookup?.cellTemplate).toBeUndefined();
  });

  it('буфер обміну нулів показу не отримує', () => {
    expect(cellText('1.5')).toBe('1.5');
  });
});

describe('Д₂: ОДНЕ правило подачі — дані, щойно введене й підсумок (U-05)', () => {
  /*
   * ⛔ This is exactly what was found in a live browser: one table
   * had different presentations of a number side by side. There is one assertion here: three different
   * SOURCES of a value — the server slice, what the operator just entered and the sum of the
   * totals row — produce text by the SAME rule.
   */
  it('три джерела значення — один шаблон і один формат', () => {
    const data = slice({ C1: '1234.5' }, [column({ scale: 4 })]);
    const totals = columnTotals(data);
    const row = totalsRow(data, totals, 'Разом', null);

    // Data from storage.
    expect(norm(shownValue(data, '1234.5'))).toBe('1,234.5000');
    // Just entered: `pendingStore` puts into the model the string as it was typed.
    expect(norm(shownValue(data, '2000'))).toBe('2,000.0000');
    // Totals: the same column, the same template.
    expect(norm(shownValue(data, row.C1))).toBe('1,234.5000');
  });

  it('підсумок цілої колонки групується так само, як її дані', () => {
    /*
     * ⛔ Before this change the integer column had no template at all — neither for
     * data nor for the sum, so digits were not grouped anywhere in it.
     */
    const data = slice({ C1: 4242 }, [column({ dataType: 'Int' })]);
    const row = totalsRow(data, columnTotals(data), 'Разом', null);

    expect(norm(shownValue(data, row.C1))).toBe('4,242');
  });
});

describe('Б: комірка не лишається брудною', () => {
  it('ввід «5» поверх серверного «5.0000000000» не є правкою', () => {
    /*
     * ⛔ Mutation boundary and the essence of the requirement. The server returns the value at the column
     * scale, the operator sees `5` and types `5`, and RevoGrid reports
     * `afteredit` on every exit from the editor. Comparing TEXT (`'5'` vs
     * `'5.0000000000'`) would call this an edit — and the cell would get an unsaved
     * mark out of nowhere.
     */
    const data = slice({ C1: '5.0000000000' });

    expect(captureEdit(data, { columnCode: 'C1', rowKey: 'R1', raw: '5' })).toBeNull();
  });

  it('справжня зміна значення правкою лишається', () => {
    // ⚠ Mirror: without it the previous assertion would be green even on code that
    // captures NO edit at all.
    const data = slice({ C1: '5.0000000000' });
    const captured = captureEdit(data, { columnCode: 'C1', rowKey: 'R1', raw: '5.1' });

    expect(captured?.pending.value).toBe('5.1');
  });

  it('число зі старішого сервера й рядок — те саме значення', () => {
    expect(captureEdit(slice({ C1: 5 }), { columnCode: 'C1', rowKey: 'R1', raw: '5' })).toBeNull();
  });

  it('після збереження позначку знято, хоч запис і надісланий текст різні', () => {
    /*
     * ⛔ Here `discardPendingRows` compared the REFERENCE of the edit object. The patch
     * is also built by paths that do not write to the store (paste, undo/redo,
     * an ownerless slice), so the `sent` snapshot holds new objects — and the store
     * edit "looked newer" forever. Comparing text would give the same:
     * `'5'` and `'5.0000000000'` are different strings, one number.
     */
    const stored: PendingEdit = {
      rowKey: 'R1',
      columnCode: 'C1',
      value: '5',
      isEmpty: false,
      baseVersion: '0x2A',
    };

    putPendingEdit(1, 202609, stored);

    const sent = new Map([
      [cellKey(stored), { ...stored, value: '5.0000000000' } satisfies PendingEdit],
    ]);

    discardPendingRows(1, 202609, ['R1'], sent);

    expect(pendingSlice(1, 202609).size).toBe(0);
  });

  it('правка, зроблена ПОКИ патч летів, позначку зберігає', () => {
    // ⚠ Mirror of the previous: otherwise "compare values" would turn into
    // "erase everything that was in the row" — i.e. into a silent loss of input.
    const stored: PendingEdit = {
      rowKey: 'R1',
      columnCode: 'C1',
      value: '7',
      isEmpty: false,
      baseVersion: '0x2A',
    };

    putPendingEdit(1, 202609, stored);

    const sent = new Map([[cellKey(stored), { ...stored, value: '5' } satisfies PendingEdit]]);
    discardPendingRows(1, 202609, ['R1'], sent);

    expect(pendingSlice(1, 202609).size).toBe(1);
  });

  it('явна порожнеча і стирання не зливаються в одну рівність', () => {
    // `R-B4`: both carry `value: null`, but these are different intents.
    const stored: PendingEdit = {
      rowKey: 'R1',
      columnCode: 'C1',
      value: null,
      isEmpty: true,
      baseVersion: '0x2A',
    };

    putPendingEdit(1, 202609, stored);

    const sent = new Map([[cellKey(stored), { ...stored, isEmpty: false } satisfies PendingEdit]]);
    discardPendingRows(1, 202609, ['R1'], sent);

    expect(pendingSlice(1, 202609).size).toBe(1);
  });
});

describe('sameCellValue — рівність ЗНАЧЕННЯ, не тексту й не посилання', () => {
  it('одне число трьома записами — рівні', () => {
    expect(sameCellValue(5, '5')).toBe(true);
    expect(sameCellValue('5', '5.0000000000')).toBe(true);
    expect(sameCellValue('-2.50', -2.5)).toBe(true);
    expect(sameCellValue('0', '-0.000')).toBe(true);
  });

  it('різні числа — різні', () => {
    expect(sameCellValue('5', '5.0000000001')).toBe(false);
    expect(sameCellValue('5', '50')).toBe(false);
  });

  it('порожнеча зведена, але не дорівнює нулю', () => {
    expect(sameCellValue(null, undefined)).toBe(true);
    expect(sameCellValue(null, 0)).toBe(false);
    expect(sameCellValue('', 0)).toBe(false);
  });

  it('нечислове не зводиться до тексту числа', () => {
    // ⛔ `String(0) === String('0')` is a trap that text
    // comparison would fall into: `'н/д'` and `0` must stay different.
    expect(sameCellValue('н/д', 0)).toBe(false);
    expect(sameCellValue(true, 1)).toBe(false);
    expect(sameCellValue('так', 'так')).toBe(true);
  });
});

describe('coerce: Decimal їде РЯДКОМ, Int лишається числом', () => {
  it('ручний ввід доживає до значення правки з усіма знаками', () => {
    // ⛔ Mutation boundary: there used to be `parseNumber(raw)`, i.e. `Number`, and it
    // returned `1234.1234567890124` — see the measurement above.
    expect(coerce(Twenty, 'Decimal')).toBe(Twenty);
    expect(coerce(Twenty, 'Decimal')).not.toBe(TwentyThroughDouble);
  });

  it('кома й розрядні пробіли вводу нормалізуються, як і доти', () => {
    expect(coerce('12,5', 'Decimal')).toBe('12.5');
    expect(coerce('1 234,56', 'Decimal')).toBe('1234.56');
  });

  it('експонента з буфера Excel розгортається, а не їде рядком на відмову', () => {
    // ⛔ `normalizeDecimal` (`shared/format/decimal.ts`) deliberately rejects the
    // exponent — and is right as far as the WIRE goes. But Excel puts it into the clipboard daily, and
    // `roundToScale` expands it, so input parsing stays here
    // (`decimalTextOf`). Without it `1.5e-7` would go to the server as text and
    // get `ECR-CELL-0422` where it used to pass.
    expect(coerce('1.5e-7', 'Decimal')).toBe('0.00000015');
    expect(coerce('1e3', 'Decimal')).toBe('1000');
  });

  it('Int лишається числом — на дроті це інший контракт', () => {
    expect(coerce('42', 'Int')).toBe(42);
  });

  it('нерозпізнане число лишається текстом, порожнє — null', () => {
    expect(coerce('н/д', 'Decimal')).toBe('н/д');
    expect(coerce('', 'Decimal')).toBeNull();

    // ⚠ The gate stays the same as before (`parseNumber`): a value outside the
    // `double` range does not become a 400-digit string, but goes as text and gets
    // `ECR-CELL-0422` — just like before the switch to a string.
    expect(coerce('1e400', 'Decimal')).toBe('1e400');
  });

  it('канон `decimalTextOf` і канон дроту не розходяться', () => {
    // ⛔ The two parsers exist deliberately (one knows the comma and the exponent, the other
    // does not), but the CANON must be the same in both. This is an assertion, not
    // an agreement: a divergence would give a cell that "changed" right after
    // saving.
    for (const text of ['5.0000000000', '012.3400', '-0.000', '-2.50', Twenty]) {
      expect(decimalTextOf(text)).toBe(normalizeDecimal(text));
    }
  });
});

describe('cellText — буфер обміну й діалоги', () => {
  it('Ctrl+C віддає число без хвостових нулів', () => {
    // ⛔ `String('5.0000000000')` would put ten extra zeros into every
    // cell of the Excel sheet.
    expect(cellText('5.0000000000')).toBe('5');
    expect(cellText('1234.5')).toBe('1234.5');
  });

  it('але НЕ форматує локаллю — Excel прочитав би «1 234,5» як текст', () => {
    expect(cellText('1234.5')).not.toContain(',');
    expect(cellText('1234.5')).not.toContain(' ');
  });

  it('порожнє — порожньо, нечислове — як є', () => {
    expect(cellText(null)).toBe('');
    expect(cellText(undefined)).toBe('');
    expect(cellText('н/д')).toBe('н/д');
  });
});

describe('roundToScale віддає РЯДОК, і він же їде на сервер', () => {
  it('округлений результат не переживає double — і саме тому не перетворюється', () => {
    const fixed = roundToScale('1234.12345678901234567', column({ scale: 16 }));

    expect(fixed).toBe('1234.1234567890123457');

    // ⛔ Exactly this `Number(...)` stood at the send boundary until 2026-09-21: it
    // gave `1234.1234567890124`, i.e. a different number than the one shown to the operator.
    expect(String(Number(fixed))).toBe(TwentyThroughDouble);
  });
});

describe('Д: Lookup-комірка й далі читається — і числом, і рядком', () => {
  /*
   * ⛔ The only `typeof value === 'number'` in `features/grid/**` that looks at the
   * cell VALUE is `LookupCellEditor.currentEntryId`. It stayed as is,
   * and this is a conclusion, not an oversight: a `Lookup` cell carries `ValueRegistryEntryId`
   * — an `int`, not a `decimal`, so the `e470777a` converter does not touch it. The assertion
   * below pins both branches so that "removing the redundant" does not break the one that
   * works now.
   */
  const entries: RegistryEntryDto[] = [
    { id: 3, code: 'A', display: 'Вугілля', parentEntryId: null, validFrom: null, validTo: null },
  ];

  it('число (як приходить із сервера) і рядок дають той самий показ', () => {
    expect(lookupCellDisplay(3, entries)).toBe('Вугілля');
    expect(lookupCellDisplay('3', entries)).toBe('Вугілля');
  });

  it('невідомий запис — «…»: не порожньо і ніколи не номер (людина 23.12)', () => {
    expect(lookupCellDisplay(99, entries)).toBe('…');
    expect(lookupCellDisplay(null, entries)).toBe('');
  });
});
