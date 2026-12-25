import { describe, expect, it } from 'vitest';
import type { ColumnDto, DocumentTableDto, TableSliceDto } from '@/api/types';
import type { CalculationIssue } from '@/features/calculationIssues/api';
import { NoLocalFlags } from '@/features/grid/cellState';
import { gridColumns } from '@/features/grid/DocumentGrid';
import { waitingCellKey, waitingTableKey } from '@/features/grid/waitingMarks';
import { emptyYearCellsOf } from '../emptyYearCells';

/** D26: a row added after the first month of the year was approved has no number of the year; the cell itself says why. */
const Table = { tableInstanceId: 11, tableDefId: 1, tableCode: 'T1', sheetCode: 'A', sheetCopyId: null } as unknown as DocumentTableDto;

const missing = (rowKeys: readonly string[] | null, extra: object = {}): CalculationIssue =>
  ({
    tableCode: 'T1',
    sheetCopyId: null,
    rowNumber: 0,
    rowKey: 'R2',
    rowKeys,
    kind: 'YearResultMissing',
    columns: [{ code: 'TOTAL', nameL10n: { values: { en: 'Total' } } }],
    errorCode: '100000000000',
    ...extra,
  }) as unknown as CalculationIssue;

const key = waitingTableKey('A', 'T1', null);

describe('cells without a number of the year', () => {
  it('names every row of the entry and the month that holds the number', () => {
    const cells = emptyYearCellsOf([missing(['R2', 'R3'])], [Table]).get(key);

    expect([...(cells?.keys() ?? [])]).toEqual([waitingCellKey('R2', 'TOTAL'), waitingCellKey('R3', 'TOTAL')]);
    expect(cells?.get(waitingCellKey('R3', 'TOTAL'))).toContain('yearMissing.why');
    expect(cells?.get(waitingCellKey('R3', 'TOTAL'))).toContain('January');
  });

  it('leaves out other entries and tables that are not in the document', () => {
    expect(emptyYearCellsOf([missing(['R2'], { kind: 'YearResultHeld' }), missing(['R2'], { tableCode: 'T9' })], [Table]).size).toBe(0);
  });

  it('the grid marks such a cell and says the reason, and leaves the row above as it was', () => {
    const column = {
      id: 1,
      code: 'TOTAL',
      header: 'Total',
      dataType: 'Calculated',
      ordinal: 1,
      isReadOnly: false,
      isRequired: false,
      isRequiredByMethodology: false,
      displayFormat: null,
      defaultValue: null,
      lookupRegistryDefId: null,
      unitId: null,
      unitSymbol: null,
    } as ColumnDto;
    const row = (rowKey: string, ordinal: number) => ({ rowKey, ordinal, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false });
    const slice = {
      tableInstanceId: 11,
      periodKey: 202605,
      columns: [column],
      rows: [row('R1', 1), row('R2', 2)],
      cellPermissions: {},
      cellConfirmations: {},
    } as unknown as TableSliceDto;
    const before = 19; // the optional parameters before the last one
    const args = [slice, false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() }, ...new Array<undefined>(before).fill(undefined), emptyYearCellsOf([missing(['R2'])], [Table]).get(key)];
    const found = gridColumns(...(args as unknown as Parameters<typeof gridColumns>)).find((one) => one.prop === 'TOTAL');
    const cell = (rowKey: string): Record<string, unknown> =>
      (found?.cellProperties as (props: never) => Record<string, unknown>)({ model: { __rowKey: rowKey }, prop: 'TOTAL' } as never);

    expect(String(cell('R2')['title'])).toContain('yearMissing.why');
    expect(String(cell('R2')['class'])).toContain('ecr-cell-calc-stale');
    expect(String(cell('R1')['title'])).not.toContain('yearMissing.why');
    expect(String(cell('R1')['class'])).not.toContain('ecr-cell-calc-stale');
  });
});
