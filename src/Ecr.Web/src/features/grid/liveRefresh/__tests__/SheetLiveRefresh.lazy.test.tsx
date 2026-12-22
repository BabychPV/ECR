import type { JSX } from 'react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { useSheetLiveRefresh } from '../SheetLiveRefresh';

/**
 * The poll and the notices are a lazy chunk (bundle budget). While it loads: the button and Shift+F5 already work, and a change another
 * user makes in that time is still announced - the marker is asked when the sheet opens, not when the chunk comes.
 *
 * Mutations: ask the marker only in the chunk → red 1 (the first request comes late and hides the change); make the button wait for the
 * chunk → red 2.
 */
const chunk = vi.hoisted(() => {
  const gate: { open: () => void; ready: Promise<void> } = { open: () => undefined, ready: Promise.resolve() };
  gate.ready = new Promise<void>((resolve) => {
    gate.open = resolve;
  });
  return gate;
});
vi.mock('@/features/grid/liveRefresh/SheetLiveNotices', async (importOriginal) => {
  const original = await importOriginal<typeof import('../SheetLiveNotices')>();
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
      {live.banner}
      {live.button}
    </>
  );
}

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

it('while the notices chunk loads: Refresh works, a foreign change made meanwhile is announced after it', async () => {
  client.setQueryData(['table-slice', 11, Period], { tableInstanceId: 11 });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Probe />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await tick(10);
  // The marker is taken at once; the live region is in the tree, empty.
  expect(requests).toHaveLength(1);
  expect(screen.getByTestId('sheet-live-host').childElementCount).toBe(0);

  // A click without the chunk: the marker moves to "now", the tables are re-read.
  fireEvent.click(screen.getByTestId('sheet-refresh'));
  await tick(300);
  expect(requests).toHaveLength(2);
  expect(client.getQueryState(['table-slice', 11, Period])?.isInvalidated).toBe(true);
  expect(screen.getByTestId('sheet-refresh').getAttribute('aria-busy')).toBe('false');

  // Another user saves now; only then the chunk arrives and its chain goes on from the marker taken before the change.
  changedAfter = 3;
  chunk.open();
  await act(async () => void (await import('@/features/grid/liveRefresh/SheetLiveNotices')));
  await tick(10);
  expect(requests).toHaveLength(2);
  await tick(30_000);
  expect(requests[2]?.searchParams.get('since')).toBe('2');
  expect(screen.getByTestId('sheet-live-banner').getAttribute('data-live-tables')).toBe('11');
});

it('the chunk fails to load once: the sheet and Refresh work, the click loads it again and the notices come', async () => {
  vi.resetModules();
  const original = await vi.importActual<typeof import('../SheetLiveNotices')>('@/features/grid/liveRefresh/SheetLiveNotices');
  let loads = 0;
  vi.doMock('@/features/grid/liveRefresh/SheetLiveNotices', () => {
    loads += 1;
    if (loads === 1) throw new Error('Failed to fetch dynamically imported module');
    return original;
  });
  const { useSheetLiveRefresh: fresh } = await import('../SheetLiveRefresh');
  const Sheet = (): JSX.Element => {
    const live = fresh({ documentId: 7, periodKey: Period, tables: Tables });
    return (
      <>
        {live.banner}
        {live.button}
      </>
    );
  };
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Sheet />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await vi.waitFor(() => expect(loads).toBe(1));
  await tick(10);
  expect(requests).toHaveLength(1);
  // Without the chunk nobody polls.
  await tick(20_000);
  expect(requests).toHaveLength(1);

  fireEvent.click(screen.getByTestId('sheet-refresh'));
  await act(async () => void (await import('@/features/grid/liveRefresh/SheetLiveNotices')));
  await tick(300);
  expect(loads).toBe(2);
  expect(screen.getByTestId('sheet-refresh').getAttribute('aria-busy')).toBe('false');
  expect(requests).toHaveLength(2);

  changedAfter = 3;
  await tick(30_000);
  expect(requests[2]?.searchParams.get('since')).toBe('2');
  expect(screen.getByTestId('sheet-live-banner')).toBeDefined();
});
