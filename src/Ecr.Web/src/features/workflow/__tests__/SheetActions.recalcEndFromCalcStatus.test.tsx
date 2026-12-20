import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { SheetActions } from '../SheetActions';

/**
 * ✎ debts-1216-perf: an explicit sheet recalculation on a tiny document - 12-14 s from the click to "Calculated" (POST 0.3 s).
 * The job state was polled with the PERF-08 back-off (in the queue 2→4→8→15 s): a job that stood in the queue and finished stayed
 * "Recalculating…" until the next back-off step. `calc-status` (the chip polls it every second) already knows there is no job -
 * now this immediately re-asks the job.
 *
 * Mutation: remove the `calc-status` subscription in `SheetActions.tsx` - the first test is red (the next job poll is no
 * earlier than 1.6 s, the back-off step 2 s with a −20 % spread).
 */
const CurrentUser = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
};

const JobId = 'job-recalc-1';
let jobState = 'Queued';
let jobReads = 0;

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function mockFetch(): void {
  jobState = 'Queued';
  jobReads = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) return json(CurrentUser);
      if (url.includes('/recalculate')) return json({ jobId: JobId }, 202);
      if (url.includes('/api/v1/jobs/')) {
        jobReads += 1;
        return json({ jobId: JobId, state: jobState, percent: jobState === 'Succeeded' ? 100 : 0, message: null, error: null });
      }

      return json(null);
    }),
  );
}

function calcStatus(activeJobIds: readonly string[]): unknown {
  return {
    documentId: 1,
    periodKey: 202401,
    year: null,
    resultsStale: false,
    resultsStaleSince: null,
    resultsStaleUndetermined: null,
    staleMonths: [],
    activeJobs: activeJobIds.map((jobId) => ({ jobId, state: 'Queued', kind: 'manual', own: true })),
    calculatedAt: null,
    lastFailure: null,
  };
}

function show(client: QueryClient): void {
  function Harnessed(): JSX.Element {
    return (
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={2} periodKey={202401} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>
    );
  }

  render(<Harnessed />);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: кінець явного перерахунку видно з calc-status, а не з кроку відкладання черги', () => {
  it('calc-status без задачі — задачу перепитано одразу, кнопка перестає «виконуватися»', async () => {
    mockFetch();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    show(client);

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));
    await waitFor(() => expect(screen.getByRole('button', { name: /recalcRunning/i })).toBeTruthy());
    await waitFor(() => expect(jobReads).toBe(1));

    // The job finished on the server; the chip received calc-status already without it.
    jobState = 'Succeeded';
    client.setQueryData(calcStatusKey(1, 202401), calcStatus([]));

    await waitFor(() => expect(screen.queryByRole('button', { name: /recalcRunning/i })).toBeNull(), { timeout: 1_000 });
    expect(jobReads).toBe(2);
  });

  it('calc-status, де задача ще є, — додаткового запиту задачі немає', async () => {
    mockFetch();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    show(client);

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));
    await waitFor(() => expect(jobReads).toBe(1));

    client.setQueryData(calcStatusKey(1, 202401), calcStatus([JobId]));
    client.setQueryData(calcStatusKey(1, 202401), calcStatus([JobId, 'other']));
    await new Promise((resolve) => setTimeout(resolve, 300));

    expect(jobReads).toBe(1);
    expect(screen.getByRole('button', { name: /recalcRunning/i })).toBeTruthy();
  });
});
