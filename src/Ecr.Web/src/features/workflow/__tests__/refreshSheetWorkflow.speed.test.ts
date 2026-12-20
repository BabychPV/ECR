import { describe, expect, it } from 'vitest';
import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { refreshSheetWorkflow } from '@/features/workflow/refreshSheetWorkflow';

/**
 * speed-first-open (AC-1): the resolution of `refreshSheetWorkflow` (and with it the submit button and toast) waits neither for the calculation
 * problems (`calculation-issues-year` — the heaviest request, ≈ 4 s), nor for the submission targets of OTHER sheets. But these requests
 * are invalidated (re-read), while the target of the OWN sheet is awaited.
 */
const Doc = 96;
const Period = 202601;
const Sheet = 330;

function observe(client: QueryClient, queryKey: readonly unknown[], queryFn: () => Promise<unknown>): { fetched: () => number } {
  let calls = 0;
  const observer = new QueryObserver(client, {
    queryKey,
    queryFn: () => {
      calls += 1;
      return queryFn();
    },
    staleTime: 60_000,
  });
  observer.subscribe(() => undefined);

  return { fetched: () => calls };
}

describe('refreshSheetWorkflow — що розв\'язання мутації НЕ чекає', () => {
  it('рік проблем і ціль іншого аркуша перечитуються, але не чекаються; ціль свого аркуша — чекається', async () => {
    const client = new QueryClient();
    // The first read — immediately; the repeated one (after invalidation) — "in flight" for a long time, like a year of problems on the server.
    let first = new Set<unknown>();
    const never = (): Promise<unknown> => {
      const token = {};
      first = first.add(token);
      return first.size <= 3 ? Promise.resolve({}) : new Promise(() => undefined);
    };
    const own = observe(client, ['submission-target', Doc, Sheet, Period], async () => ({ monthColumns: [] }));
    const other = observe(client, ['submission-target', Doc, 331, Period], never);
    const issuesYear = observe(client, ['document', Doc, Period, 'calculation-issues-year', null], never);
    const issues = observe(client, ['document', Doc, Period, 'calculation-issues', null], never);
    const summary = observe(client, ['document', Doc, Period], async () => ({}));
    await new Promise((resolve) => setTimeout(resolve, 20));
    const before = [own, other, issuesYear, issues, summary].map((q) => q.fetched());

    const result = await Promise.race([
      refreshSheetWorkflow(client, Doc, { sheetDefId: Sheet, periodKey: Period }).then(() => 'done'),
      new Promise<string>((resolve) => setTimeout(() => resolve('hung'), 1500)),
    ]);

    expect(result).toBe('done');
    const after = [own, other, issuesYear, issues, summary].map((q) => q.fetched());
    // each of the five queries was re-read exactly once
    expect(after.map((n, i) => n - (before[i] ?? 0))).toEqual([1, 1, 1, 1, 1]);
  });
});
