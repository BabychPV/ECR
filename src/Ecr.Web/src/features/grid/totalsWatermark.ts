import { scaledOf, unscale } from './gridTotals';

/**
 * doc-server-paging §4 (R5): server totals (`GET …/tables/{id}/totals`) plus the user's own saved edits, each counted
 * exactly once.
 *
 * The totals response carries `watermark`, the highest row version the server read. An own edit is kept as a delta
 * (`new − old` of the cell, decimal text) with the row version its PATCH returned. A delta whose version is at or below
 * the watermark of the totals on screen is already inside them and is dropped; a newer one is added. So an edit made
 * while a totals refetch is in flight is added to the old totals and dropped when the newer totals (which contain it)
 * land: never twice, never lost.
 */

/** Total of one column as the server sends it. */
export interface ServerColumnTotal {
  readonly sum: number | string;
  readonly count: number;
}

/** An own saved edit of one cell, waiting until server totals contain it. */
export interface TotalsDelta {
  readonly columnCode: string;
  /** `new − old` as decimal text (empty counts as 0). */
  readonly delta: string;
  /** +1 when the cell became filled, −1 when it became empty, 0 otherwise. */
  readonly countDelta: number;
  /** Row version returned by the PATCH (base64 of SQL `rowversion`). */
  readonly rowVersion: string;
}

/** A row version (base64 of 8 bytes, big-endian) as a number; unreadable → 0. */
export function versionOrder(rowVersion: string): bigint {
  let bytes: string;
  try {
    bytes = atob(rowVersion);
  } catch {
    return 0n;
  }
  let value = 0n;
  for (let i = 0; i < bytes.length; i++) value = (value << 8n) | BigInt(bytes.charCodeAt(i));
  return value;
}

/** Deltas the totals with `watermark` do NOT contain yet. */
export function pendingDeltas(deltas: readonly TotalsDelta[], watermark: string): TotalsDelta[] {
  const mark = versionOrder(watermark);
  return deltas.filter((d) => versionOrder(d.rowVersion) > mark);
}

/** Totals to show: server totals plus every delta newer than their watermark. Sums are decimal text. */
export function totalsWithDeltas(
  totals: Readonly<Record<string, ServerColumnTotal>>,
  watermark: string,
  deltas: readonly TotalsDelta[],
): Map<string, { sum: string; count: number }> {
  const pending = pendingDeltas(deltas, watermark);
  const codes = new Set([...Object.keys(totals), ...pending.map((d) => d.columnCode)]);
  const result = new Map<string, { sum: string; count: number }>();

  for (const code of codes) {
    const own = pending.filter((d) => d.columnCode === code);
    const base = totals[code];
    const parts = [String(base?.sum ?? '0'), ...own.map((d) => d.delta)];
    const scale = Math.max(...parts.map((p) => (p.includes('.') ? p.length - p.indexOf('.') - 1 : 0)));
    const sum = parts.reduce((acc, p) => acc + scaledOf(p, scale), 0n);
    const count = (base?.count ?? 0) + own.reduce((acc, d) => acc + d.countDelta, 0);
    if (count > 0) result.set(code, { sum: unscale(sum, scale), count });
  }

  return result;
}
