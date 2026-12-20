import { describe, it, expect } from 'vitest';
import { decimalDelta } from '@/features/audit/changeDelta';

/** UI-38: Δ is computed from storage strings (`decimal(34,16)`), without losing digits through `Number`. */
describe('decimalDelta', () => {
  it.each([
    ['53.1771000000000000', '54.2000000000000000', '1.0229'],
    ['54.2', '53.1771', '-1.0229'],
    ['10', '10.0000000000000000', '0'],
    ['-1.5', '1.5', '3'],
    ['0', '0.0000000000000001', '0.0000000000000001'],
    // ⛔ Through `Number` this would give 0.0000001 with a tail of error or 0 — digits past the 17th significant one.
    ['12345678901234567.1234567', '12345678901234567.1234568', '0.0000001'],
    ['1200.5', '200.5', '-1000'],
  ])('%s → %s = %s', (was, now, delta) => {
    expect(decimalDelta(was, now)).toBe(delta);
  });

  it.each([
    [null, '1'],
    ['1', null],
    ['abc', '1'],
    ['1', '1e5'],
  ])('не число або немає значення (%s → %s) — Δ немає', (was, now) => {
    expect(decimalDelta(was, now)).toBeNull();
  });
});
