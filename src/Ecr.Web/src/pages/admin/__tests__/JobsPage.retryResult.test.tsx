import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, waitFor, within, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';
import { findRowOfState, openDrawerOf, rowOfState } from './jobsTestKit';

/**
 * `RecentJobs` list (`#/admin/jobs`): «Retry» and the link to the result
 * file (`UX-09`, directive No. 11, T10 #40).
 *
 * ⛔ Before this fix the list showed only «view»/«cancel» —
 * `JobRetry`/`JobResultLink` already existed and stood in the «My tasks» drawer
 * (`MyTasksDrawer.test.tsx`), but not in the general jobs table. The same
 * display criterion, the same `JobFacts` components, the same string catalog
 * (`jobs.restart`, `jobs.resultDownload`) — this adds no new keys.
 *
 * ⚠ S-2 (audit 2026-11, `D-496`): `System.ViewHealth`, which opens the route
 * `/admin/jobs`, no longer grants retry of ANOTHER user's job — `System.RunJob`
 * or ownership (`isOwnJobOf`) is needed. Here we prove visibility by STATE, by right and by
 * ownership, and the correctness of `resultUrl`; the pure function `canRestartJob` — in
 * `jobRetry.test.tsx`.
 */

const jobs: Record<string, unknown>[] = [
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob#failed-1',
    percent: 0,
    state: 'Failed',
    errorCode: 'ECR-JOB-0409',
    startedAt: '2026-09-19T10:00:00Z',
    updatedAt: '2026-09-19T10:05:00Z',
  },
  {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: 'IExcelExportJob-succeeded-1',
    percent: 100,
    state: 'Succeeded',
    resultUrl: '/api/v1/documents/42/export/abc-123',
    startedAt: '2026-09-19T09:00:00Z',
    updatedAt: '2026-09-19T09:10:00Z',
  },
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob#running-1',
    percent: 40,
    state: 'Running',
    startedAt: '2026-09-19T11:00:00Z',
    updatedAt: '2026-09-19T11:01:00Z',
  },
];

/**
 * Profile `/api/v1/me` (S-2 of audit 2026-11, `D-496`): another's or a system job is cancelled and retried only by the holder of
 * `System.RunJob`; `System.ViewHealth` opens the screen but gives view only. Jobs in this file have no
 * author (`createdByUserId` is absent → system), unless the test set it itself.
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

/** Addresses the page went to with the POST method. */
const posted: string[] = [];

function mockFetch(): void {
  posted.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'POST') posted.push(url);

      if (url.includes('/restart')) {
        return Promise.resolve(
          new Response(JSON.stringify({ jobId: 'IRecalculationJob#failed-1' }), {
            status: 202,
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
  permissions = ['System.ViewHealth', 'System.RunJob'];
  delete jobs[0]?.createdByUserId;
});

describe('JobsPage: «Повторити» у шторці задачі', () => {
  it('провалена задача — кнопка «Повторити» є й шле POST на /restart', async () => {
    mockFetch();
    show();

    const drawer = await openDrawerOf('Failed');
    fireEvent.click(await within(drawer).findByRole('button', { name: '⟦jobs.restart⟧' }));

    // ⚠ The same reason as in `cancelJob.test.tsx`: `#` in `jobId` starts a
    // URL fragment and must be encoded.
    await waitFor(() => expect(posted.length).toBe(1));
    expect(posted[0]).toBe('/api/v1/jobs/IRecalculationJob%23failed-1/restart');
    expect(posted[0]).not.toContain('#');
  });

  it('S-2: чужа й системна провалена задача з самим System.ViewHealth — кнопки «Повторити» немає', async () => {
    // ⛔ Mutation proof: restore `isOwnJob={false} hasRunJob` (the old «the right belongs to everyone who sees the screen») in
    // `JobsPage.tsx` — the button will appear, and the server will answer it `403` (`RestartJobHandler`, `System.RunJob`).
    permissions = ['System.ViewHealth'];
    mockFetch();
    show();

    const system = await openDrawerOf('Failed');
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(within(system).queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
  });

  it('S-2: свою провалену задачу автор повторює без System.RunJob', async () => {
    permissions = ['System.ViewHealth'];
    jobs[0]!.createdByUserId = MeUserId;
    mockFetch();
    show();

    const own = await openDrawerOf('Failed');
    expect(await within(own).findByRole('button', { name: '⟦jobs.restart⟧' })).toBeTruthy();
  });

  it('мутація: задача не в термінальному невдалому стані — кнопки «Повторити» немає', async () => {
    mockFetch();
    show();

    /*
     * ⛔ Mutation proof: remove the visibility condition (`canRestartJob` /
     * `state === 'Failed'`) — and the button will appear in the `Running` and
     * `Succeeded` drawer, and this test will fail. The `Failed` drawer proves the button
     * renders at all.
     */
    // ⚠ The drawer footer already exists: in `Running` — «Cancel job», in `Succeeded` — the file.
    const running = await openDrawerOf('Running');
    await within(running).findByRole('button', { name: '⟦jobs.cancel⟧' });
    expect(within(running).queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();

    const done = await openDrawerOf('Succeeded');
    await within(done).findByRole('link', { name: '⟦jobs.resultDownload⟧' });
    expect(within(done).queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();

    const failed = await openDrawerOf('Failed');
    expect(await within(failed).findByRole('button', { name: '⟦jobs.restart⟧' })).toBeTruthy();

    // ⚠ The list row no longer has action buttons (UI-28).
    expect(within(rowOfState('Failed')).queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
  });
});

describe('JobsPage: посилання на файл результату у шторці задачі', () => {
  it('resultUrl не null — посилання веде саме на нього', async () => {
    mockFetch();
    show();

    const drawer = await openDrawerOf('Succeeded');
    const link = await within(drawer).findByRole('link', { name: '⟦jobs.resultDownload⟧' });

    /*
     * ⛔ Mutation proof: substitute for `job.resultUrl` an address built
     * from other fields (`documentId`, `message`) — and `href` will stop
     * matching what the server returned.
     */
    expect(link.getAttribute('href')).toBe('/api/v1/documents/42/export/abc-123');
  });

  it('мутація: resultUrl відсутній — посилання ігнорується', async () => {
    mockFetch();
    show();

    const failed = await openDrawerOf('Failed');
    await within(failed).findByRole('button', { name: '⟦jobs.restart⟧' });
    expect(within(failed).queryByRole('link', { name: '⟦jobs.resultDownload⟧' })).toBeNull();

    const running = await openDrawerOf('Running');
    await within(running).findByRole('button', { name: '⟦jobs.cancel⟧' });
    expect(within(running).queryByRole('link', { name: '⟦jobs.resultDownload⟧' })).toBeNull();

    await findRowOfState('Succeeded');
  });
});
