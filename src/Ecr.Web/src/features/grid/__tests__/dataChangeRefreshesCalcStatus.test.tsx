import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { CalcStatusActivePollMs, useDocumentCalcStatus } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { resetSavedCells } from '@/features/documents/issues/savedEdits';
import { followImportJob } from '@/features/import/followImportJob';
import { refreshAfterPermitChange } from '@/features/permits/history/usePermitChanges';
import { JitterFraction } from '@/shared/polling/pollBackoff';
import { useAddRow } from '../useAddRow';
import { useDeleteRow } from '../useDeleteRow';

/**
 * fx-stale-on-row-delete (coordinator, 22.12): after a row was deleted the open document kept «Calculated with issues» for over
 * 60 s. A cell edit wakes the calculation chip, a row change did not.
 *
 * The server is mocked as it behaves: the staleness part of `calc-status` lives in a 4 s cache
 * (`GetDocumentCalcStatusHandler.CacheLifetime`), so the first answer after the change may still say «up to date». One re-read is
 * therefore not enough: the chip must also keep asking for a while, as it does after a cell edit.
 */
const fetchMock = vi.hoisted(() => vi.fn<(url: string, init?: RequestInit) => Promise<unknown>>());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: fetchMock }));
/**
 * F136: the pauses between two questions are spread by ±20 %, drawn from the clock and a number of the page load. So the verdict
 * depended on the moment the test started. Here the draw is the unluckiest one the product allows: one question lands just before
 * the server's answer changes, and the next one comes after the longest pause.
 */
vi.mock('@/shared/polling/pollBackoff', async (original) => {
  const actual = await original<typeof import('@/shared/polling/pollBackoff')>();
  return {
    ...actual,
    jittered: (ms: number, askedAt: number) => {
      const longest = ms * (1 + actual.JitterFraction);
      const left = changedAt + ServerCacheMs - 1 - askedAt;
      return left > 0 && Number.isFinite(left) ? Math.floor(left / Math.ceil(left / longest)) : longest;
    },
  };
});
vi.mock('@/shared/ui/notify', () => ({ showApiError: vi.fn(), showErrorText: vi.fn(), showWarning: vi.fn() }));

const DocumentId = 7;
const TableInstanceId = 9;
const PeriodKey = 202609;
const ServerCacheMs = 4_000;
/** What the product promises: the first question after the server's answer has changed, however the pause was drawn. */
const VisibleWithinMs = ServerCacheMs + CalcStatusActivePollMs * (1 + JitterFraction);

const card = ['document', DocumentId, PeriodKey] as const;
let changedAt = Number.POSITIVE_INFINITY;
let jobId: string | null = null;

function answer(url: string, init?: RequestInit): unknown {
  if (url.includes('/calc-status')) {
    const stale = Date.now() - changedAt >= ServerCacheMs;
    return { calculatedAt: '2026-09-01T00:00:00Z', resultsStale: stale, activeJobs: [], staleMonths: [] };
  }
  if (url.includes('/jobs/')) return { state: 'Succeeded', writtenCount: 0 };
  if (init?.method !== undefined) {
    changedAt = Date.now();
    return { rowKey: 'r1', recalculationJobId: jobId };
  }
  throw new Error(`unexpected request ${url}`);
}

/** Mounts the chip's query next to the hook, runs `change` and returns the chip state and the requests made after it. */
async function statusAfter(change: (client: QueryClient) => () => void): Promise<{ stale: boolean | null | undefined; urls: string[] }> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  client.setQueryData(card, { resultsStale: false });
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const chip = renderHook(() => useDocumentCalcStatus(DocumentId, PeriodKey, false), { wrapper });
  // Longer than any wait window: the chip is at rest, as in a document that was opened a while ago.
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(chip.result.current?.resultsStale).toBe(false);

  const run = change(client);
  fetchMock.mockClear();
  await act(async () => {
    run();
    await vi.advanceTimersByTimeAsync(VisibleWithinMs);
  });

  return { stale: chip.result.current?.resultsStale, urls: fetchMock.mock.calls.map(([url]) => url) };
}

function hook<T>(client: QueryClient, use: () => T): T {
  return renderHook(use, {
    wrapper: ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
  }).result.current;
}

beforeEach(() => {
  vi.useFakeTimers();
  resetSavedCells();
  changedAt = Number.POSITIVE_INFINITY;
  jobId = null;
  fetchMock.mockReset();
  fetchMock.mockImplementation((url, init) => Promise.resolve().then(() => answer(url, init)));
});

afterEach(() => {
  vi.useRealTimers();
});

describe('a change of the document data shows «out of date» in the open document', () => {
  it.each([['without a formula job', null], ['with a formula job that has already finished', 'job-1']])(
    'deleting a row, %s',
    async (_name, job) => {
      jobId = job;
      const { stale, urls } = await statusAfter((client) => {
        const remove = hook(client, () => useDeleteRow(DocumentId, TableInstanceId, PeriodKey, vi.fn()));
        return () => remove.mutate({ rowKey: 'r1' });
      });

      expect(stale).toBe(true);
      // Nothing but the change, its job and the status: no table, no card.
      expect(urls.filter((url) => !/\/calc-status|\/jobs\/|\/rows/.test(url))).toEqual([]);
    },
  );

  it.each([['without a formula job', null], ['with a formula job that has already finished', 'job-2']])(
    'adding a row, %s',
    async (_name, job) => {
      jobId = job;
      const { stale, urls } = await statusAfter((client) => {
        const add = hook(client, () => useAddRow(DocumentId, TableInstanceId, vi.fn(), PeriodKey));
        return () => add.mutate();
      });

      expect(stale).toBe(true);
      expect(urls.filter((url) => !/\/calc-status|\/jobs\/|\/rows/.test(url))).toEqual([]);
    },
  );

  it('a background Excel import', async () => {
    const { stale } = await statusAfter((client) => () => {
      changedAt = Date.now();
      void followImportJob(client, 'import-1', DocumentId, PeriodKey);
    });

    expect(stale).toBe(true);
  });

  it('a permit added to a row, or a month split between permits', async () => {
    const { stale } = await statusAfter((client) => () => {
      changedAt = Date.now();
      void refreshAfterPermitChange(client, DocumentId, PeriodKey);
    });

    expect(stale).toBe(true);
  });
});
