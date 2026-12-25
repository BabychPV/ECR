import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { followRecalculation, refreshStaleness } from '@/features/grid/useCellPatch';
import { noteSavedCells, resetSavedCells } from '../../issues/savedEdits';
import { JitterFraction } from '@/shared/polling/pollBackoff';
import { CalcStatusActivePollMs, CalcStatusPollMs, FastAwaitAfterSaveMs, useDocumentCalcStatus } from '../useDocumentCalcStatus';

/**
 * F80: how long the header is behind the jobs of the document. The clock and the server are simulated from the owner's job log: the formulas
 * of the edit 2.4 s, the methodologies of the month 28.5 s (after 1.5 s in which edits are merged), then the jobs of 11 other months, 1.7 s.
 * The automatic jobs are nobody's (`own: false`), as `CalculationTrigger` queues them.
 */
const fetchMock = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: fetchMock }));

// The spread of the questions is drawn once per page (`pollBackoff`): here always the same.
vi.hoisted(() => vi.spyOn(Math, 'random').mockReturnValue(0.5));

const PeriodKey = 202601;
/** The longest pause between two looks of the server at the job that `settle` waits for. */
const ServerLooksEvery = 2_000;
/** The clock goes in steps of this. */
const Step = 50;
const slowest = (ms: number): number => ms * (1 + JitterFraction);

interface Timeline {
  /** The formulas of the edit end. */
  readonly formulas: number;
  readonly starts: number;
  readonly monthEnds: number;
  /** The last job of the other months ends. */
  readonly allEnd: number;
  /** One way of a request, ms. */
  readonly way: number;
  /** What the server still reads (tables, issues) after the state of the calculation, before `settle` answers. */
  readonly tail: number;
}

const Owner: Timeline = { formulas: 2_400, starts: 3_900, monthEnds: 32_400, allEnd: 34_100, way: 60, tail: 200 };

const job = (id: string, state: 'Queued' | 'Running', month: number) => ({
  jobId: id, kind: 'auto', own: false, state, percent: 0, queuePosition: null, queuedAt: null, startedAt: null,
  startedByDisplayName: null, stepDone: null, stepTotal: null, currentPeriodKey: month, estimatedStartAt: null,
});

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

beforeEach(() => {
  vi.useFakeTimers({ now: new Date('2026-01-15T09:00:00Z') });
  resetSavedCells();
  fetchMock.mockReset();
});

afterEach(() => {
  vi.useRealTimers();
});

let nextDocument = 900;

async function edit(time: Timeline, open: { readonly pollsWhileFormulas: boolean; readonly redrawnAfter: boolean }) {
  const documentId = (nextDocument += 1);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  let editedAt = Number.POSITIVE_INFINITY;
  const since = (): number => Date.now() - editedAt;
  const jobsNow = () => {
    const at = since();
    if (at < time.formulas || at >= time.allEnd) return [];
    const others = Array.from({ length: 11 }, (_, index) => ({ id: `m-${String(index)}`, ends: time.monthEnds + ((index + 1) * (time.allEnd - time.monthEnds)) / 11, month: PeriodKey + index + 1 }))
      .filter((other) => at < other.ends)
      .map((other, index) => job(other.id, at >= time.monthEnds && index === 0 ? 'Running' : 'Queued', other.month));
    return at < time.monthEnds ? [job('month', at < time.starts ? 'Queued' : 'Running', PeriodKey), ...others] : others;
  };
  const status = () => {
    const jobs = jobsNow();
    const at = since();
    return { calculatedAt: at >= time.monthEnds ? 'new' : 'old', resultsStale: at >= 0 && at < time.allEnd, activeJobs: jobs, staleMonths: [], lastFailure: null, year: 2026 };
  };
  const sent: string[] = [];
  const askedAt: number[] = [];
  let fetchedSettle = false;
  fetchMock.mockImplementation(async (url: string) => {
    const path = String(url);
    if (path.includes('/calc-status')) {
      sent.push('calc-status');
      if (since() >= 0) askedAt.push(since());
      await wait(time.way);
      const answer = status();
      await wait(time.way);
      return answer;
    }
    if (path.includes('/settle')) {
      sent.push('settle');
      await wait(time.way);
      let step = 250;
      while (since() < time.formulas) {
        await wait(step);
        step = Math.min(step * 2, ServerLooksEvery);
      }
      const answer = { job: { state: 'Succeeded', writtenCount: 0 }, calcStatus: status() };
      await wait(time.tail + time.way);
      fetchedSettle = true;
      return answer;
    }
    return {};
  });
  const view = renderHook(() => useDocumentCalcStatus(documentId, PeriodKey, false), { wrapper });
  await act(async () => { await vi.advanceTimersByTimeAsync(500); });

  sent.length = 0;
  editedAt = Date.now();
  noteSavedCells(documentId, 1, PeriodKey, [{ rowKey: 'r1', cells: [{ columnCode: 'A' }] }]);
  refreshStaleness(client, documentId, PeriodKey, ['r1'], undefined, true);
  // Whatever draws the page again (the cell, the Issues) makes the chip count its interval anew; without it it sleeps until `settle`.
  if (open.pollsWhileFormulas) view.rerender();
  followRecalculation(client, `edit-${String(documentId)}`, documentId, PeriodKey, { settle: true });

  let sawJobs: number | null = null;
  let quietAt: number | null = null;
  for (let at = 0; at < time.allEnd + 25_000; at += Step) {
    await act(async () => { await vi.advanceTimersByTimeAsync(Step); });
    // The page is drawn again when the formulas are ready (new numbers, Issues).
    if (open.redrawnAfter && fetchedSettle) view.rerender();
    const jobs = view.result.current?.activeJobs.length ?? 0;
    if (jobs > 0) {
      sawJobs ??= since();
      quietAt = null;
    } else if (sawJobs !== null) quietAt ??= since();
  }
  view.unmount();

  return { sawJobs, quietAt, requests: sent.length, askedAt };
}

const report = (what: string, time: Timeline, seen: Awaited<ReturnType<typeof edit>>): void => {
  process.stdout.write(
    `[measured] ${what}: the job is seen ${String(seen.sawJobs === null ? 'never' : seen.sawJobs - time.formulas)} ms after it was queued, ` +
      `the end ${String(seen.quietAt === null ? 'never' : seen.quietAt - time.allEnd)} ms after it, ${String(seen.requests)} requests\n`,
  );
};

describe('F80: the header is not behind the jobs of the document', () => {
  it.each([
    ['the chip sleeps while the formulas run', Owner, false, false],
    ['the chip asks while the formulas run', Owner, true, false],
    ['the same, and the page is drawn again when they are ready', Owner, true, true],
    ['the same, the formulas end just after an answer', { ...Owner, formulas: 1_700, starts: 3_200 }, true, true],
    ['the same, slow network', { ...Owner, way: 400, tail: 1_500 }, true, true],
    ['the same, a short run', { ...Owner, formulas: 1_700, starts: 3_200, monthEnds: 5_000, allEnd: 6_700 }, true, true],
  ] as const)('%s', async (what, time, pollsWhileFormulas, redrawnAfter) => {
    const seen = await edit(time, { pollsWhileFormulas, redrawnAfter });
    report(what, time, seen);

    expect(seen.sawJobs, 'the header has seen the job of the methodologies').not.toBeNull();
    // The start is not later than before the slower pace: the first seconds are asked as often as they were, or `settle` brings the job.
    const untilStart = pollsWhileFormulas ? slowest(CalcStatusActivePollMs) : ServerLooksEvery + time.tail;
    expect((seen.sawJobs ?? 0) - time.formulas, 'ms until the header shows the job').toBeLessThanOrEqual(untilStart + 2 * time.way + Step);
    expect(seen.quietAt, 'the header has seen the end of the last job').not.toBeNull();
    const pace = time.allEnd < FastAwaitAfterSaveMs ? CalcStatusActivePollMs : CalcStatusPollMs;
    expect((seen.quietAt ?? 0) - time.allEnd, 'ms until the header shows the end').toBeLessThanOrEqual(slowest(pace) + 2 * time.way + Step);
  });

  it('one edit costs at most 20 requests, and people do not ask in step', async () => {
    const seen = await edit(Owner, { pollsWhileFormulas: true, redrawnAfter: true });
    report('requests of one edit', Owner, seen);

    expect(seen.requests).toBeLessThanOrEqual(20);
    const late = seen.askedAt.filter((at) => at >= FastAwaitAfterSaveMs);
    const gaps = late.slice(1).map((at, index) => at - (late[index] ?? 0));
    expect(gaps.length).toBeGreaterThan(3);
    expect(new Set(gaps).size, `the gaps between the questions, ms: ${gaps.join(', ')}`).toBeGreaterThan(1);
  });
});
