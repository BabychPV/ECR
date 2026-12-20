import { describe, it, expect } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cellStateClass, cellStateOf, type CellStateName } from '../cellState';
import { roundToScale } from '../rounding';

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'volume',
    header: 'Volume',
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
    precision: 18,
    scale: 2,
    ...overrides,
  };
}

function slice(overrides: Partial<TableSliceDto> = {}): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202601,
    columns: [column()],
    rows: [
      {
        rowKey: 'R1',
        ordinal: 1,
        rowKind: 'Fixed',
        label: null,
        rowVersion: '0x01',
        cells: {},
        isOrphaned: false,
      },
    ],
    cellPermissions: {},
    cellConfirmations: {},
    ...overrides,
  };
}

const noFlags = { dirty: new Set<string>(), rounded: new Set<string>() };

describe('Стани комірки', () => {
  it('редагована комірка не має стану', () => {
    expect(cellStateOf(slice(), 'R1', column(), noFlags)).toBeNull();
  });

  it('заборонена колонка дає readOnly', () => {
    const s = slice({ columns: [column({ isReadOnly: true })] });

    expect(cellStateOf(s, 'R1', column({ isReadOnly: true }), noFlags)).toBe('readOnly');
  });

  it('обчислена комірка відрізняється від просто забороненої', () => {
    const s = slice({ cellPermissions: { 'R1:volume': 'CalculatedCell' } });

    // ⛔ These are different states and must not be confused: a forbidden cell will not be changed by
    // anyone, while a computed one will change by itself on the next recalculation.
    expect(cellStateOf(s, 'R1', column(), noFlags)).toBe('calculated');
  });

  it('осиротілий рядок перекриває решту станів', () => {
    const s = slice();
    s.rows[0]!.isOrphaned = true;

    const flags = { dirty: new Set(['R1:volume']), rounded: new Set<string>() };

    // ⚠ The priority is not cosmetic: an orphaned row blocks the submission of the document
    // entirely (FR-8.13), and learning about it from an ECR-SUB-4221 refusal is too late.
    expect(cellStateOf(s, 'R1', column(), flags)).toBe('orphaned');
  });

  it('незбережена правка перекриває округлення і обчислення', () => {
    const s = slice({ cellPermissions: { 'R1:volume': 'CalculatedCell' } });
    const flags = { dirty: new Set(['R1:volume']), rounded: new Set(['R1:volume']) };

    expect(cellStateOf(s, 'R1', column(), flags)).toBe('dirty');
  });

  it('округлена комірка видно, коли правку вже збережено', () => {
    const flags = { dirty: new Set<string>(), rounded: new Set(['R1:volume']) };

    expect(cellStateOf(slice(), 'R1', column(), flags)).toBe('rounded');
  });
});

// ⛔ Stage 3 audit, lane "Documents core"
// (`lane3-readonly-cell-after-submit-not-communicated`): after Submit
// `DocumentPage.tsx` passes `readOnly=true` to `DocumentGrid`, and it blocks
// EDITING (RevoGrid `readonly`), but before this fix no cell
// RECEIVED any state because of it — `decide()` (server) knows nothing
// about the submission status, only about column/row/period/grants. A cell that
// none of THESE rules forbade stayed looking "regular editable"
// — clicking it did nothing, and nothing in the cell itself
// explained why.
describe('gridReadOnly: стан подання, а не бізнес-правило комірки', () => {
  it('grid readOnly=true — комірка, яку decide() дозволив би, усе одно readOnly', () => {
    // ⚠ Empty `cellPermissions` — the server does NOT forbid this cell by any
    // rule of its own. Without `gridReadOnly` this would give `null` (RED).
    expect(cellStateOf(slice(), 'R1', column(), noFlags, true)).toBe('readOnly');
  });

  it('grid readOnly=false (типово) — поведінка НЕ змінилась: редагована комірка без стану', () => {
    expect(cellStateOf(slice(), 'R1', column(), noFlags, false)).toBeNull();
    expect(cellStateOf(slice(), 'R1', column(), noFlags)).toBeNull();
  });

  it('grid readOnly=true не перекриває dirty/orphaned — пріоритет станів той самий', () => {
    const s = slice();
    s.rows[0]!.isOrphaned = true;

    expect(cellStateOf(s, 'R1', column(), noFlags, true)).toBe('orphaned');
  });
});

describe('Розрізнення станів БЕЗ кольору (ФВ-14.18)', () => {
  const states: CellStateName[] = ['orphaned', 'dirty', 'rounded', 'calculated', 'readOnly'];

  it('кожен стан має власний клас', () => {
    const classes = states.map((state) => cellStateClass(state));

    // ⛔ Five different classes, not five different colors. The check deliberately
    // does not look at the background: the background is exactly the only carrier that is forbidden.
    expect(new Set(classes).size).toBe(states.length);
  });

  it('клас читається з CSS у kebab-case', () => {
    expect(cellStateClass('readOnly')).toBe('ecr-cell ecr-cell--read-only');
    expect(cellStateClass('dirty')).toBe('ecr-cell ecr-cell--dirty');
  });

  it('відсутність стану не дає класу', () => {
    expect(cellStateClass(null)).toBe('');
  });
});

describe('Округлення при вставці (ФВ-9.16c, D-116)', () => {
  // ⚠ The input and output of `roundToScale` are a STRING (2026-09-20): a number would already
  // have passed through `Number(text)` here and lost digits, of which `decimal(25,16)` has exactly
  // sixteen. The full proof is in `rounding.test.ts`; below remains what
  // this file always checked: the link between cell state and rounding.

  it('ФВ-9.16c: значення, що вкладається в масштаб, не округлюється і не позначається', () => {
    // ⛔ `null` is meaningful here: the mark is set ONLY on changed cells,
    // otherwise the "N values rounded" counter would show the whole table.
    expect(roundToScale('12.34', column({ scale: 2 }))).toBeNull();
  });

  it('ФВ-9.16b: зайві знаки округлюються до масштабу колонки', () => {
    expect(roundToScale('12.3456', column({ scale: 2 }))).toBe('12.35');
  });

  it("від'ємне значення округлюється від нуля — як на сервері", () => {
    // ⛔ `Math.round(-2.5)` gives −2 (toward +∞), while .NET with `AwayFromZero` gives −3.
    // A one-digit divergence would mean the client sends a number that the server
    // considers unrounded, and the paste would be rejected where it should pass.
    expect(roundToScale('-2.5', column({ scale: 0 }))).toBe('-3');
    expect(roundToScale('2.5', column({ scale: 0 }))).toBe('3');
  });

  it('половина на межі подвійної точності округлюється вгору', () => {
    // `1.005 * 100` in double precision gives 100.49999999999999.
    expect(roundToScale('1.005', column({ scale: 2 }))).toBe('1.01');
  });

  it('колонка без масштабу не округлюється', () => {
    expect(roundToScale('12.3456', column({ scale: null }))).toBeNull();
  });

  it('нечислова колонка не округлюється', () => {
    expect(roundToScale('12.3456', column({ dataType: 'Text', scale: 2 }))).toBeNull();
  });
});
