import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, distinctValues, type TableQuery } from '../tableQuery';

/**
 * R10 gate (doc-server-paging §2): the golden fixture `tests/fixtures/table-query-matrix.json` is run here against the
 * client engine and by xUnit (`TableQueryMatrixFixtureTests`) against its C# port, so tables up to one page (client) and
 * larger ones (server, `POST …/query`) filter and sort alike. Every case runs in both suites; a field neither suite
 * knows fails the schema check. Synthetic data only.
 */

interface FixtureTable {
  columns: Record<string, unknown>[];
  rows: Record<string, unknown>[];
  labels?: Record<string, Record<string, string>>;
}
interface FixtureCase {
  id: string;
  table: string;
  locale: string;
  query: TableQuery;
  expect: { order: string[]; matched: number; total: number; groups: Record<string, [number, number]>; dropped: string[] };
  distinct?: { col: string; limit: number; expect: { value: string; count: number }[]; totalDistinct: number };
}

const fixture = JSON.parse(
  readFileSync(path.resolve(__dirname, '../../../../../../tests/fixtures/table-query-matrix.json'), 'utf8'),
) as { version: number; tables: Record<string, FixtureTable>; cases: FixtureCase[] };

const Keys = {
  case: ['id', 'table', 'locale', 'query', 'expect', 'distinct'],
  table: ['columns', 'rows', 'labels'],
  column: ['code', 'dataType', 'scale', 'defaultValue', 'lookupRegistryDefId'],
  row: ['rowKey', 'rowKind', 'parentRowKey', 'cells', 'defaults'],
  filter: ['col', 'op', 'v', 'v2', 'vs'],
  expect: ['order', 'matched', 'total', 'groups', 'dropped'],
  distinct: ['col', 'limit', 'expect', 'totalDistinct'],
} as const;

function unknownKeys(value: object, allowed: readonly string[]): string[] {
  return Object.keys(value).filter((key) => !allowed.includes(key));
}

function sliceOf(table: FixtureTable): TableSliceDto {
  const columns = table.columns.map((column, k) => ({
    id: k + 1, ordinal: k, header: String(column.code), scale: null, defaultValue: null, lookupRegistryDefId: null, ...column,
  })) as unknown as ColumnDto[];
  const rows = table.rows.map((row, k) => ({
    ordinal: k, label: null, isOrphaned: false, rowVersion: 'v', parentRowKey: null, ...row,
  })) as unknown as RowDto[];
  return { columns, rows, periodKey: 202601, tableInstanceId: 1 } as unknown as TableSliceDto;
}

describe('table query golden fixture (R10: one semantics, two engines)', () => {
  it('has only fields both suites run, unique ids and no shrinkage', () => {
    expect(fixture.version).toBe(1);
    for (const [name, table] of Object.entries(fixture.tables)) {
      expect(unknownKeys(table, Keys.table), name).toEqual([]);
      for (const column of table.columns) expect(unknownKeys(column, Keys.column), name).toEqual([]);
      for (const row of table.rows) expect(unknownKeys(row, Keys.row), name).toEqual([]);
    }
    const ids = new Set<string>();
    for (const item of fixture.cases) {
      expect(ids.has(item.id), `duplicate ${item.id}`).toBe(false);
      ids.add(item.id);
      expect(unknownKeys(item, Keys.case), item.id).toEqual([]);
      expect(unknownKeys(item.expect, Keys.expect), item.id).toEqual([]);
      for (const filter of item.query.filters) expect(unknownKeys(filter, Keys.filter), item.id).toEqual([]);
      if (item.distinct !== undefined) expect(unknownKeys(item.distinct, Keys.distinct), item.id).toEqual([]);
    }
    expect(ids.size).toBeGreaterThanOrEqual(100);
  });

  it.each(fixture.cases.map((item) => [item.id, item] as const))('%s', (_id, item) => {
    const table = fixture.tables[item.table]!;
    const slice = sliceOf(table);
    const labelOf = (column: ColumnDto, value: string): string =>
      column.lookupRegistryDefId == null ? value : (table.labels?.[String(column.lookupRegistryDefId)]?.[value] ?? value);
    const result = applyQuery(slice, item.query, { locale: item.locale, labelOf });

    expect(result.order).toEqual(item.expect.order);
    expect(result.matched).toBe(item.expect.matched);
    expect(result.total).toBe(item.expect.total);
    expect(result.dropped).toEqual(item.expect.dropped);
    expect(Object.fromEntries([...result.groups].map(([key, g]) => [key, [g.shown, g.total]]))).toEqual(item.expect.groups);

    if (item.distinct !== undefined) {
      const column = slice.columns.find((x) => x.code === item.distinct!.col)!;
      // The server sends the first `limit` values; the local engine gives all of them in the same order, the filter editor shows the first ones.
      const values = distinctValues(slice, column);
      expect(values.slice(0, item.distinct.limit)).toEqual(item.distinct.expect);
      expect(values).toHaveLength(item.distinct.totalDistinct);
    }
  });
});
