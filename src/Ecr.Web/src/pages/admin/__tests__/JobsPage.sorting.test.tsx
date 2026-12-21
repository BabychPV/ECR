import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * The job list was moved to the suite's `DataTable` (`UI-06`, layer 3) — and with
 * the table the screen got SORTING, which it did not have before.
 *
 * ⛔ This is new behaviour, so it has its own test: the five existing `JobsPage.*`
 * suites check what was there before the move, and all five stayed
 * green without any edit — which is exactly what proves the move broke
 * nothing. But none of them would notice if sorting silently did
 * nothing.
 *
 * ⚠ The quietest way to «have sorting» is a clickable header that only swaps
 * the arrow. So the ROW ORDER is compared here, not the header state.
 */

const jobs = [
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

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/jobs')) {
        return Promise.resolve(
          new Response(JSON.stringify(jobs), {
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

/** The order of states in the list top to bottom — it is the row order. */
function statesInOrder(): readonly string[] {
  return [...document.querySelectorAll('[data-status-state]')].map(
    (node) => node.getAttribute('data-status-state') ?? '',
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: перелік на DataTable набору', () => {
  it('клац по шапці «Стан» переставляє РЯДКИ, а не лише стрілку', async () => {
    mockFetch();
    const user = userEvent.setup();
    show();

    // The order in which the server answered: Running first, then Succeeded.
    await waitFor(() => expect(statesInOrder()).toEqual(['Running', 'Succeeded']));

    await user.click(screen.getByRole('button', { name: '⟦jobs.recentState⟧' }));

    /*
     * ⛔ Mutation proof: set `sortable: false` on the state column — the header
     * stops being a button, and `getByRole('button', …)` above will not find it
     * at all. Change `key` to any other name — `DataTable` will take
     * `row['other']`, i.e. `undefined` for both rows, and both comparisons
     * below will give the same order in which the server answered.
     *
     * ⚠ But removing `sortValue` in this column breaks NOTHING, and this was
     * verified, not assumed: the column key is `state`, so `DataTable`
     * takes `row['state']` itself. That is why there is no extra prop in the code: it
     * would look necessary.
     */
    await waitFor(() => expect(statesInOrder()).toEqual(['Running', 'Succeeded']));

    await user.click(screen.getByRole('button', { name: '⟦jobs.recentState⟧' }));

    await waitFor(() => expect(statesInOrder()).toEqual(['Succeeded', 'Running']));
  });

  it('колонка прогресу не сортується — смуга не має значення, за яким порівнювати', async () => {
    /*
     * ⚠ This is not a cosmetic detail. A clickable header over a column without
     * a scalar value promises an action that will not happen, and the user will decide
     * that the list broke, not that there is nothing to sort by here.
     *
     * ✎ UI-28: the actions column is gone (actions are in the drawer); the non-sortable one now is
     * the «Progress» column (a bar for `Running`, «stopped at N %» for the rest).
     */
    mockFetch();
    show();

    await screen.findByRole('table');

    const headers = screen.getAllByRole('columnheader');
    const actions = headers.find((node) => node.textContent?.includes('⟦jobs.progress⟧'));
    expect(actions).toBeDefined();

    // ⚠ First make sure clickable headers exist at all — otherwise
    // the assertion would stay green even on a table where NOTHING sorts.
    expect(headers[0]?.querySelector('button')).not.toBeNull();
    expect(actions?.querySelector('button')).toBeNull();
  });
});
