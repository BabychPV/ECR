import { describe, it, expect } from 'vitest';
import { auditValueText } from '@/features/audit/auditValue';
import { formatDecimal } from '@/shared/format';

/**
 * Audit journal and sheet journal values — by the column display rule, not in the storage format
 * (`aud.CellChange` stores the number with scale `decimal(34,16)`: «437.6311000000000000»).
 *
 * ⛔ Mutation: return `return value` for numeric types — «trailing zeros removed» goes red.
 */
describe('auditValueText', () => {
  it('Decimal: хвостові нулі сховища прибрані, значущі знаки — ні (масштаб 4, 2, 0)', () => {
    expect(auditValueText('437.6311000000000000', 'Decimal')).toBe('437.6311');
    expect(auditValueText('12.5000000000000000', 'Decimal')).toBe('12.5');
    expect(auditValueText('7.0000000000000000', 'Decimal')).toBe('7');
    expect(auditValueText('0.1200', 'Decimal')).toBe('0.12');
  });

  it('розряди — за локаллю інтерфейсу (en: кома; ru/kz: нерозривний пробіл)', () => {
    expect(auditValueText('1234567.8900000000000000', 'Decimal')).toBe('1,234,567.89');
    expect(formatDecimal('1234567.8900000000000000', 'ru')).toMatch(/^1\s234\s567,89$/u);
    expect(formatDecimal('1234567.8900000000000000', 'kz')).toMatch(/^1\s234\s567,89$/u);
  });

  it('Int, Formula і Calculated форматуються як число', () => {
    expect(auditValueText('1000', 'Int')).toBe('1,000');
    expect(auditValueText('3.1400000000000000', 'Formula')).toBe('3.14');
    // The column scale — the lower bound of digits (like the grid's cellDisplay); a longer fraction is not truncated.
    expect(auditValueText('7.0000000000000000', 'Decimal', 3)).toBe('7.000');
    expect(auditValueText('1.23456', 'Decimal', 2)).toBe('1.23456');
    expect(auditValueText('7.5', 'Decimal', null)).toBe('7.5');
    expect(auditValueText('2.5000000000000000', 'Calculated')).toBe('2.5');
  });

  it('порожнє/нуль-значення: null — тире, порожній рядок лишається порожнім', () => {
    expect(auditValueText(null, 'Decimal')).toBe('—');
    expect(auditValueText(undefined, 'Decimal')).toBe('—');
    expect(auditValueText('', 'Decimal')).toBe('');
  });

  it('нечислова колонка не чіпається: рядок, довідник, невідомий тип', () => {
    expect(auditValueText('12.5000', 'String')).toBe('12.5000');
    expect(auditValueText('Power Pack OSRG/01/069', 'Lookup')).toBe('Power Pack OSRG/01/069');
    expect(auditValueText('000123', null)).toBe('000123');
  });

  it('нерозібране в числовій колонці показується як є (журнал — доказ)', () => {
    expect(auditValueText('n/a', 'Decimal')).toBe('n/a');
  });

  it('дата — за правилом показу дати, а не ISO сховища', () => {
    expect(auditValueText('2026-03-04T00:00:00', 'Date')).not.toBe('2026-03-04T00:00:00');
    expect(auditValueText('not a date', 'Date')).toBe('not a date');
  });
});

// ✎ DOCUX (UI review 27.11): the journal showed a reference cell as a raw id («— → 37» for Type of fuel = Diesel).
describe('auditValueText: довідникова колонка', () => {
  it('назва запису від сервера замість id; без назви (запис видалено) — id як є', () => {
    expect(auditValueText('37', 'Lookup', null, { values: { en: 'Diesel' } })).toBe('Diesel');
    expect(auditValueText('37', 'Lookup', null, null)).toBe('37');
    expect(auditValueText(null, 'Lookup', null, { values: { en: 'Diesel' } })).toBe('—');
  });
});
