import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { gridReadOnlyFor } from '../cellState';

/*
 * AN-142 (Q-17): a submitted sheet is not entirely locked when the SERVER returned at least one editable cell in the slice
 * (the year anchor text). The client does not guess permissions: only `cellPermissions`.
 *
 * ⛔ Mutation: removing the `sheetState !== 'Submitted'` check - "an approved one stays locked" goes red;
 * replacing `return false` with `return true` - "the anchor text opens the grid" goes red.
 */

function column(code: string): ColumnDto {
  return { code, dataType: 'String', isReadOnly: false } as unknown as ColumnDto;
}

function slice(permissions: Record<string, string>): TableSliceDto {
  return {
    columns: [column('STR'), column('NUM')],
    rows: [{ rowKey: 'r1' }],
    cellPermissions: permissions,
    cellConfirmations: {},
  } as unknown as TableSliceDto;
}

describe('AN-142: gridReadOnlyFor', () => {
  it('поданий аркуш, де сервер дозволив текст якоря (число - DocumentSubmitted), не замкнений цілком', () => {
    expect(gridReadOnlyFor(true, 'Submitted', slice({ 'r1:NUM': 'DocumentSubmitted' }))).toBe(false);
  });

  it('поданий аркуш, де сервер відмовив усе, лишається лише читання', () => {
    const denied = { 'r1:STR': 'DocumentSubmitted', 'r1:NUM': 'DocumentSubmitted' };
    expect(gridReadOnlyFor(true, 'Submitted', slice(denied))).toBe(true);
  });

  it('затверджений і закритий період не відкриваються навіть із «дозволом» у зрізі', () => {
    expect(gridReadOnlyFor(true, 'Approved', slice({}))).toBe(true);
    expect(gridReadOnlyFor(true, undefined, slice({}))).toBe(true);
  });

  it('зріз ще не прийшов - лишається лише читання; сторінка не readOnly - false', () => {
    expect(gridReadOnlyFor(true, 'Submitted', undefined)).toBe(true);
    expect(gridReadOnlyFor(false, 'Draft', slice({}))).toBe(false);
  });
});
