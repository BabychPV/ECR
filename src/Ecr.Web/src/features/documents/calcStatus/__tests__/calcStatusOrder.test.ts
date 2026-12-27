import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DocumentCalcStatus } from '../calcStatusModel';
import { calcStatusKey, calcStatusQuery, setCalcStatusOfEndedJob } from '../useDocumentCalcStatus';

const DocumentId = 71;
const Period = 202603;
const Key = calcStatusKey(DocumentId, Period);

/** Read by the server at 10:00 plus so many seconds; `owed` - a calculation is owed to the month. */
const read = (seconds: number, owed = false): DocumentCalcStatus =>
  ({
    documentId: DocumentId, periodKey: Period, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null, staleMonths: [],
    activeJobs: owed ? [{ jobId: 'owed', state: 'Queued', kind: 'owed', percent: 0, own: false }] : [],
    calculatedAt: null, lastFailure: null, sourceRefresh: null, readAt: new Date(Date.UTC(2026, 11, 1, 10, 0, seconds)).toISOString(),
  }) as unknown as DocumentCalcStatus;

/** F80: the page keeps what the server has read later, also when the answers come from its memory or from a clock that was set back. */
describe('order of the answers about the state of the calculation', () => {
  let client: QueryClient;
  let answer: () => Promise<DocumentCalcStatus>;
  const asked = vi.fn();
  const shown = (): DocumentCalcStatus | undefined => client.getQueryData<DocumentCalcStatus>(Key);
  const ask = (): Promise<unknown> => client.fetchQuery({ ...calcStatusQuery(DocumentId, Period), staleTime: 0 });

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'], now: Date.UTC(2026, 11, 1, 12) });
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    asked.mockClear();
    vi.stubGlobal('fetch', async () => {
      asked();

      return new Response(JSON.stringify(await answer()), { status: 200, headers: { 'Content-Type': 'application/json' } });
    });
  });

  afterEach(() => {
    client.clear();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('a question asked later but answered from the memory of the server gives way to the end of a job', async () => {
    answer = () => Promise.resolve(read(8));
    await ask();

    expect(setCalcStatusOfEndedJob(client, DocumentId, Period, read(10, true))).toBe('put');
    expect(shown()?.activeJobs).toHaveLength(1);
  });

  it('and does not replace it when it comes after it', async () => {
    client.setQueryData(Key, read(10, true));
    vi.advanceTimersByTime(1_000);
    answer = () => Promise.resolve(read(8));
    await ask();

    expect(shown()?.activeJobs).toHaveLength(1);
  });

  it('the clock of the server was set back: the answer to a question asked after the shown one came is taken', async () => {
    client.setQueryData(Key, read(3_600, true));
    vi.advanceTimersByTime(1_000);
    answer = () => Promise.resolve(read(5));
    await ask();

    expect(shown()?.activeJobs).toEqual([]);
  });

  it('an answer that was long on its way is not a clock set back', async () => {
    let open: (value: DocumentCalcStatus) => void = () => undefined;
    answer = () => new Promise((resolve) => { open = resolve; });
    const late = ask();
    await vi.waitFor(() => expect(asked).toHaveBeenCalledTimes(1));
    vi.advanceTimersByTime(60_000);
    client.setQueryData(Key, read(60, true));
    open(read(0));
    await late;

    expect(shown()?.activeJobs).toHaveLength(1);
  });

  it('the end of a job by a clock that was set back: the server is asked again', async () => {
    client.setQueryData(Key, read(3_600, true));
    const page = new QueryObserver(client, { ...calcStatusQuery(DocumentId, Period), staleTime: Infinity });
    const leave = page.subscribe(() => undefined);
    vi.advanceTimersByTime(1_000);
    answer = () => Promise.resolve(read(6));
    setCalcStatusOfEndedJob(client, DocumentId, Period, read(5));

    await vi.waitFor(() => expect(shown()?.activeJobs).toEqual([]));
    expect(asked).toHaveBeenCalledTimes(1);
    leave();
  });
});
