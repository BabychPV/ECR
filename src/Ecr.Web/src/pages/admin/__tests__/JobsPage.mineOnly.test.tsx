import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * BE-08: «only my jobs» on the queue screen.
 *
 * ⛔ `mine=true` is an access boundary, not cosmetics: the server returns own jobs
 * WITHOUT the `System.ViewHealth` right (`Q-156`), others' — no, and without this parameter
 * the list of own recalculations was unreachable altogether. So the flag must
 * reach the ADDRESS: a checkbox that only filters an already received array would
 * do nothing — the server would answer such a user `403` before
 * filtering.
 *
 * ⚠ There is no owner id in the address and there cannot be: the server takes it from
 * the session. The test for that lives on the server (`JobListMineTests`) — where there is
 * a model binding that is the only thing one can try to bypass.
 */

const allJobs = [
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob#42',
    percent: 40,
    startedAt: '2026-09-19T09:58:00Z',
    state: 'Running',
    updatedAt: '2026-09-19T10:00:00Z',
  },
  {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: 'IExcelExportJob-alien',
    percent: 100,
    startedAt: '2026-09-19T08:55:00Z',
    state: 'Succeeded',
    updatedAt: '2026-09-19T09:00:00Z',
  },
];

/** The same as the server would return for `mine=true`: there is no other user's job in the set. */
const mineJobs = [allJobs[0]];

/** All list addresses the page went to. */
const requested: string[] = [];

function mockFetch(): void {
  requested.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/jobs')) {
        requested.push(url);

        return Promise.resolve(
          new Response(JSON.stringify(url.includes('mine=true') ? mineJobs : allJobs), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      return Promise.resolve(new Response(JSON.stringify(null), { status: 404 }));
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/admin/jobs']}>
        <QueryClientProvider client={client}>
          <JobsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/**
 * Whether the list has a row in this state.
 *
 * ✎ 2026-09-19. Here stood `screen.getByText('Succeeded')` — a search by SERVER
 * CODE as by visible text. Since the state is drawn by `StatusBadge`, the label
 * comes from the catalog (`status.job.*`): the server code is not interface text and
 * is not translated. The locator was moved to `data-status-state` — an attribute that
 * the suite puts into the markup specifically for tests and e2e.
 *
 * ⚠ The test assertion did NOT change: the other user's job must disappear, own must remain.
 * The attribute is bound to the state more precisely than a word match in text.
 */
function hasState(state: string): boolean {
  return document.querySelector(`[data-status-state="${state}"]`) !== null;
}

afterEach(() => {
  vi.unstubAllGlobals();
  requested.length = 0;
});

describe('JobsPage: лише мої задачі', () => {
  it('прапорець доходить до адреси, і чужа задача зникає з переліку', async () => {
    mockFetch();
    const user = userEvent.setup();
    show();

    // First — the whole queue: the screen opens only with `System.ViewHealth`, and
    // for its owner narrowing to own would be a surprise.
    await waitFor(() => expect(hasState('Succeeded')).toBe(true));
    await waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(requested.every((u) => !u.includes('mine='))).toBe(true);

    await user.click(screen.getByRole('checkbox', { name: '⟦jobs.mineOnly⟧' }));

    // ⛔ Mutation proof: remove `mine` from the address in `recentJobsUrl`
    // (`features/jobs/api.ts`) or from the query key in `useRecentJobs` — and an address
    // with `mine=true` will never arrive here: in the first case it will not exist
    // at all, in the second React Query will return a cached answer to a DIFFERENT
    // question without going to the server.
    await waitFor(() => expect(requested.some((u) => u.includes('mine=true'))).toBe(true));

    // The other user's job disappeared, own remained — i.e. what the server returned
    // for the narrowed query is shown, not an old array filtered on the client.
    await waitFor(() => expect(hasState('Succeeded')).toBe(false));
    expect(hasState('Running')).toBe(true);
  });

  it('момент старту задачі видно в переліку', async () => {
    mockFetch();
    show();

    /*
     * ⚠ The `startedAt` field was added by the server in this same PR. A column nobody
     * shows would make it «data that arrived and nobody needs»:
     * the question «when did this start» comes first as soon as a job hangs.
     *
     * ✎ 2026-09-19, A BEHAVIOUR CHANGE, not a locator tweak. Here stood
     * `findByText('2026-09-19T09:58:00Z')` — and it would fail, because the user
     * no longer sees the RAW string: the moment is drawn by `Timestamp` (`UI-07`).
     * The locator was moved to `<time dateTime>` precisely because the exact value
     * did not go anywhere — it is in the markup. The test assertion did not change:
     * the start moment of the first job is on screen.
     */
    await waitFor(() =>
      expect(
        document.querySelector('time[datetime="2026-09-19T09:58:00Z"]'),
        'момент старту не доїхав до розмітки',
      ).not.toBeNull(),
    );
  });
});
