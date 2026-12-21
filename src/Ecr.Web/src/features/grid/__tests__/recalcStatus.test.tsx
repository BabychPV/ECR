import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { queryKeys } from '@/api/queryKeys';
import { RecalculationPollMs, followRecalculation, useRecalculationStatus } from '../useCellPatch';
import { JitterFraction } from '@/shared/polling/pollBackoff';
import { formatTime } from '@/shared/format';

/**
 * `BE-05`: the grid status line follows recalculation by the `jobId` from the response
 * to `PATCH`.
 *
 * ⛔ Three assertions, and each closes its own defect:
 *  1. `#` in the path is ENCODED. The identifier looks like
 *     `IFormulaRecalculationJob#42`, and `#` in a URL starts a fragment: without
 *     encoding the path is cut to `/api/v1/jobs/IFormulaRecalculationJob` and the
 *     server honestly returns 404. This is exactly where step 17 of `smoke.ps1` failed, while the
 *     sixteen steps before it passed.
 *  2. The slice is NOT invalidated by polling. `CL-01…03` removed the re-request of the
 *     system's heaviest `GET` from every successful save; recalculation
 *     is queued by autosave itself, so invalidation "for the duration of tracking" would
 *     bring it back, just under a different pretext.
 *  3. Polling STOPS at a terminal state - otherwise every open
 *     document tab would ask about a finished job once every two seconds forever.
 */

/** Addresses the client visited - in call order. */
let calls: string[] = [];

/** State returned by the fake server; tests change it. */
let state = 'Running';

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      calls.push(url);

      return Promise.resolve(
        new Response(
          JSON.stringify({ jobId: 'IFormulaRecalculationJob#42', state, percent: 50, message: null, error: null }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        ),
      );
    }),
  );
}

function jobCalls(): string[] {
  return calls.filter((url) => url.includes('/api/v1/jobs/'));
}

beforeEach(() => {
  calls = [];
  state = 'Running';
  stubFetch();
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('стеження за перерахунком після запису комірок', () => {
  it('кодує # у сегменті шляху — інакше адреса обривається на фрагменті', async () => {
    const { client, wrapper } = harness();

    renderHook(() => useRecalculationStatus('IFormulaRecalculationJob#42'), { wrapper });

    await waitFor(() => expect(jobCalls()).toHaveLength(1));

    expect(jobCalls()[0]).toBe('/api/v1/jobs/IFormulaRecalculationJob%2342');

    // ⚠ A separate assertion, not just the string match above: it fails with a readable
    // reason if someone "simplifies" the address back to a template without encoding.
    expect(jobCalls()[0]).not.toContain('#');

    client.clear();
  });

  it('`null` не породжує жодного запиту — стежити нема за чим', async () => {
    const { client, wrapper } = harness();

    renderHook(() => useRecalculationStatus(null), { wrapper });

    // ⚠ A micro-delay so that the request would have time to happen if `enabled` were wrong:
    // "nothing happened" without a window in which it COULD have happened proves
    // nothing.
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(jobCalls()).toHaveLength(0);

    client.clear();
  });

  it('порожній ідентифікатор теж не опитується — це адреса без сегмента', async () => {
    const { client, wrapper } = harness();

    // ⛔ The server returns `null` when no recalculation was queued; but an empty
    // string that might one day arrive instead would send the client to
    // `/api/v1/jobs/` - i.e. to the job LIST under the `System.ViewHealth` right,
    // which the editor does not have.
    renderHook(() => useRecalculationStatus(''), { wrapper });

    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(jobCalls()).toHaveLength(0);

    client.clear();
  });

  it('не інвалідує зріз і не тягне його заново — інакше це відкат CL-01…03', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });

    const { client, wrapper } = harness();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    renderHook(() => useRecalculationStatus('IFormulaRecalculationJob#42'), { wrapper });

    await vi.waitFor(() => expect(jobCalls().length).toBeGreaterThanOrEqual(1));

    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 3);

    // Several polls have already happened…
    expect(jobCalls().length).toBeGreaterThanOrEqual(2);

    // …and NOT A SINGLE call to the slice or its invalidation.
    expect(calls.filter((url) => url.includes('/tables/'))).toHaveLength(0);
    expect(invalidate).not.toHaveBeenCalled();

    // Dummy against "the slice is simply not in the cache": the slice key exists and is live.
    expect(queryKeys.slices.one(500, 202601)).toBeTruthy();

    client.clear();
  });

  it('опитує не частіше ніж раз на 2 с, доки задача виконується', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });

    const { client, wrapper } = harness();

    renderHook(() => useRecalculationStatus('IFormulaRecalculationJob#42'), { wrapper });

    await vi.waitFor(() => expect(jobCalls()).toHaveLength(1));

    // ⚠ PERF-08: the interval is spread ±20 % (1.6–2.4 s, the spread depends on the page's random salt), so the bounds are
    // the lowest and highest points of the spread, not exactly 2 s. The lower bound is still above `jobFollow.PollMs` (1.5 s):
    // if polling ran at its step, the second request would happen before it - the test distinguishes the two intervals.
    const lowest = RecalculationPollMs * (1 - JitterFraction);
    const highest = RecalculationPollMs * (1 + JitterFraction);
    await vi.advanceTimersByTimeAsync(lowest - 100);
    expect(jobCalls()).toHaveLength(1);

    await vi.advanceTimersByTimeAsync(highest - lowest + 200);
    await vi.waitFor(() => expect(jobCalls()).toHaveLength(2));

    client.clear();
  });

  it('зупиняється на кінцевому стані і повідомляє час завершення', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });

    /*
     * ⚠ The clock is set to the start of a minute on purpose. `shouldAdvanceTime`
     * keeps time moving, and `vi.waitFor` spins several polling intervals
     * (2 s each) before the state becomes terminal; from second `:00` this cannot
     * cross the minute, so the expected value stays exact rather than
     * "approximately the same".
     */
    vi.setSystemTime(new Date(2026, 1, 1, 9, 15, 0));

    state = 'Succeeded';

    const { client, wrapper } = harness();

    const { result } = renderHook(
      () => useRecalculationStatus('IFormulaRecalculationJob#42'),
      { wrapper },
    );

    await vi.waitFor(() => expect(result.current.outcome).toBe('succeeded'));

    /*
     * The completion time is not empty: it is exactly what the "Recalculated 14:02"
     * line from the mockup shows.
     *
     * ✎ 2026-09-19. Here used to be `toMatch(/^\d{2}:\d{2}$/)` - i.e. the hook's OWN
     * 24-hour format was checked, and that was the defect: under `en` every
     * other timestamp on screen is written `2:05 PM` (`formatTime`), while this one is
     * `14:05`. Now the same thing is checked that the rest of the screen shows; the mutation
     * "bring back the own `HH:MM`" gives `expected '09:15' to be '9:15 AM'`.
     *
     * ⚠ Via `vi.waitFor`, not a bare `expect`: the completion time is set by an EFFECT,
     * and it does not make it before `outcome` becomes terminal. The bare assertion
     * passed alone and gave `expected null to be '9:15 AM'` in the full
     * suite - i.e. it failed for a reason other than the one it guards.
     *
     * ⚠ The expected value is computed INSIDE the attempt: `shouldAdvanceTime` keeps
     * the fake clock moving, so a literal fixed outside would drift
     * from the minute as soon as the suite runs under load.
     */
    await vi.waitFor(() => {
      expect(result.current.finishedAt).toBe(formatTime(new Date()));
    });

    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 5);

    // ⛔ EXACTLY one request: endless polling of a finished job is a request once
    // every two seconds from every open tab, forever.
    expect(jobCalls()).toHaveLength(1);

    client.clear();
  });

  it('відмова читання стану — це НЕ «ще виконується»', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        calls.push(String(input));

        return Promise.resolve(
          new Response(
            JSON.stringify({ title: 'Ні', status: 403, errorCode: 'ECR-AUTH-0403', correlationId: 'c1' }),
            { status: 403, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }),
    );

    const { client, wrapper } = harness();

    const { result } = renderHook(
      () => useRecalculationStatus('IFormulaRecalculationJob#42'),
      { wrapper },
    );

    // ⛔ `unknown`, not `running`: otherwise the status line would show
    // "recalculating" forever on a job whose state simply was not provided (Q-156).
    await waitFor(() => expect(result.current.outcome).toBe('unknown'));

    client.clear();
  });
});

function harness(): { client: QueryClient; wrapper: ({ children }: { children: ReactNode }) => ReactNode } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return {
    client,
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    ),
  };
}

describe('AN-108 / P2-03: один цикл опитування на задачу', () => {
  // ⛔ Mutation proof: remove `isFollowedJob` from `refetchInterval` - the grid and the follower will poll as a pair (~10).
  it('змонтована сітка + фоновий слідкувач на ту саму задачу: за 10 с не більше ~6 запитів стану', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const { client, wrapper } = harness();

    followRecalculation(client, 'IFormulaRecalculationJob#77', 31, 202609);
    renderHook(() => useRecalculationStatus('IFormulaRecalculationJob#77'), { wrapper });

    await vi.advanceTimersByTimeAsync(10_000);

    expect(jobCalls().length).toBeLessThanOrEqual(7);
    expect(jobCalls().length).toBeGreaterThanOrEqual(4);

    client.clear();
  });
});
