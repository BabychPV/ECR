import { act, cleanup, render } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { DocumentListFilterBar } from '@/features/documents/DocumentListFilterBar';
import { useDocumentListFilters } from '@/features/documents/documentListFilters';
import { testTheme } from '@/test/render';

/**
 * F389: "Needs recalculation (N)" above the list stood until the page was loaded again: a recalculation that was started by somebody else,
 * or by the system, told the list nothing. While there is something to wait for, the number is read again; without it nothing is asked.
 */
let summary = 0;
let stale = 0;
let asked: string[] = [];

function Page(): JSX.Element {
  const filters = useDocumentListFilters(202601);
  const list = useQuery({ queryKey: ['documents', null, 2026, 'pages'], queryFn: async () => (await fetch('/list')).json() as Promise<number>, staleTime: Infinity });
  return <DocumentListFilterBar periodKey={202601} filters={filters} staleOnPage={list.data ?? 0} />;
}

const chip = (): string => document.querySelector('[data-stale-filter]')?.parentElement?.textContent ?? '';
const later = (ms: number): Promise<void> => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
const count = (what: string): number => asked.filter((url) => url.includes(what)).length;

async function show(): Promise<void> {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/?periodKey=202601']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Page />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
  await later(100);
}

beforeEach(() => {
  vi.useFakeTimers();
  asked = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    asked.push(String(input));
    const body = String(input) === '/list' ? stale : { draft: 0, submitted: 0, approved: 0, rejected: 0, withIssues: 0, staleResultsCount: summary };

    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('F389: the chip above the list follows the recalculation', () => {
  it('the recalculation is finished: the number and the marks of the rows go away without a reload', async () => {
    [summary, stale] = [2, 2];
    await show();
    expect(chip()).toMatch(/2/);

    [summary, stale] = [0, 0];
    await later(80_000);
    expect(chip()).toMatch(/filterStale/);
    expect(chip()).not.toMatch(/2/);
  });

  it('the summary was fresh and the rows were not: the rows are read again too', async () => {
    [summary, stale] = [0, 3];
    await show();
    expect(chip()).toMatch(/3/);

    stale = 0;
    await later(80_000);
    expect(chip()).not.toMatch(/3/);
  });

  it('nothing waits for a recalculation: nothing is asked again', async () => {
    [summary, stale] = [0, 0];
    await show();
    await later(600_000);
    expect([count('/summary'), count('/list')]).toEqual([1, 1]);
  });

  it('it waits for long: not more than two questions a minute, then one, and the list is not read for the same answer', async () => {
    [summary, stale] = [2, 2];
    await show();
    await later(600_000);
    expect(count('/summary')).toBeGreaterThan(5);
    expect(count('/summary')).toBeLessThanOrEqual(13);
    expect(count('/list')).toBe(1);
  });
});
