import { scaledOf, totalOfUnits, unscale, type ColumnTotal, type UnitTotal } from './gridTotals';

/**
 * doc-server-paging §4 (R5): server totals (`GET …/tables/{id}/totals`) plus the user's own saved edits, each counted
 * exactly once.
 *
 * `watermark` is a promise of the server: every edit with a row version at or below it is in the sums, none above it is.
 * An own edit is kept as a delta (`new − old` of the cell, decimal text) with the row version its PATCH returned: newer
 * than the watermark - added, at or below it - dropped.
 *
 * No watermark - the totals are NOT settled (the table kept changing, or another transaction was open, during the read):
 * nobody knows which edits are inside. Rule: such totals never replace settled ones (those plus the deltas stay on
 * screen), they are shown without deltas only when there is nothing better, and the totals are asked for again.
 *
 * Deltas are for ENTERED cells only. A recalculated column changes without a new row version; it comes with the refetch at
 * the end of the recalculation.
 */

/** Total of one column as the server sends it. */
export interface ServerColumnTotal {
  readonly sum: number | string;
  readonly count: number;
  /** E06: the same by the units of the rows; absent - no row of the column has a unit of its own. */
  readonly units?: readonly { readonly unitId: number | null; readonly sum: number | string; readonly count: number }[] | null;
}

const UnitMark = '\u0000';

/** What a sum of the rows of one unit is kept under: the deltas and the watermark work with it as with a column. */
export const unitKey = (columnCode: string, unitId: number | null): string => (unitId === null ? columnCode : `${columnCode}${UnitMark}${String(unitId)}`);

/** The columns of an answer, a column with units as one entry for each of them. */
export function splitByUnit(columns: ServerTotals['columns']): Record<string, ServerColumnTotal> {
  return Object.fromEntries(
    Object.entries(columns).flatMap(([code, total]): [string, ServerColumnTotal][] =>
      total.units == null ? [[code, total]] : total.units.map((unit) => [unitKey(code, unit.unitId), unit]),
    ),
  );
}

/** Back to one total for each column. */
export function joinUnits(sums: ReadonlyMap<string, { readonly sum: string; readonly count: number }>): Map<string, ColumnTotal> {
  const units = new Map<string, UnitTotal[]>();
  for (const [key, { sum, count }] of sums) {
    const [code = key, unitId] = key.split(UnitMark);
    const known = units.get(code) ?? [];
    units.set(code, [...known, { unitId: unitId === undefined ? null : Number(unitId), sum, count }]);
  }

  return new Map([...units].flatMap(([code, of]) => {
    const total = totalOfUnits(of);

    return total === null ? [] : [[code, total] as const];
  }));
}

/** An own saved edit of one cell, waiting until server totals contain it. */
export interface TotalsDelta {
  /** The column, or `unitKey` of it and the unit of the row. */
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

/** A totals response; no `watermark` - not settled. */
export interface ServerTotals {
  readonly columns: Readonly<Record<string, ServerColumnTotal>>;
  readonly watermark?: string | null;
}

/** Whether the server knows which edits are in these totals; `false` - ask again. */
export function isSettled(totals: ServerTotals): boolean {
  return typeof totals.watermark === 'string';
}

/** Which totals to keep when a response lands: not settled ones never replace settled ones, nor older ones newer ones. */
export function nextTotals<T extends ServerTotals>(shown: T | undefined, incoming: T): T {
  if (shown === undefined || !isSettled(shown)) return incoming;
  if (!isSettled(incoming)) return shown;
  return versionOrder(incoming.watermark ?? '') < versionOrder(shown.watermark ?? '') ? shown : incoming;
}

/** Deltas the totals with `watermark` do NOT contain yet; not settled totals take none. */
export function pendingDeltas(
  deltas: readonly TotalsDelta[],
  watermark: string | null | undefined,
): TotalsDelta[] {
  if (typeof watermark !== 'string') return [];
  const mark = versionOrder(watermark);
  return deltas.filter((d) => versionOrder(d.rowVersion) > mark);
}

/** Totals to show: server totals plus every delta newer than their watermark. Sums are decimal text. */
export function totalsWithDeltas(
  totals: Readonly<Record<string, ServerColumnTotal>>,
  watermark: string | null | undefined,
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
