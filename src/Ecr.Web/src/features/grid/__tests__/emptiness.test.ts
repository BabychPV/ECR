import { describe, it, expect } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { isMissingColumns, isSliceEmpty } from '../emptiness';

/**
 * Empty state of a table slice (`FR-14.21`, directive no. 09 `W8` item 2, `S-13`).
 *
 * ⛔ The defect was one line: `isEmpty={(loaded) => loaded.columns.length === 0}`
 * — one condition for ALL tables. A fixed table without a single row passed
 * it as "non-empty" and was drawn as a regular grid: headers in place,
 * nowhere to type, no explanation. The operator saw a working screen that
 * accepts nothing.
 */
const Slice = (columns: number, rows: number): TableSliceDto => ({
  tableInstanceId: 1,
  periodKey: 202601,
  cellPermissions: {},
  cellConfirmations: {},
  columns: Array.from({ length: columns }, (_, i) => ({
    id: i + 1,
    code: `C${i + 1}`,
    header: `C${i + 1}`,
    dataType: 'Decimal',
    ordinal: i + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    precision: null,
    scale: null,
  })),
  rows: Array.from({ length: rows }, (_, i) => ({
    rowKey: `R${i + 1}`,
    ordinal: i + 1,
    rowKind: 'Item',
    label: null,
    rowVersion: 'AAAAAAAAAAA=',
    cells: {},
    isOrphaned: false,
  })),
});

describe('порожнеча зрізу таблиці', () => {
  it('фіксована таблиця з колонками, але без рядків — порожня', () => {
    // ⛔ The main assertion of the whole `S-13`: the row composition of a fixed table
    // is set by the template, so zero rows is a DATA state that must be named
    // in words, not a grid where "nothing has been entered yet".
    expect(isSliceEmpty(Slice(3, 0), false)).toBe(true);
  });

  it('динамічна таблиця без рядків — НЕ порожня: з неї починають', () => {
    // ⚠ Otherwise the empty state would hide the "Add row" button — the only one that
    // fills such a table.
    expect(isSliceEmpty(Slice(3, 0), true)).toBe(false);
  });

  it('без колонок порожньо в обох випадках', () => {
    expect(isSliceEmpty(Slice(0, 0), true)).toBe(true);
    expect(isSliceEmpty(Slice(0, 5), false)).toBe(true);
  });

  it('заповнена таблиця не порожня', () => {
    expect(isSliceEmpty(Slice(3, 2), false)).toBe(false);
    expect(isSliceEmpty(Slice(3, 2), true)).toBe(false);
  });

  it('причина порожнечі розрізняється: колонки чи рядки', () => {
    // ⚠ The TEXT depends on this: "no columns" sends the administrator to
    // the template version, "no rows" — to the `RowDef` list of the same table.
    expect(isMissingColumns(Slice(0, 0))).toBe(true);
    expect(isMissingColumns(Slice(3, 0))).toBe(false);
    expect(isMissingColumns(undefined)).toBe(true);
  });
});
