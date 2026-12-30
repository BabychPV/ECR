import type { JSX } from 'react';
import { afterEach, beforeAll, beforeEach, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { useSheetLiveRefresh } from '../SheetLiveRefresh';

/**
 * The banners are a lazy chunk (bundle budget) of their own; the poll is another one (`SheetLivePart.lazy.test.tsx`). A change another user makes is found by the
 * poll whether the chunk is there or not, and is announced when it comes.
 *
 * Mutation: poll or keep the found change in the chunk → the change made before it came is not announced, red.
 */
const chunk = vi.hoisted(() => {
  const gate: { open: () => void; ready: Promise<void> } = { open: () => undefined, ready: Promise.resolve() };
  gate.ready = new Promise<void>((resolve) => {
    gate.open = resolve;
  });
  return gate;
});
vi.mock('@/features/grid/liveRefresh/SheetLiveBanners', async (importOriginal) => {
  const original = await importOriginal<typeof import('../SheetLiveBanners')>();
  await chunk.ready;
  return original;
});
vi.mock('@/shared/i18n', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/i18n')>()), t: (key: string) => key }));

const Period = 202610;
const Tables = [{ sheetDefId: 5, sheetCode: 'S1', tableInstanceId: 11 }] as unknown as DocumentTableDto[];
const requests: URL[] = [];
/** Set by "another user": the server answers `changed` for a marker taken before it. */
let changedAfter: number | null = null;

let client: QueryClient;
function Probe(): JSX.Element {
  const live = useSheetLiveRefresh({ documentId: 7, periodKey: Period, tables: Tables });
  return (
    <>
      {live.part}
      {live.banner}
      {live.button}
    </>
  );
}

// The poll is a chunk as well, and not the one this test is about: its first import would race the fake timers.
beforeAll(async () => void (await import('../SheetLivePart')));

const tick = (ms: number): Promise<void> => act(async () => void (await vi.advanceTimersByTimeAsync(ms)));

beforeEach(() => {
  vi.spyOn(Math, 'random').mockReturnValue(0.5);
  vi.useFakeTimers();
  requests.length = 0;
  changedAfter = null;
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://localhost');
      requests.push(url);
      const since = url.searchParams.get('since');
      const changed = since !== null && changedAfter !== null && Number(since) < changedAfter;
      const body = {
        marker: String(requests.length), changed, lastChangedByUserId: null, lastChangedBy: null, lastChangedAt: null,
        changedTables: changed ? [{ tableCode: 'T1', tableInstanceId: 11 }] : [],
      };
      return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }),
  );
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it('while the banners chunk loads: Refresh works, a foreign change made meanwhile is announced after it', async () => {
  client.setQueryData(['table-slice', 11, Period], { tableInstanceId: 11 });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Probe />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await tick(10);
  // The marker is taken at once.
  expect(requests).toHaveLength(1);
  fireEvent.click(screen.getByTestId('sheet-refresh'));
  await tick(300);
  expect(requests).toHaveLength(2);
  expect(client.getQueryState(['table-slice', 11, Period])?.isInvalidated).toBe(true);
  expect(screen.getByTestId('sheet-refresh').getAttribute('aria-busy')).toBe('false');

  // Another user saves; the poll finds it, the chunk is still on its way.
  changedAfter = 3;
  await tick(30_000);
  expect(requests[2]?.searchParams.get('since')).toBe('2');
  expect(screen.queryByTestId('sheet-live-banner')).toBeNull();

  chunk.open();
  await act(async () => void (await import('@/features/grid/liveRefresh/SheetLiveBanners')));
  await tick(10);
  expect(screen.getByTestId('sheet-live-banner').getAttribute('data-live-tables')).toBe('11');
});
