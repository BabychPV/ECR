import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { refreshSheetWorkflow } from '@/features/workflow/refreshSheetWorkflow';
import { retiredFieldReadsKey } from '../../retiredReads/api';
import { useDocumentIssues } from '../useDocumentIssues';

/**
 * Whether a retired registry field is a problem of the month depends on the approval: an approved month does not change. So a return to work
 * and an approval, one's own or somebody else's (`refreshSheetWorkflow` is the one list of both), read that answer again: the panel is mounted
 * all the time, nothing else would.
 */
const Doc = 7;
const Period = 202603;

const text = (value: string) => ({ values: { en: value } });
const read = (periodKeys: number[]) => ({
  readerName: [text('Combustion')],
  fieldName: text('Density'),
  registryName: text('Fuels'),
  retiredAt: '2026-05-01T00:00:00Z',
  mayRead: false,
  periodKeys,
});

let answer: { items: unknown[]; canBringBack: boolean; monthApproved: boolean };
let asked: string[];

beforeEach(() => {
  asked = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const ours = url.includes('/retired-field-reads');
      if (ours) asked.push(url);

      return new Response(JSON.stringify(ours ? answer : {}), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function mount(yearLayout: boolean) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: { children: ReactNode }): JSX.Element => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const { result } = renderHook(
    () => useDocumentIssues({ documentId: Doc, periodKey: Period, yearLayout, tables: [], messages: [], calc: [], activeCopyId: null }),
    { wrapper },
  );
  const retired = () => JSON.stringify(result.current).match(/"retired:\d+"/g)?.length ?? 0;

  return { client, retired, shown: () => JSON.stringify(result.current) };
}

describe('retired registry fields in Issues follow the approval', () => {
  it('a month returned to work names the field, without a reload', async () => {
    answer = { items: [read([Period])], canBringBack: true, monthApproved: true };
    const { client, retired } = mount(false);
    await waitFor(() => expect(asked).toHaveLength(1));
    expect(retired()).toBe(0);

    answer = { ...answer, monthApproved: false };
    await act(() => refreshSheetWorkflow(client, Doc, { sheetDefId: 1, periodKey: Period }));

    await waitFor(() => expect(retired()).toBeGreaterThan(0));
    expect(asked).toHaveLength(2);
  });

  it('an approved month says nothing any more', async () => {
    answer = { items: [read([Period])], canBringBack: true, monthApproved: false };
    const { client, retired } = mount(false);
    await waitFor(() => expect(retired()).toBeGreaterThan(0));

    answer = { ...answer, monthApproved: true };
    await act(() => refreshSheetWorkflow(client, Doc, { sheetDefId: 1, periodKey: Period }));

    await waitFor(() => expect(retired()).toBe(0));
  });

  it('a year document: another month of the year was returned', async () => {
    answer = { items: [], canBringBack: true, monthApproved: false };
    const { client, retired, shown } = mount(true);
    await waitFor(() => expect(asked).toHaveLength(1));
    expect(asked[0]).toContain('year=true');
    expect(retired()).toBe(0);

    answer = { ...answer, items: [read([202608])] };
    await act(() => refreshSheetWorkflow(client, Doc, { sheetDefId: 1, periodKey: 202608 }));

    await waitFor(() => expect(retired()).toBeGreaterThan(0));
    expect(shown()).toContain('202608');
  });

  it('answers that nobody looks at are only marked, and another document is left alone', async () => {
    answer = { items: [], canBringBack: true, monthApproved: false };
    const { client } = mount(false);
    await waitFor(() => expect(asked).toHaveLength(1));
    const closed = retiredFieldReadsKey(Doc, 202604, false);
    const other = retiredFieldReadsKey(8, Period, false);
    client.setQueryData(closed, answer);
    client.setQueryData(other, answer);

    await act(() => refreshSheetWorkflow(client, Doc, { sheetDefId: 1, periodKey: Period }));

    await waitFor(() => expect(asked).toHaveLength(2));
    expect(client.getQueryState(closed)?.isInvalidated).toBe(true);
    expect(client.getQueryState(other)?.isInvalidated).toBe(false);
  });
});
