import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { instanceInMonth, mergeMonthTables, monthOfInstance, periodOfTable, useTablesByMonth } from '../tablesByMonth';

/** F337: in a year document the table of source events showed January whichever month was chosen. */
const January = 209901;
const table = (tableCode: string, tableInstanceId: number, monthInstances: DocumentTableDto['monthInstances'] = null): DocumentTableDto =>
  ({
    sheetCode: 'PLANT', tableCode, sheetDefId: 1, tableDefId: tableCode === 'EVENTS' ? 5 : 6, tableInstanceId, allowsDynamicRows: true, maxDynamicRows: null,
    tableNameL10n: { values: { en: tableCode } }, monthInstances,
  }) as unknown as DocumentTableDto;
const Months = [{ periodKey: January, tableInstanceId: 1 }, { periodKey: 209903, tableInstanceId: 3 }];
const base = [table('EVENTS', 1, Months), table('MANUAL', 2)];

describe('tables of a chosen month', () => {
  it('the table of events is that of the month, a table filled in by hand stays the one of the year', () => {
    const shown = mergeMonthTables(base, [table('EVENTS', 3, Months), table('MANUAL', 30)], 209903, '2099-03-31');
    expect(shown.map((one) => [one.tableInstanceId, periodOfTable(one, January)])).toEqual([[3, 209903], [2, January]]);
    expect(shown[0]?.shownPeriodEnd).toBe('2099-03-31');
  });

  it('a month without the table: no table, rather than the rows of January', () => {
    expect(mergeMonthTables(base, [table('MANUAL', 30)], 209903, null).map((one) => one.tableCode)).toEqual(['MANUAL']);
  });

  it('an instance of any month leads to its month', () => {
    expect(monthOfInstance(base, 3, January)?.periodKey).toBe(209903);
    expect(monthOfInstance(base, 1, January)?.periodKey).toBe(January);
    expect(monthOfInstance(base, 2, January)).toBeNull();
    expect(instanceInMonth(base[0]!, 209903, January)).toBe(3);
    expect(instanceInMonth(base[0]!, 209904, January)).toBeUndefined();
  });
});

describe('useTablesByMonth', () => {
  let asked: string[] = [];
  let answer: () => Response;
  const end = (): string | null => null;
  const show = (tables: readonly DocumentTableDto[], month: number) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { readonly children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;

    return renderHook((props: { readonly month: number }) => useTablesByMonth(7, January, tables, props.month, end), { wrapper, initialProps: { month } });
  };

  beforeEach(() => {
    asked = [];
    answer = () => new Response(JSON.stringify([table('EVENTS', 3, Months)]), { status: 200, headers: { 'Content-Type': 'application/json' } });
    vi.stubGlobal('fetch', vi.fn(async (url: RequestInfo | URL) => {
      asked.push(String(url));
      return answer();
    }));
  });
  afterEach(() => vi.unstubAllGlobals());

  it('asks for the chosen month, and for nothing in the month of the page or without such a table', async () => {
    const hook = show(base, January);
    expect(hook.result.current.tables).toBe(base);
    expect(asked).toEqual([]);
    hook.rerender({ month: 209903 });
    await waitFor(() => expect(hook.result.current.tables?.[0]?.tableInstanceId).toBe(3));
    expect(asked).toEqual(['/api/v1/documents/7/tables?periodKey=209903']);

    asked = [];
    const ordinary = [table('MANUAL', 2)];
    expect(show(ordinary, 209903).result.current.tables).toBe(ordinary);
    expect(asked).toEqual([]);
  });

  it('until the next month comes the table stays on the month before, under its own month; so it does when the month fails', async () => {
    const hook = show(base, 209903);
    await waitFor(() => expect(hook.result.current.tables?.[0]?.tableInstanceId).toBe(3));
    answer = () => new Response('{}', { status: 500, headers: { 'Content-Type': 'application/json' } });
    hook.rerender({ month: 209904 });
    expect(hook.result.current.tables?.[0]?.shownPeriodKey).toBe(209903);
    await waitFor(() => expect(hook.result.current.error).not.toBeNull());
    expect(hook.result.current.tables?.[0]?.shownPeriodKey).toBe(209903);
  });
});
