import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { DocumentTableDto } from '@/api/types';
import { publishShownTable } from '@/features/grid/shownTable';
import { useChatTable } from '../useChatTable';

/**
 * ✎ integ-sheet-open-table AC-2 / TC02: аркуш без `?table=` відкривається на таблиці з проблемами/даними (не на першій) —
 * чат таблиці прив'язується до ТІЄЇ, що на екрані (`shownTable`), а явна адреса й далі важить більше.
 */
function table(ordinal: number): DocumentTableDto {
  return {
    allowsDynamicRows: false, copyOrdinal: 1, isCopyable: false, maxDynamicRows: null, sheetCode: 'S1', sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } }, sheetOrdinal: 1, tableCode: `T${String(ordinal)}`, tableDefId: ordinal,
    tableInstanceId: 100 + ordinal, tableNameL10n: { values: { en: `Table ${String(ordinal)}` } }, tableOrdinal: ordinal,
  } as DocumentTableDto;
}

const Tables = [table(1), table(2), table(3)];

function wrapper(entry: string): (props: { children: ReactNode }) => JSX.Element {
  return ({ children }) => <MemoryRouter initialEntries={[entry]}>{children}</MemoryRouter>;
}

afterEach(() => publishShownTable(null));

describe('useChatTable: таблиця на екрані', () => {
  it('без ?table= — показана робочим місцем таблиця; без неї — перша (як доти)', () => {
    const { result } = renderHook(() => useChatTable(Tables, Tables, 202601), { wrapper: wrapper('/documents/1?periodKey=202601') });
    expect(result.current?.tableCode).toBe('T1');

    act(() => publishShownTable('T3'));
    expect(result.current?.tableCode).toBe('T3');
  });

  it('явна адреса ?table= — понад показану', () => {
    publishShownTable('T3');
    const { result } = renderHook(() => useChatTable(Tables, Tables, 202601), {
      wrapper: wrapper('/documents/1?periodKey=202601&table=T2'),
    });
    expect(result.current?.tableCode).toBe('T2');
  });
});
