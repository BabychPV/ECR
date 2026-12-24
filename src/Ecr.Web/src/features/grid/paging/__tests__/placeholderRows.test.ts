import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { decide, guardOf } from '../../permissions';
import { gridRows } from '../../gridRowModels';
import { planPaste } from '../../clipboard';
import { PlaceholderRow } from '../pagedSource';
import { hatchAfterEdit, viewStateOf } from '../viewState';
import type { TableQuery } from '../../tableQuery';
import { At, client } from './paging.fixtures';

/** Owner decision 21.12: a row that is not loaded is grey and NOT editable until its page lands - on every write path. */
const column = { id: 1, code: 'A', header: 'A', dataType: 'Decimal', defaultValue: '5', isReadOnly: false } as unknown as ColumnDto;
const slice = {
  tableInstanceId: 7,
  periodKey: 202601,
  columns: [column],
  rows: [{ rowKey: 'r0', rowVersion: 'v', rowKind: 'Data', ordinal: 1, label: null, cells: { A: '1' }, isOrphaned: false }, PlaceholderRow],
  cellPermissions: {},
  cellConfirmations: {},
} as unknown as TableSliceDto;

describe('placeholder rows (DESIGN §1)', () => {
  it('decide: a placeholder cell is not editable, with the «loading» hint; a loaded row is', () => {
    expect(decide(slice, '', column)).toMatchObject({ editable: false, hint: '⟦grid.rowLoading⟧' });
    expect(decide(slice, 'r0', column).editable).toBe(true);
  });

  it('paste over a placeholder is refused as a whole (the same guard as a grey cell)', () => {
    const plan = planPaste([['1'], ['2']], slice.rows.map((row) => row.rowKey), ['A'], { rowIndex: 0, columnIndex: 0 }, guardOf(slice), () => true);

    expect(plan.rejected).toHaveLength(1);
    expect(plan.targets).toHaveLength(0);
  });

  it('the grid model of a placeholder is empty - not even the column default shows', () => {
    const [loaded, placeholder] = gridRows(slice);

    expect(loaded?.A).toBe('1');
    expect(placeholder).toMatchObject({ __rowKey: '', A: '' });
  });

  it('R4: an edit out of the filter marks the row in the view state, a matching edit clears it', () => {
    const c = client();
    const query: TableQuery = { filters: [{ col: 'A', op: 'gt', v: '0' }], sort: [] };
    const edited = { ...slice, rows: [{ ...slice.rows[0]!, cells: { A: '-3' } }] } as TableSliceDto;

    hatchAfterEdit(c, At, 'q', edited, query, ['r0', 'not-loaded']);
    expect([...viewStateOf(c, At, 'q').hatch]).toEqual(['r0']);

    hatchAfterEdit(c, At, 'q', slice, query, ['r0']);
    expect(viewStateOf(c, At, 'q').hatch.size).toBe(0);
  });
});
