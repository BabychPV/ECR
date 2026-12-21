import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, isDataRow, type TableQuery } from '../tableQuery';

/**
 * fx-table-filter-nested-groups: the slice carries `parentRowKey` (template `RowDef.ParentRowDefId`), so groups nest
 * (Group -> Group -> Item). Synthetic data only: keys and values are generated, no template codes.
 * Reference = a naive walk up the parent chain of every data row.
 */

const Columns = [
  { code: 'N', dataType: 'Decimal', id: 1, ordinal: 1, header: 'N', scale: 2 },
  { code: 'S', dataType: 'String', id: 2, ordinal: 2, header: 'S' },
] as unknown as ColumnDto[];

function slice(rows: RowDto[]): TableSliceDto {
  return { columns: Columns, rows, periodKey: 202601, tableInstanceId: 1 } as unknown as TableSliceDto;
}

function row(rowKey: string, rowKind: string, parentRowKey: string | null, n?: number): RowDto {
  return {
    rowKey, rowKind, parentRowKey, ordinal: 0, label: null, isOrphaned: false, rowVersion: 'v',
    cells: n === undefined ? {} : { N: String(n), S: `t${n}` },
  } as unknown as RowDto;
}

/** Template tree in slice (DFS) order: `depth` levels of groups, `fan` groups per level, `items` data rows per group, a Balance closing every group. */
function nested(depth: number, fan: number, items: number, seed: number): RowDto[] {
  let s = seed;
  const r = (): number => ((s = (s * 1664525 + 1013904223) % 4294967296) / 4294967296);
  const rows: RowDto[] = [];
  let seq = 0;
  const level = (parent: string | null, d: number): void => {
    for (let g = 0; g < fan; g++) {
      const key = `g${seq++}`;
      rows.push(row(key, 'Group', parent));
      for (let i = 0; i < items; i++) rows.push(row(`i${seq++}`, 'Item', key, Math.floor(r() * 100)));
      if (d + 1 < depth) level(key, d + 1);
      rows.push(row(`b${seq++}`, 'Balance', key));
    }
  };
  level(null, 0);
  return rows;
}

/** Reference "k of n": data rows of every group's subtree, by walking the declared parent chain. */
function referenceCounts(rows: RowDto[], test: (row: RowDto) => boolean): Map<string, { shown: number; total: number }> {
  const byKey = new Map(rows.map((item) => [item.rowKey, item]));
  const counts = new Map<string, { shown: number; total: number }>();
  for (const item of rows) if (!isDataRow(item)) counts.set(item.rowKey, { shown: 0, total: 0 });
  for (const item of rows) {
    if (!isDataRow(item)) continue;
    for (let up = item.parentRowKey ?? null; up !== null; up = byKey.get(up)?.parentRowKey ?? null) {
      const c = counts.get(up)!;
      c.total++;
      if (test(item)) c.shown++;
    }
  }
  for (const item of rows) if (item.rowKind !== 'Group') counts.delete(item.rowKey);
  return counts;
}

const ge = (v: number): TableQuery => ({ filters: [{ col: 'N', op: 'ge', v: String(v) }], sort: [] });

describe('tableQuery tree: Group -> Group -> Item (AC-1, AC-U)', () => {
  const depth2 = (): RowDto[] => [
    row('g1', 'Group', null),
    row('g1a', 'Group', 'g1'), row('x1', 'Item', 'g1a', 1), row('x2', 'Item', 'g1a', 2),
    row('g1b', 'Group', 'g1'), row('x3', 'Item', 'g1b', 30), row('x4', 'Item', 'g1b', 4), row('b1b', 'Balance', 'g1b'),
    row('b1', 'Balance', 'g1'),
    row('g2', 'Group', null), row('x5', 'Item', 'g2', 5),
  ];

  it('depth 2: an outer group stays while a nested descendant matches; k of n counts the whole subtree', () => {
    const r = applyQuery(slice(depth2()), ge(10));
    expect(r.order).toEqual(['g1', 'g1b', 'x3', 'b1b', 'b1']);
    expect(r.groups.get('g1')).toEqual({ shown: 1, total: 4 });
    expect(r.groups.get('g1a')).toEqual({ shown: 0, total: 2 });
    expect(r.groups.get('g1b')).toEqual({ shown: 1, total: 2 });
    expect(r.groups.get('g2')).toEqual({ shown: 0, total: 1 });
    expect([r.matched, r.total]).toEqual([1, 5]);
  });

  it('depth 3: k of n per level equals the reference walk, hidden groups are exactly those with 0 of n > 0', () => {
    const rows = nested(3, 3, 4, 7);
    for (const threshold of [0, 25, 50, 90, 101]) {
      const r = applyQuery(slice(rows), ge(threshold));
      const reference = referenceCounts(rows, (item) => Number(item.cells['N']) >= threshold);
      expect(new Map(r.groups)).toEqual(reference);
      const shownGroups = new Set(r.order.filter((key) => key.startsWith('g')));
      for (const [key, count] of reference) expect(shownGroups.has(key)).toBe(count.total === 0 || count.shown > 0);
      // A shown row always comes after its shown parent.
      const at = new Map(r.order.map((key, i) => [key, i]));
      for (const key of r.order) {
        const parent = rows.find((item) => item.rowKey === key)!.parentRowKey;
        if (parent != null) expect(at.get(parent)!).toBeLessThan(at.get(key)!);
      }
    }
  });

  it('sorting reorders data rows only among siblings; nested groups and Balance keep their places', () => {
    const rows = [
      row('g', 'Group', null), row('a', 'Item', 'g', 3), row('b', 'Item', 'g', 1),
      row('h', 'Group', 'g'), row('c', 'Item', 'h', 9), row('d', 'Item', 'h', 2), row('bh', 'Balance', 'h'),
      row('bg', 'Balance', 'g'), row('e', 'Item', 'g', 0),
    ];
    const r = applyQuery(slice(rows), { filters: [], sort: [{ col: 'N', dir: 'asc' }] });
    expect(r.order).toEqual(['g', 'e', 'b', 'h', 'd', 'c', 'bh', 'bg', 'a']);
  });

  it('depth 3 sort: every sibling run of data rows is sorted and keeps its parent', () => {
    const rows = nested(3, 2, 5, 11);
    const r = applyQuery(slice(rows), { filters: [], sort: [{ col: 'N', dir: 'desc' }] });
    const byKey = new Map(rows.map((item) => [item.rowKey, item]));
    expect([...r.order].sort()).toEqual(rows.map((item) => item.rowKey).sort());
    // Structural rows keep their slice order.
    expect(r.order.filter((key) => !isDataRow(byKey.get(key)!))).toEqual(rows.filter((item) => !isDataRow(item)).map((item) => item.rowKey));
    // Consecutive data rows of the output share a parent (no row jumps to another group) and are in descending order.
    for (let i = 1; i < r.order.length; i++) {
      const prev = byKey.get(r.order[i - 1]!)!;
      const cur = byKey.get(r.order[i]!)!;
      if (!isDataRow(prev) || !isDataRow(cur)) continue;
      expect(cur.parentRowKey).toBe(prev.parentRowKey);
      expect(Number(cur.cells['N'])).toBeLessThanOrEqual(Number(prev.cells['N']));
    }
  });

  it('a row without parentRowKey (user-added) joins the group above it; unknown or cyclic parents fall back to row order', () => {
    const rows = [
      row('g', 'Group', null), row('h', 'Group', 'g'), row('a', 'Item', 'h', 50),
      row('dyn', 'Item', null, 60), row('lost', 'Item', 'nowhere', 70),
      row('c1', 'Group', 'c2'), row('c2', 'Group', 'c1'), row('z', 'Item', 'c2', 1),
    ];
    const r = applyQuery(slice(rows), ge(40));
    expect(r.order).toEqual(['g', 'h', 'a', 'dyn', 'lost', 'c1']); // c1: no data rows, stays like any empty group
    expect(r.groups.get('h')).toEqual({ shown: 3, total: 3 });
    expect(r.groups.get('c1')).toEqual({ shown: 0, total: 0 });
    expect(r.groups.get('c2')).toEqual({ shown: 0, total: 1 });
  });
});

describe('tableQuery tree: fallback and immutability (AC-U, AC-D)', () => {
  it('a flat (depth 1) tree gives the same result with and without parentRowKey', () => {
    const tree = nested(1, 6, 7, 5);
    const flat = tree.map((item) => ({ ...item, parentRowKey: undefined }) as unknown as RowDto);
    const queries: TableQuery[] = [
      ge(30), ge(99), { filters: [], sort: [{ col: 'N', dir: 'desc' }] },
      { filters: [{ col: 'S', op: 'contains', v: '1' }], sort: [{ col: 'S', dir: 'asc' }] },
    ];
    for (const query of queries) {
      const a = applyQuery(slice(tree), query);
      const b = applyQuery(slice(flat), query);
      expect(a.order).toEqual(b.order);
      expect(new Map(a.groups)).toEqual(new Map(b.groups));
      expect([a.matched, a.total]).toEqual([b.matched, b.total]);
    }
  });

  it('the stored slice is not mutated (rows, order, parentRowKey)', () => {
    const data = slice(nested(3, 3, 3, 9));
    const before = JSON.stringify(data);
    Object.freeze(data.rows);
    for (const item of data.rows) Object.freeze(item);
    applyQuery(data, { filters: [{ col: 'N', op: 'gt', v: '20' }], sort: [{ col: 'N', dir: 'desc' }] });
    expect(JSON.stringify(data)).toBe(before);
  });
});
