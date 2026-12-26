import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * `BE-08` fields on the tasks screen: attempt, failure reason, correlation,
 * document, author, message.
 *
 * ⚠ The catalog is not loaded here, so `t()` returns a marked key with
 * parameters (`⟦jobs.attemptOf (n=3, max=4)⟧`) — which proves that the
 * text went through the catalog, and with which numbers.
 *
 * ⚠ Codes — only those present in `ErrorCodes.cs` (`ECR-JOB-0409`).
 */

const failedStatus = {
  jobId: 'IExcelExportJob-a1',
  state: 'Failed',
  percent: 40,
  message: null,
  error: null,
  attempt: 3,
  maxAttempts: 4,
  errorCode: 'ECR-JOB-0409',
  correlationId: 'corr-7f3a',
  createdAt: '2026-09-20T08:00:00Z',
  documentId: 42,
};

const list = [
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob-r2',
    percent: 50,
    startedAt: '2026-09-20T09:00:00Z',
    updatedAt: '2026-09-20T09:01:00Z',
    state: 'Running',
    attempt: 2,
    maxAttempts: 4,
    correlationId: 'corr-r2',
    createdByDisplayName: null,
    message: 'Перераховано 5 комірок',
    createdAt: '2026-09-20T08:59:00Z',
    errorCode: null,
    documentId: null,
  },
  {
    jobCode: 'Ecr.Application.Ports.IExcelImportJob',
    jobId: 'IExcelImportJob-f1',
    percent: 10,
    startedAt: '2026-09-20T07:00:00Z',
    updatedAt: '2026-09-20T07:01:00Z',
    state: 'Failed',
    attempt: 1,
    correlationId: 'corr-f1',
    createdByDisplayName: 'Олена Коваль',
    message: null,
    createdAt: '2026-09-20T06:59:00Z',
    errorCode: null,
    documentId: 77,
  },
];

function mockFetch(status: unknown, rows: unknown[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      // S-2 (`D-496`): the page reads the `/api/v1/me` profile (the `System.RunJob` right, task ownership).
      const me = { userId: 7, userName: 'tester', permissions: ['System.ViewHealth'], denies: [], grants: {}, isSimulation: false, language: 'uk', mustChangePassword: false };
      const body = url.endsWith('/api/v1/me') ? me : /\/api\/v1\/jobs\/[^/?]+/.test(url) ? status : rows;

      return new Response(JSON.stringify(body), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(entry: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[entry]}>
        <QueryClientProvider client={client}>
          <JobsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Content of the task drawer (UI-28: the tracking card became a `?panel=` drawer). */
function card(): HTMLElement {
  return document.querySelector('[data-job-detail]') as HTMLElement;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: шторка задачі — поля BE-08', () => {
  it('провал: спроба N з M, код через каталог, кореляція з копіюванням, документ', async () => {
    mockFetch(failedStatus, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦jobs.attemptOf (n=3, max=4)⟧')).toBeTruthy();

    // The code is a catalog string, not the raw code.
    expect(screen.getByText('⟦err.ECR-JOB-0409⟧')).toBeTruthy();
    expect(screen.queryByText('ECR-JOB-0409')).toBeNull();

    expect(screen.getByText('corr-7f3a')).toBeTruthy();
    expect(
      await screen.findByRole('button', { name: '⟦jobs.copyCorrelation⟧' }),
    ).toBeTruthy();

    // The document — a link button "Open document" in the drawer footer.
    const link = await screen.findByRole('link', { name: '⟦audit.documentGone (id=42)⟧' });
    expect(link.getAttribute('href')).toBe('/documents/42');

    expect(card().querySelector('time[datetime="2026-09-20T08:00:00Z"]')).not.toBeNull();
  });

  it('maxAttempts = null — «спроба N» без «з M»', async () => {
    mockFetch({ ...failedStatus, maxAttempts: null }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦jobs.attempt (n=3)⟧')).toBeTruthy();
    expect(screen.queryByText(/jobs\.attemptOf/)).toBeNull();
  });

  it('провал без errorCode — «причину не записано», а не порожнеча', async () => {
    mockFetch({ ...failedStatus, errorCode: null }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦jobs.failureUnrecorded⟧')).toBeTruthy();
  });

  it('C-02b: провал без errorCode, але з текстом Error — показано текст, а не «причину не записано»', async () => {
    mockFetch(
      { ...failedStatus, errorCode: null, error: 'Застосунок перезапущено: задача не завершилася до зупинки процесу.' },
      [],
    );
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(
      await screen.findByText('Застосунок перезапущено: задача не завершилася до зупинки процесу.'),
    ).toBeTruthy();
    expect(screen.queryByText('⟦jobs.failureUnrecorded⟧')).toBeNull();
    expect(screen.getByText('corr-7f3a')).toBeTruthy();
  });

  it('C-02b: провал з errorCode і Error — код через каталог, текст лише згорнутим', async () => {
    mockFetch({ ...failedStatus, error: 'A database error occurred; correlation corr-7f3a' }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦err.ECR-JOB-0409⟧')).toBeTruthy();
    expect(screen.queryByText('⟦jobs.failureUnrecorded⟧')).toBeNull();
  });

  it('H13: a cut reason has the whole one beside it', async () => {
    mockFetch({ ...failedStatus, error: 'Air: 01.2026; … (+1)', errorDetails: 'Air: 01.2026; Water: 02.2026' }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦jobs.errorDetails⟧')).toBeTruthy();
    expect(screen.getByText('Air: 01.2026; Water: 02.2026')).toBeTruthy();
    expect(screen.queryByText('⟦jobs.errorDetailsWithheld⟧')).toBeNull();
  });

  it('H13: a reader who does not see everything is told that the whole reason exists and who can open it', async () => {
    mockFetch({ ...failedStatus, error: 'Air: 01.2026; … (+1)', errorDetails: null, errorDetailsWithheld: true }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('⟦jobs.errorDetailsWithheld⟧')).toBeTruthy();
    expect(screen.queryByText('⟦jobs.errorDetails⟧')).toBeNull();
  });

  it('H13: a whole reason has nothing beside it', async () => {
    mockFetch({ ...failedStatus, error: 'Air: 01.2026' }, []);
    show('/admin/jobs?id=IExcelExportJob-a1');

    expect(await screen.findByText('Air: 01.2026')).toBeTruthy();
    expect(screen.queryByText(/jobs\.errorDetails/)).toBeNull();
  });

  it('дзеркало: успішна задача з першої спроби — ані спроби, ані блоку помилки', async () => {
    mockFetch(
      {
        ...failedStatus,
        state: 'Succeeded',
        percent: 100,
        attempt: 1,
        errorCode: null,
        documentId: null,
      },
      [],
    );
    show('/admin/jobs?id=IExcelExportJob-a1');

    await waitFor(() => expect(card()).not.toBeNull());

    expect(document.querySelector('[data-job-attempt]')).toBeNull();
    expect(document.querySelector('[data-job-failure]')).toBeNull();
    expect(screen.queryByText(/jobs\.attempt/)).toBeNull();
    expect(screen.queryByText(/jobs\.failureUnrecorded|err\./)).toBeNull();
    expect(screen.queryByRole('link', { name: /jobs\.openDocument/ })).toBeNull();
  });
});

describe('JobsPage: перелік задач — поля BE-08', () => {
  it('спроба, автор, повідомлення як є, документ, провал без коду', async () => {
    mockFetch(null, list);
    show('/admin/jobs');

    // Attempt 2, maxAttempts=4 — `JobSummary` now carries the same field as
    // the card's `JobStatus`, so the list row shows "of M" the same way.
    expect(await screen.findByText('⟦jobs.attemptOf (n=2, max=4)⟧')).toBeTruthy();
    expect(screen.queryByText(/^⟦jobs\.attempt \(/)).toBeNull();

    // Attempt 1 — nothing.
    expect(document.querySelectorAll('[data-job-attempt]')).toHaveLength(1);

    // The message is already translated by the server — as is, not through `t()`.
    expect(screen.getByText('Перераховано 5 комірок')).toBeTruthy();
    expect(screen.queryByText(/⟦Перераховано/)).toBeNull();

    // Author: null — the system.
    expect(screen.getByText('⟦jobs.system⟧')).toBeTruthy();
    expect(screen.getByText('Олена Коваль')).toBeTruthy();

    // ✎ UI-28: the document — the second line of the task name (mockup: `twoLine(type,
    // target)`); navigation to it is in the drawer footer.
    expect(screen.getByText('⟦audit.documentGone (id=77)⟧')).toBeTruthy();

    // ✎ UI-28: the failure reason and the queue time — in the drawer, not in the row
    // (mockup: columns Job / Started by / Started / Progress / State).
    expect(document.querySelectorAll('[data-job-failure]')).toHaveLength(0);
    await waitFor(() =>
      expect(document.querySelector('time[datetime="2026-09-20T09:00:00Z"]')).not.toBeNull(),
    );

    // L5: no more than seven columns.
    expect(document.querySelectorAll('thead th').length).toBeLessThanOrEqual(7);
  });

  it('maxAttempts = null у рядку переліку — «спроба N» без «з M»', async () => {
    mockFetch(null, [{ ...list[0], maxAttempts: null }]);
    show('/admin/jobs');

    expect(await screen.findByText('⟦jobs.attempt (n=2)⟧')).toBeTruthy();
    expect(screen.queryByText(/jobs\.attemptOf/)).toBeNull();
  });
});
