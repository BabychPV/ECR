import { describe, it, expect } from 'vitest';
import type { ColumnDto } from '@/api/types';
import { roundToScale } from '../rounding';

/**
 * ⛔ All expectations below are COMPUTED BY HAND using the rule
 * `decimal.Round(x, scale, MidpointRounding.AwayFromZero)` - the same one by which the
 * server decides whether to accept a cell or answer `ECR-CELL-0422`.
 * (`ColumnDef.Validate`, `src/Ecr.Domain/Entities/Configuration/ColumnDef.cs`).
 * None of them was taken from the implementation's own output: otherwise the test would prove only
 * that the code does what it does.
 */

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

describe('roundToScale: масштаб 16 — те, на чому стара реалізація брехала', () => {
  it('17 знаків при scale=16 округлюються ТОЧНО, а не через 10**16', () => {
    // Input: 2.00000000000000005, scale 16. The seventeenth fractional digit is 5,
    // "half away from zero" raises the sixteenth: 2.0000000000000001.
    //
    // ⛔ The old formula gave **2.0000000000000004** - not a neighbouring number but
    // a miss by three units of the last digit. Why: `Number(...)` gives exactly 2,
    // `2 * 10 ** 16` = 2e16, and 2e16 is 2.2 times greater than MAX_SAFE_INTEGER
    // (9 007 199 254 740 991), so the double-precision step there
    // is 4, not 1. The `* (1 + Number.EPSILON)` correction added
    // 2e16 * 2.22e-16 ≈ 4.44 - i.e. more than a whole unit - and `Math.round`
    // returned 20000000000000004. Harmless at scale 2, the correction at
    // scale 16 invented digits ITSELF.
    expect(roundToScale('2.00000000000000005', column({ scale: 16 }))).toBe('2.0000000000000001');
  });

  it('ціле поза MAX_SAFE_INTEGER округлюється без зсуву на 2', () => {
    // 12345678901234567.5 at scale 0: half away from zero -> ...568.
    //
    // ⛔ The old formula gave **12345678901234570**: the multiplier is 1, but
    // the value itself (1.2e16) is already beyond MAX_SAFE_INTEGER - the step there is 2 -
    // and `* (1 + Number.EPSILON)` added ≈ 2.74, i.e. more than the step.
    // The result diverged from the server by 2 whole units: `decimal` has none of these
    // losses, so the server would see an "unrounded" number.
    expect(roundToScale('12345678901234567.5', column({ scale: 0 }))).toBe('12345678901234568');
  });

  it('значення, де вже бреше сам double, не псується округленням', () => {
    // `0.1 + 0.2` in double precision equals 0.30000000000000004.
    // Scale 2: the discarded part starts with 0 -> no round up -> 0.30 -> "0.3".
    expect(roundToScale('0.30000000000000004', column({ scale: 2 }))).toBe('0.3');
  });
});

describe('roundToScale: правило половини — від нуля, як на сервері', () => {
  it("від'ємна половина йде ВІД нуля, а не вгору", () => {
    // ⛔ `Math.round(-2.5)` = -2 (towards +∞); .NET with `AwayFromZero` = -3.
    // A one-digit mismatch would mean the client sends a number that the server
    // considers unrounded, and the paste is rejected where it should have passed.
    expect(roundToScale('-2.5', column({ scale: 0 }))).toBe('-3');
    expect(roundToScale('2.5', column({ scale: 0 }))).toBe('3');
  });

  it('половина на межі подвійної точності округлюється вгору', () => {
    // `1.005 * 100` in double precision gives 100.49999999999999, and that is why
    // the old implementation needed an EPSILON correction. The string path simply
    // sees the digits "005": the discarded part starts with 5 -> 1.01.
    expect(roundToScale('1.005', column({ scale: 2 }))).toBe('1.01');
  });

  it('перенос проходить крізь дев’ятки', () => {
    // 9.99 at scale 1: discarded "9" -> 9.9 + 0.1 = 10.0 -> "10".
    expect(roundToScale('9.99', column({ scale: 1 }))).toBe('10');
  });

  it("від'ємне, що округлюється в нуль, не дає −0", () => {
    // -0.4 at scale 0: |0.4| down -> 0. `decimal` has no negative zero.
    expect(roundToScale('-0.4', column({ scale: 0 }))).toBe('0');
  });

  it('звичайний зайвий знак із Excel', () => {
    // 12.3456 at scale 2: discarded "56" -> up -> 12.35.
    expect(roundToScale('12.3456', column({ scale: 2 }))).toBe('12.35');
  });
});

describe('roundToScale: експоненційний запис — ПІДТРИМАНО', () => {
  // ⚠ Decision: the exponent is expanded by shifting the decimal point (purely string-based),
  // not rejected. Reason: `parseNumber` (`clipboard.ts`) already accepts an exponent,
  // so `coerce` will turn such a cell into a number and send it.
  // Rejecting the rounding (`null`) would mean sending an UNrounded value
  // and getting `ECR-CELL-0422` exactly on the main input path - Excel
  // displays large and small numbers precisely in this notation.

  it('1e-17 при масштабі 16 стає нулем', () => {
    // 1e-17 = 0.00000000000000001 - the seventeenth digit. The discarded digit 1 < 5,
    // so sixteen digits give 0.0000000000000000, i.e. "0".
    expect(roundToScale('1e-17', column({ scale: 16 }))).toBe('0');
  });

  it('1.5E+3 — це 1500, тобто вже в масштабі', () => {
    // Expansion gives 1500 with no fractional part; at scale 0 there is
    // nothing to round - `null`, and the "rounded" mark is not set.
    expect(roundToScale('1.5E+3', column({ scale: 0 }))).toBeNull();
  });

  it('експонента з дробовим хвостом таки округлюється', () => {
    // 1.25e1 = 12.5; scale 0, half away from zero -> 13.
    expect(roundToScale('1.25e1', column({ scale: 0 }))).toBe('13');
  });

  it('показник поза межами double не приймається', () => {
    // ⚠ The limit is memory protection: expanding 1e+100000 would give a hundred thousand zeros.
    expect(roundToScale('1e+100000', column({ scale: 2 }))).toBeNull();
  });
});

describe('roundToScale: null означає «нічого не змінилося»', () => {
  it('значення вже в масштабі не округлюється і не позначається', () => {
    // ⛔ `null` is meaningful here: the mark is set ONLY on changed cells,
    // otherwise the "N values rounded" counter would show the whole table.
    expect(roundToScale('12.34', column({ scale: 2 }))).toBeNull();
  });

  it('хвостові нулі не рахуються за зайві знаки', () => {
    // Excel readily appends zeros to the column format. "12.3400" is the same
    // 12.34, and a "rounded" mark on it would be false.
    expect(roundToScale('12.3400', column({ scale: 2 }))).toBeNull();
  });

  it('колонка без масштабу не округлюється', () => {
    expect(roundToScale('12.3456', column({ scale: null }))).toBeNull();
  });

  it('нечислова колонка не округлюється', () => {
    expect(roundToScale('12.3456', column({ dataType: 'Text', scale: 2 }))).toBeNull();
  });
});

describe('roundToScale: нечисловий вхід', () => {
  it.each(['abc', '', '   ', '1.2.3', '1.2,3', 'NaN', 'Infinity', '1.', '.5', '--1', '0x10'])(
    '«%s» не число → null',
    (raw) => {
      expect(roundToScale(raw, column({ scale: 2 }))).toBeNull();
    },
  );

  it('самотня кома — це десятковий роздільник, а не сміття', () => {
    // ⛔ A deviation from the original specification (where the comma was in the "not a
    // number" list), and it is deliberate: `parseNumber` (`clipboard.ts:66`) already turns
    // "1,5678" into 1.5678, i.e. `coerce` considers such a cell a number and
    // sends it. If rounding did not recognize it, a sheet in uk-UA (comma is the
    // decimal separator) would get `ECR-CELL-0422` on every cell
    // with an extra digit - exactly the main-input-path breakage that
    // the rounding exists to prevent in the first place.
    expect(roundToScale('1,5678', column({ scale: 2 }))).toBe('1.57');
  });

  it('пробіли-роздільники розрядів не заважають', () => {
    // `parseNumber` discards them too (including non-breaking ones).
    expect(roundToScale('1 234.5678', column({ scale: 2 }))).toBe('1234.57');
  });
});
