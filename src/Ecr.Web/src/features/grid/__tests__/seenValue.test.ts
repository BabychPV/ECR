import { describe, expect, it } from 'vitest';
import type { CellConflictDto } from '@/api/types';
import { buildRequest, type PendingEdit } from '../cellPatchRequest';
import { editsOverTheirs } from '../conflictModel';

const edit = (over: Partial<PendingEdit> = {}): PendingEdit => ({
  rowKey: 'r1',
  columnCode: 'C1',
  value: '60',
  isEmpty: false,
  baseVersion: 'v1',
  ...over,
});

const conflict = (over: Partial<CellConflictDto> = {}): CellConflictDto => ({
  rowKey: 'r1',
  columnCode: 'C1',
  currentVersion: 'v9',
  yourValue: '60',
  theirValue: '50.0000000000000000',
  theirUser: 'A',
  theirOrigin: 'UserEdit',
  theirChangedAt: null,
  ...over,
});

const cellOf = (item: PendingEdit): unknown => buildRequest(1, 202601, [item]).rows[0]?.cells[0];

describe('the value a save replaces', () => {
  it('goes raw, as the slice gave it - not as it is displayed', () => {
    expect(cellOf(edit({ before: '0.3333333333333333' }))).toMatchObject({ expected: { value: '0.3333333333333333' } });
  });

  it('an empty cell is said to be empty, an unknown value is not said at all', () => {
    expect(cellOf(edit({ before: null }))).toMatchObject({ expected: { value: null } });
    expect(cellOf(edit())).not.toHaveProperty('expected');
  });

  it('"Keep mine" goes over the value the person has just been shown', () => {
    const { edits, versions } = editsOverTheirs(
      [edit({ before: '11' }), edit({ columnCode: 'C2', before: '1' }), edit({ rowKey: 'r2', before: '2' })],
      [conflict(), conflict({ rowKey: 'r2', currentVersion: '' })],
    );

    expect([...versions]).toEqual([['r1', 'v9']]);
    expect(edits.map((item) => [item.columnCode, item.before])).toEqual([['C1', '50.0000000000000000'], ['C2', '1']]);
  });

  it('a cell somebody has cleared is replaced as an empty one', () => {
    const { edits } = editsOverTheirs([edit({ before: '11' })], [conflict({ theirValue: null })]);

    expect(edits[0]?.before).toBeNull();
  });
});
