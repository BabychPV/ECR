import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, filterKindOf, operatorsFor, type FilterOp, type QueryFilter, type TableQuery } from '../tableQuery';

/**
 * AC-U (integ-table-filter-sort): a template built here, not taken from any real one. Every `CellDataType` (0-8),
 * Fixed / Dynamic / Mixed rows, Group and Balance rows under a parent group, a block of monthly columns and a copy
 * sheet. Operators and results must depend only on `ColumnDto.dataType` and `RowDto.rowKind` - never on codes,
 * headers, row keys, labels or the table instance.
 */

const DataTypes = ['String', 'Int', 'Decimal', 'Bool', 'Date', 'Lookup', 'Formula', 'Unit', 'Calculated'] as const;
type DataType = (typeof DataTypes)[number];

const Expected: Record<DataType, readonly FilterOp[]> = {
  String: ['contains', 'equals', 'startsWith', 'empty', 'notEmpty'],
  Int: ['eq', 'ne', 'lt', 'le', 'gt', 'ge', 'between', 'empty', 'notEmpty'],
  Decimal: ['eq', 'ne', 'lt', 'le', 'gt', 'ge', 'between', 'empty', 'notEmpty'],
  Bool: ['in', 'empty', 'notEmpty'],
  Date: ['between', 'inPeriod', 'empty', 'notEmpty'],
  Lookup: ['in', 'empty', 'notEmpty'],
  // Formula without a numeric sample is text; with one - number (covered below).
  Formula: ['contains', 'equals', 'startsWith', 'empty', 'notEmpty'],
  Unit: ['in', 'empty', 'notEmpty'],
  Calculated: ['eq', 'ne', 'lt', 'le', 'gt', 'ge', 'between', 'empty', 'notEmpty'],
};

/** A sample value per type and a filter that keeps rows whose value index is odd. */
function valueOf(type: DataType, i: number): string {
  switch (type) {
    case 'String': case 'Formula': return i % 2 === 1 ? `odd ${i}` : `even ${i}`;
    case 'Int': case 'Decimal': case 'Calculated': return String(i % 2 === 1 ? 100 + i : i);
    case 'Bool': return i % 2 === 1 ? 'true' : 'false';
    case 'Date': return i % 2 === 1 ? `2026-05-${String(1 + (i % 28)).padStart(2, '0')}` : '2026-01-10';
    case 'Lookup': case 'Unit': return i % 2 === 1 ? '7' : '3';
  }
}

function oddFilter(col: string, type: DataType): QueryFilter {
  switch (type) {
    case 'String': case 'Formula': return { col, op: 'startsWith', v: 'ODD' };
    case 'Int': case 'Decimal': case 'Calculated': return { col, op: 'ge', v: '100' };
    case 'Bool': return { col, op: 'in', vs: ['true'] };
    case 'Date': return { col, op: 'inPeriod', v: '202605' };
    case 'Lookup': case 'Unit': return { col, op: 'in', vs: ['7'] };
  }
}

const Modes = ['Fixed', 'Dynamic', 'Mixed'] as const;
type Mode = (typeof Modes)[number];

interface Layout {
  readonly columns: ColumnDto[];
  readonly slice: TableSliceDto;
  /** Column code that carries the tested type (a month column in the monthly layout). */
  readonly target: string;
}

/** Codes, headers and row keys are random-looking on purpose: nothing may depend on them. */
function build(type: DataType, mode: Mode, monthly: boolean, copy: boolean, salt: string): Layout {
  const columns: ColumnDto[] = [];
  const add = (dataType: string, extra: Partial<ColumnDto> = {}): string => {
    const code = `${salt}${columns.length}x`;
    columns.push({
      code, dataType, defaultValue: null, displayFormat: null, header: `${salt} header ${columns.length}`, id: columns.length + 1,
      isReadOnly: false, isRequired: false, isRequiredByMethodology: false, ordinal: columns.length, unitId: null, unitSymbol: null,
      lookupRegistryDefId: dataType === 'Lookup' ? 9 : null, ...extra,
    } as ColumnDto);
    return code;
  };
  add('String');
  let target = '';
  if (monthly) {
    for (let m = 1; m <= 12; m++) {
      const code = add(type, { headerGroupId: 1 });
      if (m === 5) target = code;
    }
  } else {
    target = add(type);
  }

  const rows: RowDto[] = [];
  let item = 0;
  const push = (rowKind: string, fixed: boolean): void => {
    const n = rows.length;
    const cells: Record<string, unknown> = {};
    if (rowKind === 'Item') {
      for (const c of columns.slice(1)) cells[c.code] = valueOf(type, item);
      item++;
    }
    rows.push({
      rowKey: fixed ? `${salt}R${n}` : `${salt}-${(n * 2654435761 % 4294967296).toString(16)}`,
      rowKind, ordinal: n, label: fixed ? `${salt} row ${n}` : null, isOrphaned: false, rowVersion: 'v', cells,
    } as RowDto);
  };
  for (let g = 0; g < 3; g++) {
    push('Group', true);
    for (let k = 0; k < 6; k++) {
      const fixed = mode === 'Fixed' || (mode === 'Mixed' && k < 3);
      push('Item', fixed);
    }
    push('Balance', true);
  }

  return {
    columns,
    target,
    slice: { columns, rows, periodKey: 202605, tableInstanceId: copy ? 2 : 1 } as unknown as TableSliceDto,
  };
}

/** Result with keys replaced by row positions, so two layouts with different keys can be compared. */
function shape(layout: Layout, query: TableQuery): string[] {
  const index = new Map(layout.slice.rows.map((row, i) => [row.rowKey, `${row.rowKind}@${i}`]));
  return applyQuery(layout.slice, query).order.map((key) => index.get(key)!);
}

const Matrix = DataTypes.flatMap((type) =>
  Modes.flatMap((mode) => [false, true].flatMap((monthly) => [false, true].map((copy) => ({ type, mode, monthly, copy })))));

describe('tableQuery matrix: operators and results depend only on DataType / RowKind (AC-U)', () => {
  it.each(DataTypes)('operators of %s come from its data type', (type) => {
    const column = { code: 'any', dataType: type } as ColumnDto;
    expect(operatorsFor(filterKindOf(column))).toEqual(Expected[type]);
  });

  it('Formula with numeric values gets number operators', () => {
    expect(operatorsFor(filterKindOf({ code: 'f', dataType: 'Formula' } as ColumnDto, ['1', '2,5']))).toEqual(Expected.Decimal);
  });

  it.each(Matrix.map((m) => [`${m.type} ${m.mode}${m.monthly ? ' monthly' : ''}${m.copy ? ' copy-sheet' : ''}`, m] as const))(
    '%s: filter keeps matching rows under their group, Balance stays, sort reorders siblings only',
    (_name, m) => {
      const layout = build(m.type, m.mode, m.monthly, m.copy, 'a');
      const other = build(m.type, m.mode, m.monthly, m.copy, 'zq');
      const filter = { ...oddFilter(layout.target, m.type) };
      const result = applyQuery(layout.slice, { filters: [filter], sort: [] });

      // 3 groups x 6 items, half of them odd.
      expect(result.total).toBe(18);
      expect(result.matched).toBe(9);
      for (const [, g] of result.groups) expect(g).toEqual({ shown: 3, total: 6 });
      const kinds = result.order.map((key) => layout.slice.rows.find((row) => row.rowKey === key)!.rowKind);
      expect(kinds.filter((k) => k === 'Group')).toHaveLength(3);
      expect(kinds.filter((k) => k === 'Balance')).toHaveLength(3);

      // Same template shape with other codes, headers and keys: same result.
      const otherFilter = { ...oddFilter(other.target, m.type) };
      expect(shape(other, { filters: [otherFilter], sort: [] })).toEqual(shape(layout, { filters: [filter], sort: [] }));

      // Sorting keeps Group/Balance in place and moves items only within their own group.
      const sorted = applyQuery(layout.slice, { filters: [], sort: [{ col: layout.target, dir: 'desc' }] }).order;
      let block = -1;
      const blockOf = new Map<string, number>();
      for (const row of layout.slice.rows) {
        if (row.rowKind === 'Group') block++;
        blockOf.set(row.rowKey, block);
      }
      sorted.forEach((key, i) => {
        const original = layout.slice.rows[i]!;
        const row = layout.slice.rows.find((r) => r.rowKey === key)!;
        if (row.rowKind !== 'Item') expect(key).toBe(original.rowKey);
        expect(blockOf.get(key)).toBe(blockOf.get(original.rowKey));
      });
    },
  );
});
