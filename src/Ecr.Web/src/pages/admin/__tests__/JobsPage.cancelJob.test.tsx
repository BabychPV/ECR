import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';
import { openDrawerOf, rowOfState } from './jobsTestKit';

/**
 * BE-02: cancelling a background job from the screen.
 *
 * ⛔ The server part (`CancelJobHandler`, `POST /api/v1/jobs/{jobId}/cancel`)
 * and the client hook `useCancelJob` existed, but there was nowhere to CLICK: the guard
 * `Every_server_action_has_a_UI_consumer` is satisfied by a literal
 * path in the hook, so nothing went red — and a twenty-minute recalculation
 * started by mistake could NOT be stopped.
 *
 * ⚠ The list of states in the tests is taken from the server, not from memory:
 * `CancelJobHandler.Active` is exactly `["Queued", "Running"]`
 * (`IntegrationHandlers.cs`). The rest are terminal: the server would answer `409`
 * (`ECR-JOB-0409`), i.e. a button on them is a confirmation doomed in advance
 * to be refused.
 */

/**
 * ⚠ `#` in `jobId` is not exotic but the ordinary format of a recurring job, and
 * it was on it that step 17 of `smoke.ps1` failed: an unencoded `#` in a URL STARTS
 * a FRAGMENT, the path is cut to `/api/v1/jobs/IRecalculationJob`, the server
 * returns 404 — and it looks like "no such job", not like a broken address.
 */
const RunningJobId = 'IRecalculationJob#42';

const jobs: Record<string, unknown>[] = [
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: RunningJobId,
    percent: 40,
    state: 'Running',
    updatedAt: '2026-09-19T10:00:00Z',
  },
  {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: 'IExcelExportJob-0123456789abcdef0123456789abcdef',
    percent: 100,
    state: 'Succeeded',
    updatedAt: '2026-09-19T09:00:00Z',
  },
];

/**
 * Profile `/api/v1/me` (S-2 of the 2026-11 audit, `D-496`): someone else's or a system job is cancelled and retried only by a holder of
 * `System.RunJob`; `System.ViewHealth` opens the screen but gives view only. The jobs in this file have no
 * author (`createdByUserId` absent → system) unless the test sets it itself.
 */
const MeUserId = 7;
let permissions: string[] = ['System.ViewHealth', 'System.RunJob'];

function meResponse(): Response {
  return new Response(
    JSON.stringify({
      userId: MeUserId,
      userName: 'tester',
      permissions,
      denies: [],
      grants: {},
      isSimulation: false,
      language: 'uk',
      mustChangePassword: false,
    }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  );
}

/** All addresses the page went to with the POST method. */
const posted: string[] = [];

/** Whether to hold the cancel response "in flight" (L9-37). */
let holdCancel = false;

/** The second job has failed and is kept until a person starts or cancels it (F372). */
let waiting = false;

function mockFetch(): void {
  posted.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'POST') posted.push(url);

      if (url.includes('/cancel')) {
        if (holdCancel) return new Promise<Response>(() => {});

        return Promise.resolve(
          new Response(JSON.stringify({ jobId: RunningJobId }), {
            status: 202,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (waiting && url.endsWith('/api/v1/jobs/IExcelExportJob-0123456789abcdef0123456789abcdef')) {
        return Promise.resolve(
          new Response(JSON.stringify({ ...jobs[1], state: 'Failed', message: null, error: 'stopped', waitsForPerson: true }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (url.endsWith('/api/v1/me')) return Promise.resolve(meResponse());

      if (url.endsWith('/api/v1/jobs')) {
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

afterEach(() => {
  vi.unstubAllGlobals();
  posted.length = 0;
  holdCancel = false;
  waiting = false;
  permissions = ['System.ViewHealth', 'System.RunJob'];
  delete jobs[0]?.createdByUserId;
});

describe('JobsPage: скасування задачі зі шторки', () => {
  it('задача, що виконується: кнопка → підтвердження → POST із закодованим «#»', async () => {
    mockFetch();
    const user = userEvent.setup();
    show();

    const drawer = await openDrawerOf('Running');
    await user.click(await within(drawer).findByRole('button', { name: '⟦jobs.cancel⟧' }));

    // ⛔ Confirmation is a SEPARATE step, not a toast after the fact: cancelling
    // interrupts work that has already started being computed, and an accidental click costs
    // twenty minutes of someone else's time.
    const dialog = await screen.findByRole('dialog', { name: '⟦jobs.cancel⟧' });
    expect(within(dialog).getByText('⟦jobs.cancelConfirm⟧')).toBeTruthy();

    // ⚠ Until the confirmation is pressed — there is no request. Otherwise the "confirmation"
    // would be mere decoration around an action already sent.
    expect(posted).toEqual([]);

    await user.click(within(dialog).getByRole('button', { name: '⟦jobs.cancel⟧' }));

    await waitFor(() => expect(posted.length).toBe(1));

    // ⛔ Exactly the ENCODED `#` (`%23`), not the raw one: with the raw one the path is cut
    // to `/api/v1/jobs/IRecalculationJob` and the server returns 404.
    expect(posted[0]).toContain('/api/v1/jobs/IRecalculationJob%2342/cancel');
    expect(posted[0]).not.toContain('#');
  });

  it('задача в термінальному стані: кнопки скасування немає', async () => {
    mockFetch();
    show();

    // ⛔ Mutation proof: remove the state-based visibility condition
    // (`isCancellable(openState) &&` in `JobsPage.tsx`) — and the button will appear in
    // the drawer of a successful job, and this test will fail. The `Running` drawer below
    // proves that the button does render at all and its absence here is not
    // "nothing was drawn".
    const done = await openDrawerOf('Succeeded');
    // ⚠ The footer is already drawn (the drawer close button is there), but cancel is not.
    expect(within(done).queryByRole('button', { name: '⟦jobs.cancel⟧' })).toBeNull();

    const running = await openDrawerOf('Running');
    expect(await within(running).findByRole('button', { name: '⟦jobs.cancel⟧' })).toBeTruthy();

    // ⚠ There are no action buttons in the list row any more (UI-28).
    expect(within(rowOfState('Running')).queryByRole('button', { name: '⟦jobs.cancel⟧' })).toBeNull();
  });

  it('F372: a failed job that waits for a person can be cancelled', async () => {
    waiting = true;
    mockFetch();
    show();

    const job = await openDrawerOf('Succeeded');
    expect(await within(job).findByRole('button', { name: '⟦jobs.cancel⟧' })).toBeTruthy();
  });

  it('S-2: чужа й системна задача з самим System.ViewHealth — кнопки скасування немає', async () => {
    // ⛔ Mutation proof: bring back `isCancellable(openState) &&` instead of `canCancelJob(...)` in `JobsPage.tsx` —
    // the button will appear, and the server will answer it with `403` (`CancelJobHandler`, `System.RunJob`).
    permissions = ['System.ViewHealth'];
    mockFetch();
    show();

    const system = await openDrawerOf('Running');
    // ⚠ The footer is drawn (the drawer is open), the profile has already arrived — otherwise "absent" would be "not yet present".
    await waitFor(() => expect(posted).toEqual([]));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(within(system).queryByRole('button', { name: '⟦jobs.cancel⟧' })).toBeNull();
  });

  it('S-2: чужа задача (інший автор) з самим System.ViewHealth — кнопки скасування немає', async () => {
    permissions = ['System.ViewHealth'];
    jobs[0]!.createdByUserId = MeUserId + 1;
    mockFetch();
    show();

    const foreign = await openDrawerOf('Running');
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(within(foreign).queryByRole('button', { name: '⟦jobs.cancel⟧' })).toBeNull();
  });

  it('S-2: свою задачу автор скасовує без System.RunJob', async () => {
    permissions = ['System.ViewHealth'];
    jobs[0]!.createdByUserId = MeUserId;
    mockFetch();
    show();

    const own = await openDrawerOf('Running');
    expect(await within(own).findByRole('button', { name: '⟦jobs.cancel⟧' })).toBeTruthy();
  });

  it('повторний клік підтвердження, поки запит у польоті, другого скасування не шле (L9-37)', async () => {
    mockFetch();
    holdCancel = true;
    const user = userEvent.setup();
    show();

    const drawer = await openDrawerOf('Running');
    await user.click(await within(drawer).findByRole('button', { name: '⟦jobs.cancel⟧' }));
    const dialog = await screen.findByRole('dialog', { name: '⟦jobs.cancel⟧' });

    await user.click(within(dialog).getByRole('button', { name: '⟦jobs.cancel⟧' }));

    // ⚠ The spinner (`usePendingLoading`) turns on only after 100 ms, so the button
    // is still active — exactly this window is hit by a double click or a repeated Enter.
    const pending = await within(dialog).findByRole('button', { name: '⟦jobs.cancelling⟧' });
    await user.click(pending);

    // ⛔ Mutation "remove `if (cancel.isPending) return;`" — two POSTs, red.
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(posted).toHaveLength(1);
  });
});
