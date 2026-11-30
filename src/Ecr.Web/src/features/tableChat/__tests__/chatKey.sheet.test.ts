import { describe, expect, it } from 'vitest';
import { chatKey, chatParams, parseChatKey, sheetCodeOf, tableCodeOf, tableRef } from '@/features/tableChat/chatKey';

/** P-1129-ACCESS (порція 6): код таблиці може бути на кількох аркушах — адреса чату несе аркуш. Мутація: `tableRef` без аркуша. */
describe('chatKey: аркуш', () => {
  it('КОД[@АРКУШ][#копія] туди й назад', () => {
    expect(chatKey('T7_00', null)).toBe('T7_00');
    expect(chatKey('T7_00', 4, 'S07')).toBe('T7_00@S07#4');
    expect(parseChatKey('T7_00@S07#4')).toEqual({ tableCode: 'T7_00', sheetCode: 'S07', sheetCopyId: 4 });
    expect(parseChatKey('T7_00#4')).toEqual({ tableCode: 'T7_00', sheetCode: null, sheetCopyId: 4 });
    expect(parseChatKey('T7_00')).toEqual({ tableCode: 'T7_00', sheetCode: null, sheetCopyId: null });
  });

  it('адреса запиту: код у шляху, аркуш і копія — параметрами', () => {
    const ref = tableRef('T7_00', 'S07');
    expect([tableCodeOf(ref), sheetCodeOf(ref)]).toEqual(['T7_00', 'S07']);
    expect(chatParams(ref, 4)).toBe('sheetCopyId=4&sheetCode=S07');
    expect(chatParams(ref, null)).toBe('sheetCode=S07');
    expect(chatParams('T7_00', null)).toBe('');
  });
});
