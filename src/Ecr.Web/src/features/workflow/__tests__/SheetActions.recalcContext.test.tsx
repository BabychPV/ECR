import type { JSX } from 'react';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * Audit 2026-09-16, §10.6: the recalculation state "leaked" between switches of
 * sheet/period.
 *
 * ⛔ The component is not remounted when the sheet/period is switched (`DocumentPage.tsx`
 * renders `<SheetActions>` without a `key`), and the completion effect closed over
 * the CURRENT props `documentId`/`periodKey` - not over those that were active when the
 * job was queued.
 *
 * **Scenario:** an operator on period 202401 presses "Recalculate" and switches
 * to 202402 before completion. There are three consequences, and all three are silent:
 *   1. the button on 202402 shows "running", although nothing is queued there;
 *   2. the toast "recalculation completed" appears while the operator looks at
 *      202402 - without any mention of WHICH period completed;
 *   3. the cache `['document', id, 202402]` is invalidated instead of `202401` - the period
 *      that was really recalculated never gets the update.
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

/** The state returned by `GET /jobs/{id}` - the test changes it in the middle of a run. */
let jobState = 'Running';

/** The periods the recalculation requests came with. */
const enqueued: number[] = [];

/** The toasts shown. */
const shown: string[] = [];

vi.mock('@/shared/ui/notify', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/shared/ui/notify')>();

  return {
    ...actual,
    showDone: (message: string) => {
      shown.push(message);
    },
  };
});

function mockFetch(): void {
  jobState = 'Running';
  enqueued.length = 0;
  shown.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(CurrentUser), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/recalculate')) {
        const body = JSON.parse(String(init?.body ?? '{}')) as { periodKey?: number };
        enqueued.push(body.periodKey ?? 0);

        return new Response(JSON.stringify({ jobId: 'job-202401' }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/jobs/')) {
        return new Response(
          JSON.stringify({
            jobId: 'job-202401',
            state: jobState,
            percent: jobState === 'Running' ? 10 : 100,
            message: null,
            error: null,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

interface Harness {
  switchPeriod: (periodKey: number) => void;
  invalidated: unknown[][];
}

function show(): Harness {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  // ⚠ The invalidation keys are read from the REAL `QueryClient` - they are exactly what
  // decides whose data are reread.
  const invalidated: unknown[][] = [];
  const original = client.invalidateQueries.bind(client);
  client.invalidateQueries = ((filters?: { queryKey?: unknown[] }) => {
    if (filters?.queryKey !== undefined) invalidated.push(filters.queryKey);

    return original(filters as Parameters<typeof original>[0]);
  }) as typeof client.invalidateQueries;

  function Harnessed({ periodKey }: { periodKey: number }): JSX.Element {
    return (
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={2} periodKey={periodKey} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>
    );
  }

  const view = render(<Harnessed periodKey={202401} />);

  // ⛔ Precisely `rerender`: a period change in the document header CHANGES THE PROP of the
  // same mounted `SheetActions` - a new `render` would not reproduce the defect.
  return {
    switchPeriod: (periodKey: number) => view.rerender(<Harnessed periodKey={periodKey} />),
    invalidated,
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: перерахунок належить своєму періоду (§10.6)', () => {
  it('кнопка на іншому періоді не показує «виконується» чужої задачі', async () => {
    mockFetch();
    const { switchPeriod } = show();

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));

    // A job on its way - on ITS OWN period the button really is "running".
    await waitFor(() => expect(screen.getByRole('button', { name: /recalcRunning/i })).toBeTruthy());
    expect(enqueued).toEqual([202401]);

    switchPeriod(202402);

    // ⛔ Mutation proof (RED before the fix): `recalcJobId` did not depend on the
    // period, so the button on 202402 spun on a job nobody had
    // queued there - and a repeated recalculation of that period was unavailable.
    await waitFor(() =>
      expect(screen.queryByRole('button', { name: /recalcRunning/i })).toBeNull(),
    );
    expect(screen.getByRole('button', { name: /recalculate/i })).toBeTruthy();
  });

  it('завершення інвалідує період, який перерахувався, а не той, що на екрані', async () => {
    mockFetch();
    const { switchPeriod, invalidated } = show();

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));
    await waitFor(() => expect(enqueued).toEqual([202401]));

    switchPeriod(202402);
    invalidated.length = 0;

    jobState = 'Succeeded';

    await waitFor(() => expect(shown.some((message) => message.includes('recalcDone'))).toBe(true), {
      timeout: 10_000,
    });

    // ⛔ Mutation proof (RED before the fix): the effect closed over the CURRENT
    // `periodKey`, so `202402` was invalidated - the period that was not recalculated
    // - while `202401` stayed with the old numbers under the caption "recalculated".
    expect(invalidated).toContainEqual(['document', 1, 202401]);
    expect(invalidated).not.toContainEqual(['document', 1, 202402]);
  });

  it('тост завершення називає період, до якого він стосується', async () => {
    mockFetch();
    const { switchPeriod } = show();

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));
    await waitFor(() => expect(enqueued).toEqual([202401]));

    switchPeriod(202402);
    jobState = 'Succeeded';

    await waitFor(() => expect(shown).toHaveLength(2), { timeout: 10_000 });

    // ⚠ The toast "recalculation completed" without a period, shown over ANOTHER
    // period, states a falsehood about what the operator is looking at. No new
    // catalog row is added here (the catalog lives in the DB seed, outside this
    // package) - the period is appended to the existing row with the same `·` that is already
    // used in the dialog captions.
    expect(shown[1]).toContain('202401');
  });

  it('завершення перерахунку інвалідує зведення переліку - чіп «Needs recalculation (N)»', async () => {
    mockFetch();
    const { invalidated } = show();

    fireEvent.click(await screen.findByRole('button', { name: /recalculate/i }));
    await waitFor(() => expect(enqueued).toEqual([202401]));
    invalidated.length = 0;

    jobState = 'Succeeded';

    await waitFor(() => expect(shown.some((message) => message.includes('recalcDone'))).toBe(true), {
      timeout: 10_000,
    });

    // ⛔ Mutation proof: remove `invalidateQueries(['documents', 'summary'])` in `SheetActions.tsx` -
    // the chip in the list would stay with the old number until the TTL expires.
    expect(invalidated).toContainEqual(['documents', 'summary']);
  });
});
