import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cellKey } from '../permissions';
import { createGridRowsCache, gridRows } from '../gridRowModels';

/**
 * PSS-18: the grid row model - with a cache PER ROW. An edit of one cell (a new override) rebuilds only its
 * row; the other 499 models are the same objects, and the values are exactly what a full rebuild (`gridRows`) would give.
 *
 * Mutation proofs (not in the commit):
 *  - cache disabled (`hit !== undefined && false`) → red "one edit - one new row";
 *  - without the row-overrides check (`sameOverrides(hit.overrides, own)` removed) → red "one edit" and "return
 *    to saved after input into the model" (a model into which RevoGrid already wrote the input is reused).
 */

const Rows = 500;
const Columns = 60;

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: ordinal % 2 === 0 ? 'Decimal' : 'String',
    defaultValue: ordinal === 3 ? '7' : null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  } as ColumnDto;
}

function slice(): TableSliceDto {
  const columns = Array.from({ length: Columns }, (_, c) => column(`C${String(c)}`, c));

  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns,
    rows: Array.from({ length: Rows }, (_, r) => ({
      cells: Object.fromEntries(columns.filter((_, c) => c !== 3).map((col, c) => [col.code, c % 2 === 0 ? `${String(r)}.5000` : `t${String(r)}`])),
      isOrphaned: false,
      label: r % 10 === 0 ? null : `Row ${String(r)}`,
      ordinal: r,
      rowKey: `r:${String(r)}`,
      rowKind: 'Item',
      rowVersion: 'v1',
    })),
  } as TableSliceDto;
}

describe('PSS-18: кеш моделі рядків сітки', () => {
  it('500×60, одна правка — новий об\'єкт лише в її рядку, решта 499 ті самі; значення = повний перебудов', () => {
    const data = slice();
    const build = createGridRowsCache();

    const first = build(data, new Map());
    expect(first).toEqual(gridRows(data, new Map()));

    const overrides = new Map<string, unknown>([[cellKey('r:250', 'C10'), '42']]);
    const second = build(data, overrides);

    const changed = second.filter((row, index) => row !== first[index]).map((row) => row.__rowKey);
    expect(changed).toEqual(['r:250']);
    expect(second[250]?.['C10']).toBe('42');
    expect(second).toEqual(gridRows(data, overrides));

    // A second keypress in the same row - again only it.
    const third = build(data, new Map([[cellKey('r:250', 'C10'), '421']]));
    expect(third.filter((row, index) => row !== second[index]).map((row) => row.__rowKey)).toEqual(['r:250']);
  });

  it('новий рядок у зрізі (відповідь на PATCH) — перебудовано лише його; колонки змінились — усі', () => {
    const data = slice();
    const build = createGridRowsCache();
    const first = build(data);

    const patched = { ...data, rows: data.rows.map((row, i) => (i === 7 ? { ...row, cells: { ...row.cells, C0: '99' } } : row)) };
    const second = build(patched);
    expect(second.filter((row, index) => row !== first[index]).map((row) => row.__rowKey)).toEqual(['r:7']);
    expect(second[7]?.['C0']).toBe('99');

    const reshaped = { ...patched, columns: [...patched.columns] };
    const third = build(reshaped);
    expect(third.every((row, index) => row !== second[index])).toBe(true);
  });

  it('повернення до збереженого після введення: модель, у яку RevoGrid вписав введене, НЕ повторюється', () => {
    const data = slice();
    const build = createGridRowsCache();
    const first = build(data, new Map());
    const original = first[3]?.['C1'];

    // RevoGrid writes the input directly into the model (`source[i][prop] = val`), the grid puts the edit into the store.
    (first[3] as Record<string, unknown>)['C1'] = 'typed';
    build(data, new Map([[cellKey('r:3', 'C1'), 'typed']]));

    // Undo / "Discard": the row's edit is gone - the same overrides as at the start.
    const reverted = build(data, new Map());
    expect(reverted[3]).not.toBe(first[3]);
    expect(reverted[3]?.['C1']).toBe(original);
    expect(reverted[4]).toBe(first[4]);
  });

  it('RevoGrid вписав у модель значення, яке не потрапило в перекриття (інший текст / заблокована комірка) — рядок будується заново', () => {
    const data = slice();
    const build = createGridRowsCache();
    const first = build(data, new Map());
    const stored = first[1]?.['C0'];

    // The same number as different text: `captureEdit` gave null, no override appeared, and the model is already changed.
    (first[1] as Record<string, unknown>)['C0'] = '1,5';
    // An edit in ANOTHER row - row 1's cache must hit, but not return the unsaved value.
    const second = build(data, new Map([[cellKey('r:2', 'C1'), 'x']]));
    expect(second[1]).not.toBe(first[1]);
    expect(second[1]?.['C0']).toBe(stored);
    expect(second).toEqual(gridRows(data, new Map([[cellKey('r:2', 'C1'), 'x']])));

    // An untouched row stays the same object (the PSS-18 win).
    expect(second[4]).toBe(first[4]);
    // After the rebuild the next call hits the cache again.
    expect(build(data, new Map([[cellKey('r:2', 'C1'), 'x']]))[1]).toBe(second[1]);
  });
});

describe('F147: groups of rows closed for input are shown open', () => {
  it('a heading and the rows under it are in the grid, in the order of the table, also when no cell of them may be typed into', () => {
    const base = slice();
    const kinds = ['Group', 'Item', 'Item', 'Group', 'Item'];
    const closed: TableSliceDto = {
      ...base,
      columns: base.columns.map((item) => ({ ...item, isReadOnly: true })),
      rows: base.rows.slice(0, kinds.length).map((row, index) => ({ ...row, rowKind: kinds[index] ?? 'Item' })),
      cellPermissions: Object.fromEntries(
        base.rows.slice(0, kinds.length).flatMap((row) => base.columns.map((item) => [cellKey(row.rowKey, item.code), 'Read'])),
      ) as TableSliceDto['cellPermissions'],
    };
    const keys = closed.rows.map((row) => row.rowKey);

    expect(gridRows(closed).map((row) => row.__rowKey)).toEqual(keys);
    expect(createGridRowsCache()(closed).map((row) => row.__rowKey)).toEqual(keys);
  });
});
