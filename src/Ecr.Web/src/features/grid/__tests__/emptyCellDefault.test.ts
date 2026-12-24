import { describe, expect, it } from 'vitest';
import type { ColumnDto, PatchCellsRequest, RowDto, TableSliceDto } from '@/api/types';
import { captureEdit } from '../edits';
import { gridRows } from '../gridRowModels';
import { columnTotals } from '../gridTotals';
import { applyPatchToSlice } from '../sliceApply';
import { applyQuery, distinctValues, shownValue } from '../tableQuery';

/**
 * A blank cell of a column with a default (02b §6.3, D-491). No key in `cells` - nobody filled it in: the default is shown and the
 * calculation takes it. The key with `null` - left empty on purpose: there is no default for the calculation or in a file, so the
 * screen, the totals and the filters must not show one either.
 */
function column(code: string, dataType: string, defaultValue: string): ColumnDto {
  return {
    id: 1, code, header: code, dataType, ordinal: 1, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
    displayFormat: null, defaultValue, lookupRegistryDefId: null, unitId: null, unitSymbol: null,
  };
}

function row(rowKey: string, cells: Record<string, unknown>, defaults?: Record<string, string>): RowDto {
  return {
    rowKey, ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells, isOrphaned: false,
    ...(defaults === undefined ? {} : { defaults }),
  } as RowDto;
}

const N = column('N', 'Decimal', '5');
const T = column('T', 'String', 'DEF');

const data: TableSliceDto = {
  tableInstanceId: 1,
  periodKey: 202601,
  columns: [N, T],
  rows: [
    row('unfilled', {}),
    row('empty', { N: null, T: null }),
    row('emptyOverRowDefault', { N: null, T: null }, { N: '7', T: 'ROW' }),
    row('filled', { N: '1', T: 'x' }),
  ],
  cellPermissions: {},
  cellConfirmations: {},
};

describe('a cell left empty on purpose has no default', () => {
  it('grid', () => {
    expect(gridRows(data).map((r) => [r['N'], r['T']])).toEqual([['5', 'DEF'], ['', ''], ['', ''], ['1', 'x']]);
  });

  it('totals', () => {
    expect(columnTotals(data).get('N')).toEqual({ sum: '6', count: 2 });
  });

  it('filter and its list of values', () => {
    expect(data.rows.map((r) => shownValue(r, N, {}))).toEqual(['5', '', '', '1']);
    expect(distinctValues(data, T).map((v) => v.value).sort()).toEqual(['', 'DEF', 'x']);
    expect(applyQuery(data, { filters: [{ col: 'T', op: 'contains', v: 'DEF' }], sort: [] }).order).toEqual(['unfilled']);
  });

  it('the default typed into it is an edit', () => {
    expect(captureEdit(data, { columnCode: 'N', rowKey: 'empty', raw: '5' })?.pending.value).toBe('5');
  });
});

describe('the slice after a save is what the server stored', () => {
  const save = (value: unknown, isEmpty = false): unknown => {
    const request = {
      tableInstanceId: 1,
      periodKey: 202601,
      origin: 'UserEdit',
      rows: [{ rowKey: 'filled', baseVersion: '0x01', cells: [{ columnCode: 'T', value, isEmpty }] }],
    } as PatchCellsRequest;
    const saved = applyPatchToSlice(data, request, { appliedCells: 1, rowVersions: { filled: '0x02' }, validation: [] });

    return gridRows(saved)[3]?.['T'];
  };

  it('cleared, or only spaces typed or pasted: erased, the default is back', () => {
    expect(save(null)).toBe('DEF');
    expect(save('   ')).toBe('DEF');
  });

  it('isEmpty: stays empty', () => {
    expect(save(null, true)).toBe('');
  });
});
