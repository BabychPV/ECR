import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import {
  DatabaseBusyAutoRetries,
  cancelAutosave,
  clearBusyRetry,
  isBusyRetryWaiting,
  scheduleAutosave,
  useDocumentPending,
} from '../autosave';
import {
  hasFailedSave,
  hasPending,
  pendingRejections,
  pendingSlice,
  putPendingEdit,
  resetPending,
  sendableEdits,
} from '../pendingStore';
import type { PendingEdit } from '../useCellPatch';
import { showApiError } from '@/shared/ui/notify';

vi.mock('@/shared/ui/notify', () => ({ showApiError: vi.fn() }));

/**
 * AN-123 (`R1-03` = `R2-01`): `409 ECR-DOC-4091` with `messageKey` `lockTimeout` - the server
 * did not wait for the lock (version transfer, large import), nothing was written.
 * This is NOT a final rejection: edits remain eligible for sending, autosave
 * retries them with backoff, the tab-close beacon is not blocked, no toast.
 *
 * ⛔ Before the fix `rejectionMarksOf` held the whole batch (`V-01`): there was no retry,
 * and closing the tab asked "Leave the page?" instead of the beacon.
 */

const Table = 4;
const Period = 202609;
const edit: PendingEdit = { rowKey: 'r1', columnCode: 'C1', value: 5, isEmpty: false, baseVersion: 'v1' };

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

function busy(): Response {
  return new Response(
    JSON.stringify({
      title: 'Зайнято',
      status: 409,
      detail: 'Data is busy',
      errorCode: 'ECR-DOC-4091',
      correlationId: 'c1',
      messageKey: 'err.ECR-DOC-4091.lockTimeout',
      sqlError: '1222',
    }),
    { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

function ok(): Response {
  return new Response(JSON.stringify({ appliedCells: 1, rowVersions: { r1: 'v2' }, validation: [] }), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Server: the first `busyCount` PATCHes are `409 lockTimeout`, then `200`. */
function mockServer(busyCount: number): ReturnType<typeof vi.fn> {
  let patches = 0;
  const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
    if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));
    patches += 1;

    return Promise.resolve(patches <= busyCount ? busy() : ok());
  });
  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

function patchCalls(fetchMock: ReturnType<typeof vi.fn>): unknown[][] {
  return fetchMock.mock.calls.filter((call) => (call[1] as RequestInit | undefined)?.method === 'PATCH');
}

/** Time stays put; only bring the server responses to completion (body parsing - promises). */
async function settle(): Promise<void> {
  for (let i = 0; i < 20; i += 1) await vi.advanceTimersByTimeAsync(0);
}

/** Advance the clock by `ms` and let responses arrive. */
async function advance(ms: number): Promise<void> {
  await vi.advanceTimersByTimeAsync(ms);
  await settle();
}

beforeEach(() => {
  vi.useFakeTimers();
  // Backoff jitter - lower bound (×0.5): the test does not depend on randomness.
  vi.spyOn(Math, 'random').mockReturnValue(0);
});

afterEach(() => {
  cancelAutosave();
  clearBusyRetry();
  resetPending();
  vi.mocked(showApiError).mockClear();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('AN-123: 409 lockTimeout повторюється з відступом, а не утримується', () => {
  it('перший PATCH 409 lockTimeout, повтор без участі людини — 200; сховище порожнє, тосту немає', async () => {
    const fetchMock = mockServer(1);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);

    expect(patchCalls(fetchMock)).toHaveLength(1);
    // ⛔ Mutation: remove `isTransientBusy` in `rejectionMarksOf` - the edit is held, `sendable` is empty.
    expect(pendingRejections(Table, Period).size).toBe(0);
    expect(sendableEdits(Table, Period)).toEqual([edit]);
    expect(isBusyRetryWaiting()).toBe(true);
    expect(showApiError).not.toHaveBeenCalled();

    // First backoff: 5 s × 0.5.
    await advance(2_500);

    expect(patchCalls(fetchMock)).toHaveLength(2);
    expect(hasPending()).toBe(false);
    expect(isBusyRetryWaiting()).toBe(false);
  });

  it('відступ росте: другий повтор не раніше 5 с після другої відмови', async () => {
    const fetchMock = mockServer(2);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);
    await advance(2_500);
    expect(patchCalls(fetchMock)).toHaveLength(2);

    // Second backoff: 10 s × 0.5 = 5 s - at 4.9 s there is no retry yet.
    await advance(4_900);
    expect(patchCalls(fetchMock)).toHaveLength(2);

    await advance(100);
    expect(patchCalls(fetchMock)).toHaveLength(3);
    expect(hasPending()).toBe(false);
  });

  // ✎ R5-G1 / G1-03: it used to be "the beacon goes, no prompt". The beacon, at the moment the data
  // is busy (a version transfer holds the lock for minutes), gets the same
  // `409 lockTimeout` and is silently lost. Now - the browser's native prompt and
  // a regular save after it; the edit is NOT held (the essence of AN-123
  // remains: `sendable` is not empty, the retry goes by itself).
  it('закриття вкладки після 409 lockTimeout: питання браузера, маячка немає, правка не утримана', async () => {
    const fetchMock = mockServer(1);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);

    const event = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true);
    expect(sendableEdits(Table, Period)).toEqual([edit]);
    const beacons = fetchMock.mock.calls.filter(
      (call) => (call[1] as RequestInit | undefined)?.keepalive === true,
    );
    expect(beacons).toHaveLength(0);
  });
});

/** `503 ECR-SYS-0503 databaseBusy` with `Retry-After` - as `ExceptionHandlingMiddleware` writes it (E1-04). */
function databaseBusy(retryAfter: string): Response {
  return new Response(
    JSON.stringify({
      title: 'Database temporarily unavailable',
      status: 503,
      errorCode: 'ECR-SYS-0503',
      correlationId: 'c2',
      messageKey: 'err.ECR-SYS-0503.databaseBusy',
    }),
    { status: 503, headers: { 'Content-Type': 'application/problem+json', 'Retry-After': retryAfter } },
  );
}

describe('X8-06: 503 ECR-SYS-0503 databaseBusy повторюється сам, не раніше Retry-After', () => {
  it('перший PATCH 503 з Retry-After 8 — повтор без участі людини через 8 с; тосту немає, правка не утримана', async () => {
    let patches = 0;
    const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));
      patches += 1;

      return Promise.resolve(patches === 1 ? databaseBusy('8') : ok());
    });
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);

    expect(patchCalls(fetchMock)).toHaveLength(1);
    // ⛔ Mutation: remove the `ECR-SYS-0503` branch in `isTransientBusy` - no retry (only `noteSaveFailed`).
    expect(isBusyRetryWaiting()).toBe(true);
    expect(pendingRejections(Table, Period).size).toBe(0);
    expect(sendableEdits(Table, Period)).toEqual([edit]);
    expect(showApiError).not.toHaveBeenCalled();

    // Own backoff is 2.5 s, but the server named 8 s: no retry earlier.
    // ⚠ The 8 s are counted from the 503 RESPONSE (at 500 ms, after the debounce), not from the edit:
    // the retry is at 8,500 ms from the start of the test.
    // ⛔ Mutation: bring back `status !== 429` in `retryAfterOf` - the retry is already at 2.5 s.
    await advance(7_900);
    expect(patchCalls(fetchMock)).toHaveLength(1);

    await advance(100);
    expect(patchCalls(fetchMock)).toHaveLength(2);
    expect(hasPending()).toBe(false);
    expect(isBusyRetryWaiting()).toBe(false);
  });

  it('503 іншого джерела (без ключа databaseBusy) — не минуще «зайнято»: повтор не планується', async () => {
    const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));

      return Promise.resolve(
        new Response(
          JSON.stringify({ title: 'Source unavailable', status: 503, errorCode: 'ECR-INT-0503', correlationId: 'c3' }),
          { status: 503, headers: { 'Content-Type': 'application/problem+json', 'Retry-After': '1' } },
        ),
      );
    });
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);

    expect(patchCalls(fetchMock)).toHaveLength(1);
    expect(isBusyRetryWaiting()).toBe(false);
    // The edit remains eligible for sending (5xx is transient, `saveErrors.ts`), but without an auto-retry.
    expect(sendableEdits(Table, Period)).toEqual([edit]);
  });
});

/**
 * R7-Y8 / Y8-02: `503 databaseBusy` is NOT retried indefinitely. The server gives it for a
 * command timeout too (`-2`), and that can be deterministic for the request itself (a large
 * paste at peak): a retry cures nothing, and the person sees "waiting" for hours with no
 * "Retry save". After `DatabaseBusyAutoRetries` retries - "the save did not arrive".
 *
 * Mutation: remove the limit in `holdRejectedEdits` - more PATCHes than 1 + limit,
 * `isBusyRetryWaiting()` stays `true`, `hasFailedSave` - `false`.
 */
describe('Y8-02: 503 databaseBusy — межа автоповторів, далі відмова людині', () => {
  it('постійний 503: рівно 1 + DatabaseBusyAutoRetries PATCH, далі повтору немає, зріз — «не збережено», правка ціла', async () => {
    const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));

      return Promise.resolve(databaseBusy('5'));
    });
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);
    expect(hasFailedSave(Table, Period)).toBe(false);

    // Backoffs with Retry-After 5 and jitter ×0.5: 5 + 5 + 10 + 15 + 15 = 50 s; with margin - 10 min.
    for (let i = 0; i < 20; i += 1) await advance(30_000);

    expect(patchCalls(fetchMock)).toHaveLength(1 + DatabaseBusyAutoRetries);
    expect(isBusyRetryWaiting()).toBe(false);
    expect(hasFailedSave(Table, Period)).toBe(true);
    // ⛔ Data is not lost: the edit is not held and not dropped - "Retry save" will deliver it.
    expect(sendableEdits(Table, Period)).toEqual([edit]);
    expect(pendingRejections(Table, Period).size).toBe(0);
  });

  it('контроль: 409 lockTimeout межі не має — після тієї самої кількості відмов повтор усе ще заплановано', async () => {
    const fetchMock = mockServer(Number.MAX_SAFE_INTEGER);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);

    for (let i = 0; i < 20; i += 1) await advance(30_000);

    expect(patchCalls(fetchMock).length).toBeGreaterThan(1 + DatabaseBusyAutoRetries);
    expect(isBusyRetryWaiting()).toBe(true);
    expect(hasFailedSave(Table, Period)).toBe(false);
  });
});

/**
 * Y8-03: `Retry-After` is the lower bound of the backoff, not its replacement. Before, `max(jitter, Retry-After)` with
 * a typical `Retry-After: 5` gave all clients exactly 5 s - the retry is synchronous.
 */
describe('Y8-03: розкид відступу додається поверх Retry-After', () => {
  async function firstRetryAfterMs(random: number): Promise<number[]> {
    vi.spyOn(Math, 'random').mockReturnValue(random);
    let patches = 0;
    const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));
      patches += 1;

      return Promise.resolve(patches === 1 ? databaseBusy('5') : ok());
    });
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(Table, Period, edit);
    scheduleAutosave();
    await advance(500);
    expect(patchCalls(fetchMock)).toHaveLength(1);

    // Minutes of observation from the 503 response: step 100 ms, record the moment of the retry.
    for (let t = 100; t <= 10_000; t += 100) {
      await advance(100);
      if (patchCalls(fetchMock).length === 2) return [t];
    }

    return [];
  }

  it('найбільший розкид відступає від Retry-After: повтор не раніше 5 с + розкиду', async () => {
    // ⛔ Mutation: bring back `Math.max(jittered, retryAfter)` - the retry is exactly at 5,000 ms for any jitter.
    const [late] = await firstRetryAfterMs(0.99);

    expect(late).toBeGreaterThan(5_100);
  });

  it('нульовий розкид — рівно Retry-After (нижня межа збережена)', async () => {
    const [early] = await firstRetryAfterMs(0);

    expect(early).toBe(5_000);
  });
});

/**
 * Y8-04: the success of ANOTHER slice does not cancel a scheduled retry. `clearBusyRetry` was global: slice A
 * got "busy", slice B saved - and A's retry vanished together with the plan.
 */
describe('Y8-04: повтор зайнятого зрізу переживає успіх іншого зрізу', () => {
  it('A: 503 → повтор заплановано; B успішно зберігся пізніше → A усе одно повторюється й зберігається', async () => {
    const calls: Record<number, number> = { 4: 0, 5: 0 };
    const fetchMock = vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') return Promise.resolve(new Response('{}'));
      const table = (JSON.parse(String(init.body)) as { tableInstanceId: number }).tableInstanceId;
      calls[table] = (calls[table] ?? 0) + 1;

      if (table === 4) return Promise.resolve(calls[4] === 1 ? databaseBusy('1') : ok());

      // Slice B responds AFTER A's failure (1 s after sending).
      return new Promise<Response>((resolve) => {
        setTimeout(() => resolve(ok()), 1_000);
      });
    });
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(4, Period, edit);
    putPendingEdit(5, Period, { ...edit, rowKey: 'r9' });
    scheduleAutosave();
    await advance(500);
    expect(isBusyRetryWaiting()).toBe(true);

    // B responded with success (500 + 1000 ms); A's retry (Retry-After 1 s + jitter) is still ahead or already passed.
    await advance(1_200);
    await advance(10_000);

    // ⛔ Mutation: bring back the global `clearBusyRetry()` on a slice's success - A is left with 1 PATCH and the edit in storage.
    expect(calls[4]).toBe(2);
    expect(pendingSlice(4, Period).size).toBe(0);
    expect(isBusyRetryWaiting()).toBe(false);
  });
});
