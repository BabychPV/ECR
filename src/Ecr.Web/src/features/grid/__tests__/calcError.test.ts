import { describe, it, expect } from 'vitest';
import { calcErrorCause, calcErrorHint, calcErrorOf, type CellCalcError } from '@/features/grid/calcError';

/**
 * ✎ C-1 (D-475): formula error marker in the grid - state from `slice.calcErrors`, reason and time in words.
 *
 * ⚠ The catalog is not loaded in tests - `t` returns the marked key `⟦key⟧`.
 */

const Since = '2026-11-11T10:00:00Z';

describe('calcError (C-1)', () => {
  it('стан комірки береться за ключем «рядок:колонка»; немає — null', () => {
    const error: CellCalcError = { kind: 'Error', errorCode: '#DIV/0', since: Since, source: null };
    const slice = { calcErrors: { 'R1:C': error } };

    expect(calcErrorOf(slice, 'R1', 'C')).toBe(error);
    expect(calcErrorOf(slice, 'R1', 'D')).toBeNull();
    expect(calcErrorOf({ calcErrors: null }, 'R1', 'C')).toBeNull();
  });

  it('причина — за кодом, невідомий код — загальна з кодом', () => {
    expect(calcErrorCause('#DIV/0')).toBe('⟦grid.calcError.cause.divideByZero⟧');
    expect(calcErrorCause('#REF')).toBe('⟦grid.calcError.cause.badReference⟧');
    expect(calcErrorCause('#BUDGET')).toBe('⟦grid.calcError.cause.budget⟧');
    expect(calcErrorCause('#FORMULA')).toBe('⟦grid.calcError.cause.unreadable⟧');
    expect(calcErrorCause('#XYZ')).toContain('grid.calcError.cause.other');
  });

  it('F159: a search that found nothing names the registry and the value; without them the text of before', () => {
    const error: CellCalcError = { kind: 'Error', errorCode: '#N/A', since: Since, source: null };
    const found = { ...error, miss: { registry: 'Streams', value: 'Gas B' } };

    expect(calcErrorHint(found)).toContain('grid.calcError.cause.notFoundInRegistry (registry=Streams, value=Gas B)');
    expect(calcErrorHint({ ...error, miss: null })).toContain('grid.calcError.cause.notAvailable');
    expect(calcErrorHint(error)).toContain('grid.calcError.cause.notAvailable');
  });

  it('власна помилка, «не оновлено» з джерелом і з закритим джерелом — різні підказки', () => {
    expect(calcErrorHint({ kind: 'Error', errorCode: '#DIV/0', since: Since, source: null })).toContain(
      'grid.calcError.error',
    );
    expect(
      calcErrorHint({
        kind: 'Blocked',
        errorCode: '#DIV/0',
        since: Since,
        source: { tableCode: 'T', rowKey: 'R1', columnCode: 'C', periodKey: null },
      }),
    ).toContain('grid.calcError.blocked (source=T · C (R1)');
    expect(calcErrorHint({ kind: 'Blocked', errorCode: '#DIV/0', since: Since, source: null })).toContain(
      'grid.calcError.blockedHidden',
    );
  });

  it('a mark of an approved month names the changed cell with its month and is never called an error', () => {
    const mark: CellCalcError = {
      kind: 'Blocked',
      errorCode: '#APPROVED',
      since: Since,
      source: { tableCode: 'T', rowKey: 'R1', columnCode: 'M10', periodKey: 202610 },
    };
    const hint = calcErrorHint(mark);
    expect(hint).toContain('grid.calcError.approved (');
    expect(hint).toMatch(/source=T · M10 \(R1\) · .*2026/);
    expect(calcErrorHint({ ...mark, source: null })).toContain('grid.calcError.approvedHidden');
  });

  it('a number all months share has a text of its own: every approved month has to be returned', () => {
    const shared: CellCalcError = { kind: 'Blocked', errorCode: '#YEARAPPROVED', since: Since, source: null };
    expect(calcErrorHint(shared)).toContain('grid.calcError.yearNumber (');
  });

  it('a cell that had no number at the approval is not called approved', () => {
    const empty: CellCalcError = { kind: 'Blocked', errorCode: '#NOTCALCULATED', since: Since, source: null };
    expect(calcErrorHint(empty)).toContain('grid.calcError.notCalculated (');
  });
});
