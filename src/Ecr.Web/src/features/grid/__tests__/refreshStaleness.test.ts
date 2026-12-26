import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
import { calculationResultsKey } from '@/features/methodologies/calculationResultsKey';
import { refreshStaleness } from '../useCellPatch';
import { SummaryRefetchDelayMs } from '../cellPatchRequest';

/**
 * RC15-C: the "results are stale" banner appears without reloading the page - saving an edit
 * invalidates the document card, but only when it is not yet stale (not a `GET` on every autosave).
 */
function clientWith(summary: unknown): QueryClient {
  const client = new QueryClient();
  if (summary !== undefined) client.setQueryData(['document', 7, 202609], summary);
  client.setQueryData(calculationResultsKey(7, 202609), []);
  return client;
}

const invalidated = (client: QueryClient, key: readonly unknown[]): boolean =>
  client.getQueryState(key)?.isInvalidated === true;

describe('refreshStaleness', () => {
  it('картка свіжа (resultsStale=false) - картка й числа методологій інвалідуються', () => {
    const client = clientWith({ resultsStale: false });
    refreshStaleness(client, 7, 202609);
    expect(invalidated(client, ['document', 7, 202609])).toBe(true);
    expect(invalidated(client, calculationResultsKey(7, 202609))).toBe(true);
  });

  // ✎ ux-b48-meds AC-1: the false -> true transition is known without a request - the card is updated locally, `GET /documents/{id}` does not go.
  it('картка свіжа - resultsStale стає true локально, а спостерігач картки не робить запиту', async () => {
    const client = clientWith({ resultsStale: false, title: 'x' });
    const queryFn = vi.fn(() => Promise.resolve({ resultsStale: true }));
    const observer = new QueryObserver(client, { queryKey: ['document', 7, 202609], queryFn, staleTime: Infinity });
    const unsubscribe = observer.subscribe(() => undefined);
    queryFn.mockClear();
    refreshStaleness(client, 7, 202609);
    await Promise.resolve();
    expect(client.getQueryData(['document', 7, 202609])).toEqual({ resultsStale: true, title: 'x' });
    expect(queryFn).not.toHaveBeenCalled();
    unsubscribe();
  });

  it.each([[{ resultsStale: true }], [{ resultsStale: null }], [{}], [undefined]])(
    'картка %j - запиту немає (уже показано або не знаємо)',
    (summary) => {
      const client = clientWith(summary);
      refreshStaleness(client, 7, 202609);
      expect(invalidated(client, ['document', 7, 202609])).toBe(false);
      expect(invalidated(client, calculationResultsKey(7, 202609))).toBe(false);
    },
  );

  /*
   * ✎ integ-issues-stale-header AC-1 (tester b48 issues-fresh): a second edit after a completed auto-recalculation. The card in the cache
   * stayed `resultsStale: true` (it is not re-read after a run), while `calc-status` is "up to date, no jobs" and is not polled.
   * Until then the edit did not touch `calc-status` (the decision was by the card) — the chip did not see the edit's job, Issues and the header stood until F5.
   */
  it.each([
    [{ resultsStale: false, activeJobs: [], staleMonths: [] }, true],
    [{ resultsStale: true, activeJobs: [], staleMonths: [] }, false],
    [{ resultsStale: false, activeJobs: [{ state: 'Queued' }], staleMonths: [] }, false],
    // F199: owed without a job is asked about every 15 s, so an edit must not wait for that.
    [{ resultsStale: false, activeJobs: [{ jobId: 'owed', kind: 'owed', state: 'Queued' }], staleMonths: [] }, true],
  ])('картка вже застаріла, calc-status %j — calc-status перечитується: %s', (status, expected) => {
    const client = clientWith({ resultsStale: true });
    client.setQueryData(['document', 7, 202609, 'calc-status'], status);
    refreshStaleness(client, 7, 202609);
    expect(invalidated(client, ['document', 7, 202609, 'calc-status'])).toBe(expected);
    // The card is not re-read anyway (CL-01).
    expect(invalidated(client, ['document', 7, 202609])).toBe(false);
  });

  // ✎ ux-b48-rest AC-1: cell commit ≤ 3 requests. The PATCH response carries the job — `…/settle` itself puts calc-status, so
  // `GET calc-status` after saving does not go; the list summary stays one request (the "stale" transition, AN-108).
  // ⛔ Mutation proof: remove `!settleFollows &&` in `refreshStaleness` - the test goes red.
  it('задача правки вже слідкується (settle) - зведення один запит, GET calc-status і картки немає: разом з PATCH і settle <= 3', async () => {
    const client = clientWith({ resultsStale: false });
    const statusFn = vi.fn(() => Promise.resolve({ resultsStale: true, activeJobs: [], staleMonths: [], calculatedAt: 'x' }));
    const summaryFn = vi.fn(() => Promise.resolve({}));
    const cardFn = vi.fn(() => Promise.resolve({ resultsStale: true }));
    client.setQueryData(['document', 7, 202609, 'calc-status'], { resultsStale: false, activeJobs: [], staleMonths: [], calculatedAt: 'x' });
    client.setQueryData(['documents', 'summary', 202609], {});
    const observers = [
      new QueryObserver(client, { queryKey: ['document', 7, 202609, 'calc-status'], queryFn: statusFn, staleTime: Infinity }),
      new QueryObserver(client, { queryKey: ['documents', 'summary', 202609], queryFn: summaryFn, staleTime: Infinity }),
      new QueryObserver(client, { queryKey: ['document', 7, 202609], queryFn: cardFn, staleTime: Infinity }),
    ];
    const unsubscribe = observers.map((observer) => observer.subscribe(() => undefined));
    statusFn.mockClear(); summaryFn.mockClear(); cardFn.mockClear();
    vi.useFakeTimers();
    refreshStaleness(client, 7, 202609, ['r1'], undefined, true);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(statusFn).not.toHaveBeenCalled();
    expect(cardFn).not.toHaveBeenCalled();
    // The summary is not in the commit window (PATCH + settle + quiet check = 3), but one re-request after a pause in edits.
    expect(summaryFn).not.toHaveBeenCalled();
    refreshStaleness(client, 7, 202609, ['r1'], undefined, true);
    await vi.advanceTimersByTimeAsync(SummaryRefetchDelayMs + 100);
    expect(summaryFn).toHaveBeenCalledTimes(1);
    vi.useRealTimers();
    unsubscribe.forEach((stop) => stop());
  });

  it('чужий документ чи період не чіпається', () => {
    const client = clientWith({ resultsStale: false });
    refreshStaleness(client, 8, 202609);
    expect(invalidated(client, ['document', 7, 202609])).toBe(false);
  });

  // ⛔ Mutation proof: remove the first `invalidateQueries` in `refreshStaleness` - the test goes red.
  it.each([[{ resultsStale: true }], [undefined]])(
    'зведення переліку документів інвалідується завжди (картка %j) - чіп «Needs recalculation (N)»',
    (summary) => {
      const client = clientWith(summary);
      client.setQueryData(['documents', 'summary', 202609], { staleResultsCount: 0 });
      refreshStaleness(client, 7, 202609);
      expect(invalidated(client, ['documents', 'summary', 202609])).toBe(true);
    },
  );

  /**
   * AN-108 / P2-01: an active summary observer (the menu badge on the document page) does NOT re-request the summary on
   * every autosave — only on the card's false → true transition.
   * ⛔ Mutation proof: bring back the unconditional `invalidateQueries` with the default `refetchType` — the first case
   * goes red.
   */
  it.each([
    [{ resultsStale: true }, 0],
    [undefined, 0],
    [{ resultsStale: null }, 0],
    [{ resultsStale: false }, 1],
  ])('активне зведення, картка %j — перезапитів зведення: %i', async (summary, expected) => {
    const client = clientWith(summary);
    const fetchSummary = vi.fn(() => Promise.resolve({ staleResultsCount: 0 }));
    const observer = new QueryObserver(client, {
      queryKey: ['documents', 'summary', 202609],
      queryFn: fetchSummary,
      staleTime: 60_000,
    });
    const unsubscribe = observer.subscribe(() => undefined);
    await vi.waitFor(() => expect(fetchSummary).toHaveBeenCalledTimes(1));
    // The first request must FINISH before invalidation: a success in flight resets the "stale" mark (react-query 5.108 finishes it later).
    await vi.waitFor(() => expect(client.getQueryState(['documents', 'summary', 202609])?.fetchStatus).toBe('idle'));
    fetchSummary.mockClear();

    refreshStaleness(client, 7, 202609);
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(fetchSummary).toHaveBeenCalledTimes(expected);
    // Without a re-request the summary is still marked stale — the list will re-read it on mount.
    if (expected === 0) expect(invalidated(client, ['documents', 'summary', 202609])).toBe(true);
    unsubscribe();
  });
});
