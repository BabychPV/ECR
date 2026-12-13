import { describe, expect, it } from 'vitest';
import { defaultDryRunMonth, dryRunMonths } from '../TestReadPanel';

/** Пробне читання: місяці від «історії з» до поточного, не більше 12 (стеля сервера `dry-run`). */
describe('dryRunMonths', () => {
  const now = new Date(2026, 11, 12);

  it('історія з початку року — усі місяці року до поточного', () => {
    expect(dryRunMonths('2026-01-01', now)).toEqual({ fromMonth: '2026-01', toMonth: '2026-12' });
  });

  it('давня історія — лише 12 останніх місяців', () => {
    expect(dryRunMonths('2023-05-01', now)).toEqual({ fromMonth: '2026-01', toMonth: '2026-12' });
    expect(dryRunMonths('2023-05-01', new Date(2026, 2, 1))).toEqual({ fromMonth: '2025-04', toMonth: '2026-03' });
  });

  it('історія в майбутньому або без неї — поточний місяць', () => {
    expect(dryRunMonths('2027-02-01', now)).toEqual({ fromMonth: '2026-12', toMonth: '2026-12' });
    expect(dryRunMonths(null, now)).toEqual({ fromMonth: '2026-12', toMonth: '2026-12' });
  });
});

/** Типово — ОДИН місяць: останній закритий (але не раніше «історії з»); 12 місяців — лише явним вибором. */
describe('defaultDryRunMonth', () => {
  const now = new Date(2026, 11, 12);

  it('останній закритий місяць', () => {
    expect(defaultDryRunMonth('2023-05-01', now)).toBe('2026-11');
    expect(defaultDryRunMonth(null, now)).toBe('2026-11');
  });

  it('історія починається цього місяця — поточний місяць', () => {
    expect(defaultDryRunMonth('2026-12-01', now)).toBe('2026-12');
  });

  it('січень — грудень минулого року', () => {
    expect(defaultDryRunMonth(null, new Date(2027, 0, 5))).toBe('2026-12');
  });
});
