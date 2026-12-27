import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import { followRecalculation, methodologyRunAhead, settleRecalculation } from '../useCellPatch';
import { noteRunEndRead, noteRunStarted, noteSettleRead, resetSliceReadMarks, settleAlreadyRead } from '../sliceReadMarks';

/**
 * ✎ integ-fx-grid-requests AC-2/AC-5: one edit means one slice re-read; "someone is polling" does not count a disabled observer.
 * ⛔ Mutation proof: remove `!alreadyRead` in `settleRecalculation` and the first test goes red.
 */
const slice = queryKeys.slices.one(900, 202609);
const stale = (client: QueryClient): boolean => client.getQueryState(slice)?.isInvalidated === true;
let doc = 100;

function clientWithSlice(): QueryClient {
  const client = new QueryClient();
  client.setQueryData(slice, { rows: [] });
  return client;
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => undefined)));
  resetSliceReadMarks();
  doc += 1;
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('settleRecalculation після кінця прогону методологій', () => {
  it('прогін стартував ПІСЛЯ постановки задачі правки й уже перечитав зрізи — settle їх не перечитує вдруге', () => {
    const client = clientWithSlice();
    followRecalculation(client, `job#${String(doc)}`, doc, 202609);
    vi.advanceTimersByTime(5);
    noteRunStarted(doc, 202609);
    noteRunEndRead(doc, 202609);

    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, 3, [202609]);

    expect(stale(client)).toBe(false);
  });

  it('прогін ішов ще ДО правки — зрізи перечитуються', async () => {
    const client = clientWithSlice();
    noteRunStarted(doc, 202609);
    noteRunEndRead(doc, 202609);
    vi.advanceTimersByTime(5);
    followRecalculation(client, `job#${String(doc)}`, doc, 202609);

    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, 3, [202609]);

    await vi.waitFor(() => expect(stale(client)).toBe(true));
  });

  it('задача записала й інший період — зрізи перечитуються (прогін читав лише період екрана)', async () => {
    const client = clientWithSlice();
    followRecalculation(client, `job#${String(doc)}`, doc, 202609);
    vi.advanceTimersByTime(5);
    noteRunStarted(doc, 202609);
    noteRunEndRead(doc, 202609);

    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, 3, [202609, 202610]);

    await vi.waitFor(() => expect(stale(client)).toBe(true));
  });

  it('прогону не було — зрізи перечитуються, як і доти', async () => {
    const client = clientWithSlice();
    followRecalculation(client, `job#${String(doc)}`, doc, 202609);

    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, 3, [202609]);

    await vi.waitFor(() => expect(stale(client)).toBe(true));
  });
});

describe('кінець прогону після settle', () => {
  it('settle перечитав зрізи, коли прогону попереду вже не було, після його старту — кінець прогону не читає вдруге', () => {
    noteRunStarted(doc, 202609, 1_000);
    noteSettleRead(doc, 202609, false, 2_000);
    expect(settleAlreadyRead(doc, 202609)).toBe(true);
  });

  it('settle читав проміжне (прогін ще попереду) — кінець прогону читає', () => {
    noteRunStarted(doc, 202609, 1_000);
    noteSettleRead(doc, 202609, true, 2_000);
    expect(settleAlreadyRead(doc, 202609)).toBe(false);
  });

  it('новий прогін скидає позначку settle', () => {
    noteRunStarted(doc, 202609, 1_000);
    noteSettleRead(doc, 202609, false, 2_000);
    noteRunStarted(doc, 202609, 3_000);
    expect(settleAlreadyRead(doc, 202609)).toBe(false);
  });
});

describe('methodologyRunAhead — «хтось опитує»', () => {
  const calcKey = ['document', 7, 202609, 'calc-status'] as const;
  const withJobs = (client: QueryClient): void => {
    client.setQueryData(calcKey, { activeJobs: [{ state: 'Running' }] });
  };

  it('лише вимкнений спостерігач (useDocumentIssues, enabled: false) — не опитує, прогону «попереду» немає', () => {
    const client = new QueryClient();
    withJobs(client);
    const idle = new QueryObserver(client, { queryKey: calcKey, queryFn: () => Promise.resolve({}), enabled: false });
    const unsubscribe = idle.subscribe(() => undefined);

    expect(methodologyRunAhead(client, 7, 202609)).toBe(false);
    unsubscribe();
  });

  it('є діючий спостерігач (чип) — прогін попереду', () => {
    const client = new QueryClient();
    withJobs(client);
    const live = new QueryObserver(client, { queryKey: calcKey, queryFn: () => new Promise(() => undefined), staleTime: Infinity });
    const unsubscribe = live.subscribe(() => undefined);

    expect(methodologyRunAhead(client, 7, 202609)).toBe(true);

    // F199: the job of the edit itself that has just ended, and a calculation owed without a job, are no run whose end is seen.
    client.setQueryData(['document', 7, 202609, 'calc-status'], { activeJobs: [{ jobId: 'edit', kind: 'auto' }, { jobId: 'owed', kind: 'owed' }] });
    expect(methodologyRunAhead(client, 7, 202609, 'edit')).toBe(false);
    expect(methodologyRunAhead(client, 7, 202609, 'other')).toBe(true);
    unsubscribe();
  });
});

/*
 * ✎ integ-issues-stale-header-2 (tester b57c: new document, edit Kind: the problem appears only after the NEXT edit): the methodology
 * auto-recalculation is queued by the edit's formula task itself, so its end re-reads `calc-status` once per task, even when
 * it wrote nothing. ⛔ Mutation proof: remove `invalidateQueries(calcStatusKey…)` in `settleRecalculation` and both go red.
 */
describe('settleRecalculation перечитує calc-status', () => {
  const calcKey = (id: number) => ['document', id, 202609, 'calc-status'] as const;

  it.each([
    ['записала комірки', 3],
    ['нічого не записала (правка Kind)', 0],
  ])('%s — calc-status застарілий; повтор тієї самої задачі — без нового запиту', (_name, written) => {
    const client = clientWithSlice();
    client.setQueryData(calcKey(doc), { activeJobs: [], calculatedAt: null });
    followRecalculation(client, `job#${String(doc)}`, doc, 202609);

    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, written, [202609]);
    expect(client.getQueryState(calcKey(doc))?.isInvalidated).toBe(true);

    client.setQueryData(calcKey(doc), { activeJobs: [], calculatedAt: null });
    settleRecalculation(client, `job#${String(doc)}`, doc, 202609, written, [202609]);
    expect(client.getQueryState(calcKey(doc))?.isInvalidated).toBe(false);
  });
});