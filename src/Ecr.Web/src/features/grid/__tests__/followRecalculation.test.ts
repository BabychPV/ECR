import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, describe, expect, it, onTestFinished, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import { RecalculationPollMs, followRecalculation, isFollowedJob, settleRecalculation } from '../useCellPatch';
import { CalcStatusIdlePollMs, calcStatusPollMs, jobSeenAfterSaveOf, setCalcStatusIfNotNewer } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { lastSavedAtOf, noteSavedCells } from '@/features/documents/issues/savedEdits';
import type { DocumentCalcStatus } from '@/features/documents/calcStatus/calcStatusModel';

/**
 * N-1 (RC15): after an edit on one sheet, the slices of the document's OTHER tables (Rollup on "Contract") do not
 * stay with pre-recalculation values, even when the grid that started the job is already unmounted.
 */
const other = queryKeys.slices.one(900, 202609);
const foreignPeriod = queryKeys.slices.one(901, 202610);

function clientWithSlices(): QueryClient {
  const client = new QueryClient();
  client.setQueryData(other, { rows: [] });
  client.setQueryData(foreignPeriod, { rows: [] });
  return client;
}

const stale = (client: QueryClient, key: readonly unknown[]): boolean =>
  client.getQueryState(key)?.isInvalidated === true;

/**
 * A slice that a grid shows; returns how many times it was read again. ⚠ `stale` says nothing about WHICH months a job wrote: every
 * invalidation marks the slices of all other months too, only without a request (`invalidateScopes`). What is on the screen changes by a request.
 */
function shown(client: QueryClient, queryKey: readonly unknown[]): () => number {
  let reads = 0;
  const observer = new QueryObserver(client, {
    queryKey,
    queryFn: () => {
      reads += 1;
      return Promise.resolve({ rows: [] });
    },
    staleTime: Infinity,
  });
  onTestFinished(observer.subscribe(() => undefined));
  return () => reads;
}

/**
 * ✎ integ-issues-stale-header-2: the end of an edit job that wrote nothing re-reads only `calc-status` (the methodology
 * auto-recalculation is started by the formula job itself) — no slices, no lists.
 */
const invalidatedKeys = (spy: { mock: { calls: unknown[][] } }): unknown[] =>
  spy.mock.calls.map(([filters]) => (filters as { queryKey?: unknown } | undefined)?.queryKey);
const calcStatusOnly = (documentId: number, periodKey: number): unknown[] => [['document', documentId, periodKey, 'calc-status']];

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('перерахунок скидає зрізи документа', () => {
  it('settleRecalculation: зріз іншого аркуша застарів, інший період - ні; повтор задачі ігнорується', async () => {
    const client = clientWithSlices();
    expect(settleRecalculation(client, 'job#1', 7, 202609)).toBe(true);
    await vi.waitFor(() => expect(stale(client, other)).toBe(true));
    expect(stale(client, foreignPeriod)).toBe(false);
    expect(settleRecalculation(client, 'job#1', 7, 202609)).toBe(false);
  });

  it('followRecalculation: задача завершилась без жодної змонтованої сітки - зрізи застарілі', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify({ state: 'Succeeded' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })),
    );
    const client = clientWithSlices();
    followRecalculation(client, 'job#2', 7, 202609);
    await vi.waitFor(() => expect(stale(client, other)).toBe(true));
  });

  it('серія швидких правок: один слідкувач, одна фінальна інвалідація після останньої задачі', async () => {
    vi.useFakeTimers();
    const finished = new Set<string>();
    const calls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const id = decodeURIComponent(String(input).split('/').pop() ?? '');
        calls.push(id);
        return new Response(JSON.stringify({ state: finished.has(id) ? 'Succeeded' : 'Running' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const client = clientWithSlices();
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    for (let i = 1; i <= 5; i += 1) followRecalculation(client, `burst#${i}`, 11, 202609);

    // All five jobs except the last have finished - too early to reset the slices.
    for (let i = 1; i <= 4; i += 1) finished.add(`burst#${i}`);
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 3);
    expect(invalidate).not.toHaveBeenCalled();
    // One watcher: one request per tick, and only about the last job.
    // (the first request goes out synchronously at watcher start, before the remaining edits)
    expect(new Set(calls.slice(1))).toEqual(new Set(['burst#5']));
    expect(calls.length).toBeLessThanOrEqual(5);

    finished.add('burst#5');
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 2);
    const afterFinish = invalidate.mock.calls.length;
    expect(afterFinish).toBeGreaterThan(0);
    const polled = calls.length;
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 5);
    expect(calls.length).toBe(polled); // the watcher finished
    expect(invalidate.mock.calls.length).toBe(afterFinish); // no second invalidation appeared
    expect(stale(client, other)).toBe(true);
  });
});

/** A server that answers "still running" and counts job-status requests. */
function stubRunning(): string[] {
  const calls: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      calls.push(String(input));
      return new Response(JSON.stringify({ state: 'Running' }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
  return calls;
}

describe('AN-108 / P2-03: слідкувач не опитує даремно', () => {
  afterEach(() => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' });
  });

  // ⛔ Mutation proof: remove the visibility wait in `followRecalculation` — requests will go out from a hidden tab too.
  it('прихована вкладка — нуль запитів; повернення у вкладку відновлює опитування', async () => {
    vi.useFakeTimers();
    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'hidden' });
    const calls = stubRunning();
    const client = clientWithSlices();

    followRecalculation(client, 'hidden#1', 21, 202609);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(calls).toHaveLength(0);
    expect(isFollowedJob('hidden#1')).toBe(true);

    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' });
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(RecalculationPollMs);
    expect(calls.length).toBeGreaterThan(0);
  });

  it('загальна стеля часу: безперервна серія нових задач не тримає слідкувача вічно', async () => {
    vi.useFakeTimers();
    const calls = stubRunning();
    const client = clientWithSlices();

    followRecalculation(client, 'cap#0', 22, 202609);
    // A new job every 3 s resets the attempt counter (the last one is placed at second 597); the 10-minute ceiling must
    // fire all the same — without it the watcher would live 2 more minutes after the last job.
    for (let i = 1; i <= 199; i += 1) {
      followRecalculation(client, `cap#${String(i)}`, 22, 202609);
      await vi.advanceTimersByTimeAsync(3_000);
    }
    await vi.advanceTimersByTimeAsync(10_000);
    expect(isFollowedJob('cap#199')).toBe(false);
    const polled = calls.length;
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 5);
    expect(calls.length).toBe(polled);
  });

  it('слідкувач пішов без кінцевого стану — ключ задачі інвалідовано, сітка підхопить опитування', async () => {
    vi.useFakeTimers();
    stubRunning();
    const client = clientWithSlices();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    followRecalculation(client, 'gone#1', 23, 202609);
    // PERF-08: the pause between polls is spread ±20 %, so 60 attempts take up to 60 * 1.2 * RecalculationPollMs;
    // we take a margin (75 pauses), staying well under the overall FollowMaxMs ceiling.
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 75);

    expect(isFollowedJob('gone#1')).toBe(false);
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['job', 'gone#1'], exact: true });
  });
});

/** A server that answers "done" with the given `writtenCount` and counts slice requests. */
function stubSucceeded(writtenCount: number | null): string[] {
  const slices: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/tables/')) slices.push(url);
      return new Response(JSON.stringify({ state: 'Succeeded', effectiveState: null, writtenCount }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
  return slices;
}

describe('AN-108 / P2-02: перерахунок, що нічого не записав, зрізів не чіпає', () => {
  // ⛔ Mutation proof: remove the `nothingWritten` branch in `settleRecalculation` — the slice becomes stale.
  it('settleRecalculation з writtenCount = 0 — зрізи не застарівають; з null чи > 0 — застарівають', async () => {
    const zero = clientWithSlices();
    const invalidate = vi.spyOn(zero, 'invalidateQueries');
    expect(settleRecalculation(zero, 'none#1', 31, 202609, 0)).toBe(true);
    expect(invalidatedKeys(invalidate)).toEqual(calcStatusOnly(31, 202609));
    expect(stale(zero, other)).toBe(false);
    expect(settleRecalculation(zero, 'none#1', 31, 202609, 0)).toBe(false);

    const unknown = clientWithSlices();
    expect(settleRecalculation(unknown, 'unknown#1', 31, 202609, null)).toBe(true);
    await vi.waitFor(() => expect(stale(unknown, other)).toBe(true));

    const some = clientWithSlices();
    expect(settleRecalculation(some, 'some#1', 31, 202609, 4)).toBe(true);
    await vi.waitFor(() => expect(stale(some, other)).toBe(true));
  });

  // L3: the formula job is one per document and writes to several periods.
  // ⛔ Mutation proof: return `[periodKey]` instead of `writtenPeriods` - tests 1 and 2 turn red.
  describe('L3: writtenPeriods', () => {
    const p1 = queryKeys.slices.one(910, 202609);
    const p2 = queryKeys.slices.one(911, 202610);
    const p3 = queryKeys.slices.one(912, 202611);

    /** Which slices the FIRST (re-requesting) invalidation call covers - synchronously, without racing the second pass. */
    function firstPassScope(client: QueryClient, run: () => void): Set<readonly unknown[]> {
      const spy = vi.spyOn(client, 'invalidateQueries');
      run();
      const first = spy.mock.calls[0]?.[0] as { predicate?: (q: unknown) => boolean } | undefined;
      const hit = new Set<readonly unknown[]>();
      for (const key of [p1, p2, p3]) {
        const query = client.getQueryCache().find({ queryKey: key });
        if (first?.predicate?.(query) === true) hit.add(key);
      }
      return hit;
    }

    function clientWithPeriods(): QueryClient {
      const client = new QueryClient();
      for (const key of [p1, p2, p3]) client.setQueryData(key, { rows: [] });
      return client;
    }

    it('записано в двох періодах - обидва перечитуються, третій і період правки без записів - ні', () => {
      const client = clientWithPeriods();
      const hit = firstPassScope(client, () => {
        settleRecalculation(client, 'multi#1', 7, 202611, 5, [202609, 202610]);
      });
      expect(hit.has(p1)).toBe(true);
      expect(hit.has(p2)).toBe(true);
      expect(hit.has(p3)).toBe(false);
    });

    it('період правки теж у списку - перечитується разом з іншими', () => {
      const client = clientWithPeriods();
      const hit = firstPassScope(client, () => {
        settleRecalculation(client, 'multi#2', 7, 202611, 3, [202610, 202611]);
      });
      expect([...hit]).toEqual([p2, p3]);
    });

    it('невідомо (undefined, null, порожньо) - перечитується лише період правки, як раніше', () => {
      for (const [i, periods] of [undefined, null, []].entries()) {
        const client = clientWithPeriods();
        const hit = firstPassScope(client, () => {
          settleRecalculation(client, `unknown-periods#${String(i)}`, 7, 202610, 2, periods);
        });
        expect([...hit]).toEqual([p2]);
      }
    });

    it('writtenCount = 0 - нічого не перечитується, навіть якщо періоди передано', () => {
      const client = clientWithPeriods();
      const spy = vi.spyOn(client, 'invalidateQueries');
      settleRecalculation(client, 'zero-periods#1', 7, 202610, 0, [202609]);
      expect(invalidatedKeys(spy)).toEqual(calcStatusOnly(7, 202610));
    });

    it('є старіша невраховане задача того ж періоду правки - період правки перечитується попри список', () => {
      vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => undefined)));
      const client = clientWithPeriods();
      followRecalculation(client, 'older#1', 7, 202611);
      followRecalculation(client, 'older#2', 7, 202611);
      const hit = firstPassScope(client, () => {
        settleRecalculation(client, 'older#2', 7, 202611, 4, [202609]);
      });
      expect([...hit]).toEqual([p1, p3]);
    });
  });

  it('слідкувач: задача завершилась з writtenCount = 0 — нуль запитів зрізів, зріз не застарів', async () => {
    vi.useFakeTimers();
    const slices = stubSucceeded(0);
    const client = clientWithSlices();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    followRecalculation(client, 'zero#1', 32, 202609);
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 2);

    expect(isFollowedJob('zero#1')).toBe(false);
    expect(slices).toHaveLength(0);
    expect(invalidatedKeys(invalidate)).toEqual(calcStatusOnly(32, 202609));
    expect(stale(client, other)).toBe(false);
  });

  it('слідкувач перейшов зі старішої задачі на нову, що нічого не записала, — зрізи все одно перечитуються', async () => {
    vi.useFakeTimers();
    const finished = new Set<string>();
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const id = decodeURIComponent(String(input).split('/').pop() ?? '');
        const done = finished.has(id);
        return new Response(
          JSON.stringify({ state: done ? 'Succeeded' : 'Running', writtenCount: done ? 0 : null }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }),
    );
    const client = clientWithSlices();

    // The first job (could have written) was left without a final state: the watcher moved to the second.
    followRecalculation(client, 'older#1', 33, 202609);
    followRecalculation(client, 'newer#2', 33, 202609);
    finished.add('newer#2');
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 3);

    expect(isFollowedJob('newer#2')).toBe(false);
    expect(stale(client, other)).toBe(true);
  });
});

/** P2-07: the memory of accounted jobs does not grow without bound over the tab's lifetime. */
describe('P2-07: settledJobs обмежено', () => {
  it('300 задач: найстаріша забута (її повтор знову враховується), найсвіжіша пам’ятається', () => {
    const client = new QueryClient();

    for (let i = 0; i < 300; i += 1) expect(settleRecalculation(client, `cap#${String(i)}`, 77, 202609, 3)).toBe(true);

    // ⛔ Mutation: remove the truncation — `cap#0` is still in the map, the repeat gives `false`.
    expect(settleRecalculation(client, 'cap#0', 77, 202609, 3)).toBe(true);
    expect(settleRecalculation(client, 'cap#299', 77, 202609, 3)).toBe(false);
  });
});

describe('✎ perf phase 2: слідкувач правки чекає задачу на сервері (…/settle)', () => {
  it('один запит …/settle замість опитування /jobs і окремого calc-status: стан розрахунку з відповіді — у кеші, без перезапиту', async () => {
    const urls: string[] = [];
    const calcStatus = { calculatedAt: '2026-09-01T00:00:00Z', resultsStale: false, activeJobs: [{ jobId: 'm#1', state: 'Queued' }], staleMonths: [] };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        urls.push(String(input));
        return new Response(JSON.stringify({ job: { jobId: 'cell#1', state: 'Succeeded', writtenCount: 2, writtenPeriods: [202609] }, calcStatus }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const client = clientWithSlices();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    followRecalculation(client, 'cell#1', 31, 202609, { settle: true });

    await vi.waitFor(() => expect(stale(client, other)).toBe(true));
    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/v1/documents/31/jobs/cell%231/settle?periodKey=202609&waitMs=');
    expect(client.getQueryData(['document', 31, 202609, 'calc-status'])).toEqual(calcStatus);
    expect(invalidatedKeys(invalidate)).not.toContainEqual(['document', 31, 202609, 'calc-status']);
  });

  // ⛔ Mutation proof: remove the `markRecalcSeenAfterSave` call in `settleJob` — the chip polls calc-status every 3 s for 20 s more.
  it('після …/settle чип не чекає задачу правки: вікно «після збереження» закрито, лишається тільки рідке питання сторінки у спокої (G17)', async () => {
    const quiet = { calculatedAt: '2026-09-01T00:00:00Z', resultsStale: false, activeJobs: [], staleMonths: [] };
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify({ job: { jobId: 'seen#1', state: 'Succeeded', writtenCount: 1, writtenPeriods: [202609] }, calcStatus: quiet }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    );
    noteSavedCells(33, 900, 202609, [{ rowKey: 'r1', cells: [{ columnCode: 'C1' }] }]);
    const savedAt = lastSavedAtOf(33);
    const client = clientWithSlices();

    followRecalculation(client, 'seen#1', 33, 202609, { settle: true });

    await vi.waitFor(() => expect(jobSeenAfterSaveOf(33)).toBe(savedAt));
    expect(calcStatusPollMs(quiet as unknown as DocumentCalcStatus, false, savedAt, Date.now(), jobSeenAfterSaveOf(33))).toBe(CalcStatusIdlePollMs);
  });

  it('без settle — як раніше: GET /jobs/{id} і перечитати calc-status після кінця', async () => {
    const urls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        urls.push(String(input));
        return new Response(JSON.stringify({ state: 'Succeeded', writtenCount: 0 }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const client = clientWithSlices();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    followRecalculation(client, 'row#1', 32, 202609);

    await vi.waitFor(() => expect(invalidatedKeys(invalidate)).toEqual(calcStatusOnly(32, 202609)));
    expect(urls[0]).toContain('/api/v1/jobs/row%231');
  });
});

describe('F199: the formulas of another edit of the same person are followed too', () => {
  const job = (jobId: string, kind: string, state = 'Queued', own = true) => ({ jobId, kind, state, own });
  const stateWith = (...activeJobs: unknown[]) => ({ calculatedAt: null, resultsStale: false, activeJobs, staleMonths: [] });

  /**
   * Answers `…/settle` job by job and returns the ids in the order they were asked about; a job without an answer never ends.
   * `written` - the months a job wrote (September, if not named); `held` - what the answer about a job waits for.
   */
  function stubSettle(
    answers: Record<string, { state: string; calcStatus: unknown }>,
    written: Record<string, readonly number[]> = {},
    held: Record<string, Promise<void>> = {},
  ): string[] {
    const asked: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const id = decodeURIComponent(/\/jobs\/([^/?]+)/.exec(String(input))?.[1] ?? '');
        asked.push(id);
        const answer = answers[id];
        if (answer === undefined) return new Promise<Response>(() => undefined);
        await held[id];
        return new Response(
          JSON.stringify({ job: { jobId: id, state: answer.state, writtenCount: 1, writtenPeriods: written[id] ?? [202609] }, calcStatus: answer.calcStatus }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }),
    );
    return asked;
  }

  // ⛔ Mutation: follow only the kind `auto` - the second job is never asked about, and its numbers wait for the next poll.
  it('the job has ended and formulas of the same person are still queued: they are asked about next', async () => {
    const asked = stubSettle({ 'own#1': { state: 'Succeeded', calcStatus: stateWith(job('own#2', 'formulas')) } });

    followRecalculation(clientWithSlices(), 'own#1', 61, 202609, { settle: true });

    await vi.waitFor(() => expect(asked).toEqual(['own#1', 'own#2']));
  });

  it('formulas of somebody else are left to the state of the document', async () => {
    const asked = stubSettle({ 'own#3': { state: 'Succeeded', calcStatus: stateWith(job('other#1', 'formulas', 'Queued', false)) } });

    followRecalculation(clientWithSlices(), 'own#3', 62, 202609, { settle: true });

    await vi.waitFor(() => expect(asked).toHaveLength(1));
    await vi.waitFor(() => expect(isFollowedJob('own#3')).toBe(false));
    expect(asked).toEqual(['own#3']);
  });

  // ⛔ Mutation: follow the formulas while the asked job still runs - two live jobs send the page to and fro without a pause.
  it('two live jobs: the page stays with the one it asks about', async () => {
    vi.useFakeTimers();
    const answers: Record<string, { state: string; calcStatus: unknown }> = {
      'own#4': { state: 'Queued', calcStatus: stateWith(job('own#4', 'formulas'), job('own#5', 'formulas')) },
      'own#5': { state: 'Queued', calcStatus: stateWith(job('own#4', 'formulas'), job('own#5', 'formulas')) },
    };
    const asked = stubSettle(answers);

    followRecalculation(clientWithSlices(), 'own#4', 63, 202609, { settle: true });

    for (let i = 0; i < 10; i += 1) await vi.advanceTimersByTimeAsync(20);
    expect(asked).toEqual(['own#4']);

    // ⚠ The job ends here: a follower left asleep would ask the `fetch` of a later test.
    answers['own#4'] = { state: 'Succeeded', calcStatus: stateWith() };
    for (let i = 0; i < 60 && isFollowedJob('own#4'); i += 1) await vi.advanceTimersByTimeAsync(500);
    expect(isFollowedJob('own#4')).toBe(false);
    expect(new Set(asked)).toEqual(new Set(['own#4']));
  });

  /** Two months of one document: the job of September ends while the one of October is still followed for October, which ends when told to. */
  function twoMonths(documentId: number, first: string, second: string, firstWrote: readonly number[]) {
    let end: () => void = () => undefined;
    const secondEnds = new Promise<void>((resolve) => { end = resolve; });
    const answer = (jobId: string, writtenPeriods: readonly number[], calcStatus: unknown): Response =>
      new Response(JSON.stringify({ job: { jobId, state: 'Succeeded', writtenCount: 1, writtenPeriods }, calcStatus }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (decodeURIComponent(String(input)).includes(`/jobs/${first}/`)) return answer(first, firstWrote, stateWith(job(second, 'formulas')));
        await secondEnds;
        return answer(second, [202610], stateWith());
      }),
    );
    const client = clientWithSlices();
    followRecalculation(client, second, documentId, 202610, { settle: true });
    followRecalculation(client, first, documentId, 202609, { settle: true });
    return { client, end };
  }

  // ⛔ Mutation: follow the next job before the ended one is settled - September keeps the numbers from before its own calculation.
  it('each month re-reads what its own job wrote, although the job of the other month is still running', async () => {
    const { client, end } = twoMonths(71, 'own#71', 'own#72', [202609]);
    const september = shown(client, other);
    const october = shown(client, foreignPeriod);

    await vi.waitFor(() => expect(isFollowedJob('own#71')).toBe(false));
    end();

    await vi.waitFor(() => expect(october()).toBe(1));
    await vi.waitFor(() => expect(september(), 'the slice of September').toBe(1));
  });

  // ⛔ The same mutation. The answer about September was read while the job of October still ran, and comes after October has settled it.
  it('a month re-reads what its own job wrote, although the job it names next has already been settled for the other month', async () => {
    let answerFirst: () => void = () => undefined;
    const held = new Promise<void>((resolve) => { answerFirst = resolve; });
    const asked = stubSettle({
      'own#77': { state: 'Succeeded', calcStatus: stateWith(job('own#78', 'formulas')) },
      'own#78': { state: 'Succeeded', calcStatus: stateWith() },
    }, { 'own#78': [202610] }, { 'own#77': held });
    const client = clientWithSlices();
    const september = shown(client, other);
    const october = shown(client, foreignPeriod);

    followRecalculation(client, 'own#77', 74, 202609, { settle: true });
    followRecalculation(client, 'own#78', 74, 202610, { settle: true });
    await vi.waitFor(() => expect(october()).toBe(1));
    expect([asked, september()]).toEqual([['own#77', 'own#78'], 0]);
    answerFirst();

    await vi.waitFor(() => expect(september()).toBe(1));
  });

  // ⛔ Mutation: ask again for the month of the follower only - the chip of September shows the ended job until the page is opened anew.
  it('the state of the other month that names the ended job is asked again', async () => {
    const { client, end } = twoMonths(72, 'own#73', 'own#74', [202609]);
    const september = ['document', 72, 202609, 'calc-status'];

    await vi.waitFor(() => expect(client.getQueryData(september)).toMatchObject({ activeJobs: [{ jobId: 'own#74' }] }));
    expect(stale(client, september)).toBe(false);
    end();

    await vi.waitFor(() => expect(stale(client, september)).toBe(true));
  });

  // ⛔ The same mutation. The person saved in September and opened October: only the first job knows that it wrote October.
  it('the other months that the first job wrote are re-read too, when the page goes on to the next job', async () => {
    const asked = stubSettle({
      'own#75': { state: 'Succeeded', calcStatus: stateWith(job('own#76', 'formulas')) },
      'own#76': { state: 'Succeeded', calcStatus: stateWith() },
    }, { 'own#75': [202609, 202610] });
    const client = clientWithSlices();
    const october = shown(client, foreignPeriod);

    followRecalculation(client, 'own#75', 73, 202609, { settle: true });

    await vi.waitFor(() => expect(asked).toEqual(['own#75', 'own#76']));
    await vi.waitFor(() => expect(october(), 'the slice of October').toBe(1));
    await vi.waitFor(() => expect(isFollowedJob('own#76')).toBe(false));
  });
});

describe('✎ огляд #1078: settle — відкладання в черзі, позначка лише свого збереження, порядок знімків', () => {
  // ⛔ Mutation: return `if (settle && Date.now() - askedAt >= 1_000) continue;` (without `!lastQueued`) — the second request goes out at once.
  it('задача в черзі: наступний …/settle не раніше ніж за ~2 с, навіть якщо сервер чекав', async () => {
    const realNow = Date.now.bind(Date);
    let shift = 0;
    vi.spyOn(Date, 'now').mockImplementation(() => realNow() + shift);
    const urls: string[] = [];
    const calcStatus = { calculatedAt: null, resultsStale: false, activeJobs: [], staleMonths: [] };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        urls.push(String(input));
        shift += 1_500; // the server "waited" 1.5 s
        return new Response(JSON.stringify({ job: { jobId: 'q#1', state: 'Queued', percent: 0 }, calcStatus }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );

    followRecalculation(clientWithSlices(), 'q#1', 35, 202609, { settle: true });

    await vi.waitFor(() => expect(urls).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 400));
    expect(urls).toHaveLength(1);
    vi.mocked(Date.now).mockRestore();
  });

  // ⛔ Mutation: in `markRecalcSeenAfterSave` mark `lastSavedAtOf(documentId)` without checking — red.
  it('задача СТАРШОГО збереження дочекалась — новіше збереження далі чекає свою задачу', async () => {
    let release: (value: Response) => void = () => undefined;
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { release = resolve; })));
    noteSavedCells(36, 900, 202609, [{ rowKey: 'r1', cells: [{ columnCode: 'C1' }] }]);
    followRecalculation(clientWithSlices(), 'old#1', 36, 202609, { settle: true });
    await vi.waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());

    await new Promise((resolve) => setTimeout(resolve, 5));
    noteSavedCells(36, 900, 202609, [{ rowKey: 'r2', cells: [{ columnCode: 'C1' }] }]);
    const newer = lastSavedAtOf(36);
    release(new Response(JSON.stringify({
      job: { jobId: 'old#1', state: 'Succeeded', writtenCount: 1, writtenPeriods: [202609] },
      calcStatus: { calculatedAt: null, resultsStale: false, activeJobs: [], staleMonths: [] },
    }), { status: 200, headers: { 'Content-Type': 'application/json' } }));

    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(jobSeenAfterSaveOf(36)).not.toBe(newer);
  });

  // ⛔ Mutation: remove `if (updatedAt > askedAt) return false;` — the older snapshot overwrites the newer one.
  it('стан розрахунку з відповіді не перезаписує знімок, оновлений після старту запиту', () => {
    const client = new QueryClient();
    const older = { calculatedAt: null, resultsStale: true, activeJobs: [], staleMonths: [] } as unknown as DocumentCalcStatus;
    const newer = { calculatedAt: '2099-01-01T00:00:00Z', resultsStale: false, activeJobs: [], staleMonths: [] } as unknown as DocumentCalcStatus;
    const askedAt = Date.now() - 1_000;
    client.setQueryData(['document', 37, 202609, 'calc-status'], newer);

    expect(setCalcStatusIfNotNewer(client, 37, 202609, older, askedAt)).toBe(false);
    expect(client.getQueryData(['document', 37, 202609, 'calc-status'])).toBe(newer);
    expect(setCalcStatusIfNotNewer(client, 37, 202609, older, Date.now() + 1)).toBe(true);
  });
});
