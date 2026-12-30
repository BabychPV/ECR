import type { JSX } from 'react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';

/**
 * The poll itself is a chunk (the budget of the grid chunk). Before it comes the page takes the marker, keeps what was pressed and holds the live
 * region; after it there is one chain, and nothing is left behind when the page is left.
 *
 * Mutations: no first request before the chunk → the change made meanwhile is never announced; the chunk ignores that answer → two first requests;
 * no `wanted` → Refresh pressed too early does nothing. Each is red.
 */
const Period = 202610;
const Tables = [{ sheetDefId: 5, sheetCode: 'S1', tableInstanceId: 11 }] as unknown as DocumentTableDto[];
const requests: URL[] = [];
/** Set by "another user": the server answers `changed` for a marker taken before it. */
let changedAfter: number | null = null;
let client: QueryClient;
let arrive: () => void;
let fail: (() => void) | null;

/** The page with a chunk that comes when `arrive()` says so (`fail()`: does not come, the next attempt does). */
async function page(): Promise<(period: number) => JSX.Element> {
  vi.resetModules();
  const original = await vi.importActual<typeof import('../SheetLivePart')>('@/features/grid/liveRefresh/SheetLivePart');
  await import('../SheetLiveBanners');
  await import('../statusTransition');
  let refused = false;
  const gate = new Promise<void>((resolve) => {
    arrive = resolve;
    fail = () => {
      refused = true;
      resolve();
    };
  });
  vi.doMock('@/shared/ui/lazyPart', async (importOriginal) => {
    const real = await importOriginal<typeof import('@/shared/ui/lazyPart')>();
    return {
      ...real,
      // The gate stands before the `import()` of this chunk only; the rest of `lazyPart` is the real one.
      lazyPart: (load: () => Promise<{ default: never }>, notLoaded: never) =>
        real.lazyPart(async () => {
          if (load.toString().includes('SheetLivePart')) {
            await gate;
            if (refused) {
              refused = false;
              throw new Error('Failed to fetch dynamically imported module');
            }
            return original as unknown as { default: never };
          }
          return load();
        }, notLoaded),
    };
  });
  const { useSheetLiveRefresh } = await import('../SheetLiveRefresh');

  function Probe({ period }: { readonly period: number }): JSX.Element {
    const live = useSheetLiveRefresh({ documentId: 7, periodKey: period, tables: Tables });
    return (
      <>
        {live.part}
        {live.banner}
        {live.button}
      </>
    );
  }

  return (period) => (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Probe period={period} />
      </QueryClientProvider>
    </MantineProvider>
  );
}

const tick = (ms: number): Promise<void> => act(async () => void (await vi.advanceTimersByTimeAsync(ms)));
const busy = (): string | null => screen.getByTestId('sheet-refresh').getAttribute('aria-busy');
const since = (at: number): string | null | undefined => requests[at]?.searchParams.get('since');
const shiftF5 = (): KeyboardEvent => {
  const event = new KeyboardEvent('keydown', { key: 'F5', code: 'F5', shiftKey: true, bubbles: true, cancelable: true });
  act(() => void document.body.dispatchEvent(event));
  return event;
};

beforeEach(() => {
  vi.spyOn(Math, 'random').mockReturnValue(0.5);
  requests.length = 0;
  changedAfter = null;
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['table-slice', 11, Period], { tableInstanceId: 11 });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://localhost');
      requests.push(url);
      const marker = url.searchParams.get('since');
      const changed = marker !== null && changedAfter !== null && Number(marker) < changedAfter;
      const body = {
        marker: String(requests.length), changed, lastChangedByUserId: null, lastChangedBy: null, lastChangedAt: null,
        changedTables: changed ? [{ tableCode: 'T1', tableInstanceId: 11 }] : [], statusRevision: 'r1', sheetStatus: 'Submitted',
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
  vi.doUnmock('@/shared/ui/lazyPart');
});

it('a change made while the chunk loads is announced: the marker is of the moment the sheet was opened, and there is one', async () => {
  const at = await page();
  vi.useFakeTimers();
  render(at(Period));
  await tick(10);
  expect(requests).toHaveLength(1);
  expect(since(0)).toBeNull();
  const { seenApprovalRevision } = await import('@/features/workflow/approvalRevision');
  expect(seenApprovalRevision(7, 5, Period, null), 'what the approver saw is known without the chunk').toBe('r1');

  changedAfter = 2;
  await tick(5_000);
  arrive();
  await tick(10);
  expect(requests, 'the chunk goes on from the answer it was given').toHaveLength(1);

  await tick(30_000);
  expect(requests).toHaveLength(2);
  expect(since(1)).toBe('1');
  expect(screen.getByTestId('sheet-live-host').contains(screen.getByTestId('sheet-live-banner'))).toBe(true);
  expect(screen.getByTestId('sheet-live-banner').getAttribute('data-live-tables')).toBe('11');
});

it.each(['button', 'Shift+F5'])('Refresh by %s while the chunk loads is done when it comes', async (how) => {
  const at = await page();
  vi.useFakeTimers();
  render(at(Period));
  await tick(10);
  if (how === 'button') fireEvent.click(screen.getByTestId('sheet-refresh'));
  else expect(shiftF5().defaultPrevented, 'the browser does not reload the page').toBe(true);
  await tick(300);
  expect(busy()).toBe('true');
  expect(client.getQueryState(['table-slice', 11, Period])?.isInvalidated).toBe(false);

  arrive();
  // `act` renders what has come at its end, so the re-read begins after the first step.
  await tick(300);
  await tick(300);
  expect(client.getQueryState(['table-slice', 11, Period])?.isInvalidated).toBe(true);
  expect(busy()).toBe('false');
  await tick(30_000);
  // First marker, the one before the re-read, one poll.
  expect(requests).toHaveLength(3);
  expect(since(2)).toBe('2');
});

it('with the chunk here every month has one first request, and the first one is not used twice', async () => {
  const at = await page();
  arrive();
  vi.useFakeTimers();
  const { rerender } = render(at(Period));
  await tick(10);
  expect(requests).toHaveLength(1);

  for (const [index, period] of [Period + 1, Period].entries()) {
    rerender(at(period));
    await tick(10);
    expect(requests).toHaveLength(index + 2);
    expect(requests[index + 1]?.searchParams.get('periodKey')).toBe(String(period));
    expect(since(index + 1)).toBeNull();
  }
  await tick(30_000);
  expect(requests, 'one chain').toHaveLength(4);
  expect(since(3)).toBe('3');
});

it.each([true, false])('leaving the page leaves nothing behind (the chunk was here: %s)', async (here) => {
  const at = await page();
  vi.useFakeTimers();
  const { unmount } = render(at(Period));
  await tick(10);
  if (here) arrive();
  await tick(10);
  unmount();
  if (!here) arrive();
  await tick(120_000);
  document.dispatchEvent(new Event('visibilitychange'));
  await tick(10);
  expect(requests).toHaveLength(1);
  expect(shiftF5().defaultPrevented).toBe(false);
  const { seenApprovalRevision } = await import('@/features/workflow/approvalRevision');
  expect(seenApprovalRevision(7, 5, Period, null)).toBeNull();
});

it('a chunk that does not come is said, Refresh reads everything again, and "Try again" goes on from the first marker', async () => {
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
  const at = await page();
  vi.useFakeTimers();
  render(at(Period));
  await tick(10);
  fireEvent.click(screen.getByTestId('sheet-refresh'));
  fail?.();
  await tick(10);
  const host = screen.getByTestId('sheet-live-host');
  expect(host.querySelector('[data-part-not-loaded]')).not.toBeNull();
  expect(busy()).toBe('false');
  expect(client.getQueryState(['table-slice', 11, Period])?.isInvalidated).toBe(true);

  changedAfter = 2;
  fireEvent.click(host.querySelector('button') as HTMLButtonElement);
  await tick(10);
  expect(host.querySelector('[data-part-not-loaded]')).toBeNull();
  await tick(30_000);
  expect(requests).toHaveLength(2);
  expect(since(1)).toBe('1');
  expect(screen.getByTestId('sheet-live-banner')).toBeTruthy();
});

it.each([
  ['an answer without a body', () => Promise.resolve(new Response('null', { status: 200, headers: { 'Content-Type': 'application/json' } }))],
  ['no connection', () => Promise.reject(new TypeError('Failed to fetch'))],
])('%s to the first request is silent, and the chain asks again without a marker', async (_, first) => {
  const unhandled = vi.fn();
  process.on('unhandledRejection', unhandled);
  try {
    vi.mocked(fetch).mockImplementationOnce(first);
    const at = await page();
    vi.useFakeTimers();
    render(at(Period));
    await tick(10);
    arrive();
    await tick(10);
    // PERF-08: after a failure the next one is in 60 s.
    await tick(60_000);
    expect(requests).toHaveLength(1);
    expect(since(0)).toBeNull();
    vi.useRealTimers();
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(unhandled).not.toHaveBeenCalled();
  } finally {
    process.off('unhandledRejection', unhandled);
  }
});
