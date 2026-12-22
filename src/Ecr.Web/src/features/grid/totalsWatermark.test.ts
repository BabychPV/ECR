import { describe, expect, it } from 'vitest';
import {
  isSettled,
  nextTotals,
  pendingDeltas,
  totalsWithDeltas,
  versionOrder,
  type ServerTotals,
  type TotalsDelta,
} from './totalsWatermark';

/** Base64 of an 8-byte big-endian row version. */
function version(n: number): string {
  const bytes = new Uint8Array(8);
  new DataView(bytes.buffer).setBigUint64(0, BigInt(n));
  return btoa(String.fromCharCode(...bytes));
}

describe('totalsWatermark (doc-server-paging R5)', () => {
  it('orders row versions as 8-byte big-endian numbers', () => {
    expect(versionOrder(version(255))).toBeLessThan(versionOrder(version(256)));
    expect(versionOrder('not base64 !')).toBe(0n);
  });

  it('counts an edit made while a totals refetch is in flight exactly once', () => {
    // Totals A were read at watermark 10; the user edits C2 (+2.5), the PATCH returns version 11; a refetch is in flight.
    const edit: TotalsDelta = { columnCode: 'C2', delta: '2.5', countDelta: 0, rowVersion: version(11) };
    const a = { totals: { C2: { sum: 100, count: 4 } }, watermark: version(10) };

    // While only A is on screen, the edit is added once.
    expect(totalsWithDeltas(a.totals, a.watermark, [edit]).get('C2')).toEqual({ sum: '102.5', count: 4 });

    // The in-flight response B was read BEFORE the edit committed (watermark 10): still added once, not lost.
    const b = { totals: { C2: { sum: 100, count: 4 } }, watermark: version(10) };
    expect(totalsWithDeltas(b.totals, b.watermark, [edit]).get('C2')).toEqual({ sum: '102.5', count: 4 });

    // Response C already contains the edit (watermark 11): the delta is dropped, not added a second time.
    const c = { totals: { C2: { sum: '102.5', count: 4 } }, watermark: version(11) };
    expect(pendingDeltas([edit], c.watermark)).toEqual([]);
    expect(totalsWithDeltas(c.totals, c.watermark, [edit]).get('C2')).toEqual({ sum: '102.5', count: 4 });
  });

  it('adds a column that only own edits filled and drops a column they emptied', () => {
    const filled: TotalsDelta = { columnCode: 'C3', delta: '7', countDelta: 1, rowVersion: version(5) };
    const emptied: TotalsDelta = { columnCode: 'C4', delta: '-3', countDelta: -1, rowVersion: version(5) };
    const shown = totalsWithDeltas({ C4: { sum: 3, count: 1 } }, version(4), [filled, emptied]);
    expect(shown.get('C3')).toEqual({ sum: '7', count: 1 });
    expect(shown.has('C4')).toBe(false);
  });

  it('keeps settled totals plus the own edit when the refetch comes back not settled', () => {
    const edit: TotalsDelta = { columnCode: 'C2', delta: '2.5', countDelta: 0, rowVersion: version(11) };
    const settled: ServerTotals = { columns: { C2: { sum: 100, count: 4 } }, watermark: version(10) };
    // Read while another transaction was open: nobody knows whether the edit is inside (here it is).
    const unsettled: ServerTotals = { columns: { C2: { sum: '102.5', count: 4 } }, watermark: null };

    const shown = nextTotals(settled, unsettled);
    expect(shown).toBe(settled);
    expect(isSettled(unsettled)).toBe(false);
    expect(totalsWithDeltas(shown.columns, shown.watermark, [edit]).get('C2')).toEqual({ sum: '102.5', count: 4 });

    // Nothing better on screen: shown as they are, without the delta; the next settled response replaces them.
    expect(nextTotals(undefined, unsettled)).toBe(unsettled);
    expect(totalsWithDeltas(unsettled.columns, unsettled.watermark, [edit]).get('C2')).toEqual({ sum: '102.5', count: 4 });
    const later: ServerTotals = { columns: { C2: { sum: '102.5', count: 4 } }, watermark: version(12) };
    expect(nextTotals(unsettled, later)).toBe(later);
  });

  it('never goes back to an older settled response that lands late', () => {
    const newer = { columns: { C2: { sum: 5, count: 1 } }, watermark: version(20) };
    const older = { columns: { C2: { sum: 4, count: 1 } }, watermark: version(19) };
    expect(nextTotals(newer, older)).toBe(newer);
    expect(nextTotals(older, newer)).toBe(newer);
  });
});
