import { describe, expect, it } from 'vitest';
import { MaxSignificantDigits, numericInputProblem } from '../numericInput';

/**
 * ✎ fx-doc-workflow-ux AC-2 (tester A-07): non-numeric input in a numeric cell is rejected BEFORE the PATCH.
 * Mutation (locally): remove the digits / range branch in
numericInputProblem - the corresponding rows go red.
 */
describe('numericInputProblem', () => {
  it.each(['abc', '1.2.3', '=1+1', '12abc', '--5', '1 2'])('«%s» — не число', (raw) => {
    expect(numericInputProblem(raw)).toBe('format');
  });

  it('1e400 — число поза діапазоном, а не «не число»', () => {
    expect(numericInputProblem('1e400')).toBe('range');
    expect(numericInputProblem('-1e999')).toBe('range');
  });

  it('понад 15 значущих цифр — відмова; рівно 15 і нулі розрядів — ні', () => {
    expect(numericInputProblem('12345678901234567890')).toBe('digits');
    expect(numericInputProblem('1234567.12345678901')).toBe('digits');
    expect(MaxSignificantDigits).toBe(15);
    expect(numericInputProblem('123456789012345')).toBeNull();
    expect(numericInputProblem('1000000000000000000')).toBeNull();
  });

  it('звичайні числа проходять: десяткова кома, розряди, знак, порожнє (очистити комірку)', () => {
    for (const raw of ['0', '12', '-7.5', '+3', '12,5', '1 000', '0,125', '2.5e3', '']) {
      expect(numericInputProblem(raw)).toBeNull();
    }
  });
});