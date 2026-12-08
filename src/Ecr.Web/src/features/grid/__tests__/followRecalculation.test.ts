import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import { RecalculationPollMs, followRecalculation, isFollowedJob, settleRecalculation } from '../useCellPatch';
import { calcStatusPollMs, jobSeenAfterSaveOf, setCalcStatusIfNotNewer } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { lastSavedAtOf, noteSavedCells } from '@/features/documents/issues/savedEdits';
import type { DocumentCalcStatus } from '@/features/documents/calcStatus/calcStatusModel';

/**
 * N-1 (RC15): після правки на одному аркуші зрізи ІНШИХ таблиць документа (Rollup на «Contract») не
 * лишаються зі значеннями до перерахунку, навіть коли сітка, що поставила задачу, вже розмонтована.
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
 * ✎ integ-issues-stale-header-2: кінець задачі правки, що нічого не записала, перечитує лише `calc-status` (автоперерахунок
 * методологій ставить сама задача формул) — ні зрізів, ні переліків.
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

    // Усі п'ять задач, крім останньої, завершились - зрізи скидати рано.
    for (let i = 1; i <= 4; i += 1) finished.add(`burst#${i}`);
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 3);
    expect(invalidate).not.toHaveBeenCalled();
    // Один слідкувач: за кожен тік - один запит, і лише про останню задачу.
    // (перший запит іде синхронно зі стартом слідкувача, до решти правок)
    expect(new Set(calls.slice(1))).toEqual(new Set(['burst#5']));
    expect(calls.length).toBeLessThanOrEqual(5);

    finished.add('burst#5');
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 2);
    const afterFinish = invalidate.mock.calls.length;
    expect(afterFinish).toBeGreaterThan(0);
    const polled = calls.length;
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 5);
    expect(calls.length).toBe(polled); // слідкувач завершився
    expect(invalidate.mock.calls.length).toBe(afterFinish); // друга інвалідація не з'явилась
    expect(stale(client, other)).toBe(true);
  });
});

/** Сервер, що відповідає «ще виконується» і рахує запити стану задач. */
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

  // ⛔ Мутаційний доказ: прибери очікування видимості в `followRecalculation` — запити підуть і з прихованої вкладки.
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
    // Нова задача кожні 3 с скидає лічильник спроб (останню ставимо на 597-й секунді); стеля в 10 хв мусить
    // спрацювати однаково — без неї слідкувач жив би ще 2 хв після останньої задачі.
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
    // PERF-08: пауза між опитуваннями розкидана ±20 %, тож 60 спроб займають до 60 * 1,2 * RecalculationPollMs;
    // беремо запас (75 пауз), лишаючись далеко під загальною стелею FollowMaxMs.
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 75);

    expect(isFollowedJob('gone#1')).toBe(false);
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['job', 'gone#1'], exact: true });
  });
});

/** Сервер, що відповідає «виконано» з указаним `writtenCount` і рахує запити зрізів. */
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
  // ⛔ Мутаційний доказ: прибери гілку `nothingWritten` у `settleRecalculation` — зріз стане застарілим.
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

  // L3: задача формул одна на документ і пише в кілька періодів.
  // ⛔ Мутаційний доказ: поверни `[periodKey]` замість `writtenPeriods` - тести 1 і 2 червоніють.
  describe('L3: writtenPeriods', () => {
    const p1 = queryKeys.slices.one(910, 202609);
    const p2 = queryKeys.slices.one(911, 202610);
    const p3 = queryKeys.slices.one(912, 202611);

    /** Які зрізи охоплює ПЕРШИЙ (перезапитувальний) виклик інвалідації - синхронно, без гонки з другим проходом. */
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

    // Перша задача (могла записати) лишилась без кінцевого стану: слідкувач перейшов на другу.
    followRecalculation(client, 'older#1', 33, 202609);
    followRecalculation(client, 'newer#2', 33, 202609);
    finished.add('newer#2');
    await vi.advanceTimersByTimeAsync(RecalculationPollMs * 3);

    expect(isFollowedJob('newer#2')).toBe(false);
    expect(stale(client, other)).toBe(true);
  });
});

/** P2-07: пам'ять про враховані задачі не росте безмежно протягом життя вкладки. */
describe('P2-07: settledJobs обмежено', () => {
  it('300 задач: найстаріша забута (її повтор знову враховується), найсвіжіша пам’ятається', () => {
    const client = new QueryClient();

    for (let i = 0; i < 300; i += 1) expect(settleRecalculation(client, `cap#${String(i)}`, 77, 202609, 3)).toBe(true);

    // ⛔ Мутація: прибрати обрізання — `cap#0` досі в карті, повтор дає `false`.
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

  // ⛔ Мутаційний доказ: прибери виклик `markRecalcSeenAfterSave` у `settleJob` — чип ще 20 с опитує calc-status кожні 3 с.
  it('після …/settle чип не чекає задачу правки: вікно «після збереження» закрито, calc-status не опитується', async () => {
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
    expect(calcStatusPollMs(quiet as unknown as DocumentCalcStatus, false, savedAt, Date.now(), jobSeenAfterSaveOf(33))).toBe(false);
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

describe('✎ огляд #1078: settle — відкладання в черзі, позначка лише свого збереження, порядок знімків', () => {
  // ⛔ Мутація: повернути `if (settle && Date.now() - askedAt >= 1_000) continue;` (без `!lastQueued`) — другий запит одразу.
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
        shift += 1_500; // сервер «чекав» 1,5 с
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

  // ⛔ Мутація: у `markRecalcSeenAfterSave` позначати `lastSavedAtOf(documentId)` без звірки — червоний.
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

  // ⛔ Мутація: прибрати `if (updatedAt > askedAt) return false;` — старіший знімок перезаписує новіший.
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
