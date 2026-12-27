import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JobSummary } from '@/api/types';
import { testTheme } from '@/test/render';
import { MyTasksLimit } from '@/features/jobs/api';
import { MyTasksDrawer } from '@/features/jobs/MyTasksDrawer';

/**
 * Content of the "My tasks" drawer: empty state (`L10`) and task facts (`BE-08`).
 *
 * ⚠ The drawer is rendered DIRECTLY, with props, not through `MyTasksLauncher`:
 * the launcher in the neighbouring file is deliberately replaced by a stub (budget guard
 * `D-132`), and checking the real content through it would break exactly
 * that check.
 *
 * ⚠ `QueryClientProvider` is mandatory here even for rows where the «Повторити» button
 * is NOT shown: `JobFacts.JobRetry` calls `useRestartJob` (i.e.
 * `useMutation`) UNCONDITIONALLY, before its own `canRestartJob` check — React
 * forbids conditional hook calls. Without a provider even rendering a task fails
 * `Running`.
 */

function row(over: Partial<JobSummary>): JobSummary {
  return {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: 'IExcelExportJob#7',
    percent: 0,
    startedAt: '2026-09-22T09:58:00Z',
    state: 'Running',
    updatedAt: '2026-09-22T10:00:00Z',
    ...over,
  } as JobSummary;
}

function show(jobs: readonly JobSummary[] | undefined, isPending = false, onClose: () => void = () => undefined): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <MyTasksDrawer
            opened
            onClose={onClose}
            jobs={jobs}
            isPending={isPending}
            error={null}
            onRetry={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('шухляда «My tasks»', () => {
  it('порожньо — і сказано ЧОМУ, а не сама лише порожнеча (L10)', () => {
    show([]);

    /*
     * ⛔ Mutation proof. Remove `emptyHint` from `MyTasksDrawer.tsx` — and the
     * second row goes red, leaving in the drawer exactly the state `L10`
     * is written against: "empty" without a reason is indistinguishable from a failure.
     */
    expect(screen.getByText('⟦jobs.recentEmpty⟧')).toBeTruthy();
    expect(screen.getByText('⟦jobs.myTasksHint⟧')).toBeTruthy();
  });

  it('клік посилання на документ задачі закриває шухляду (onClose)', () => {
    const onClose = vi.fn();
    show([row({ state: 'Failed', errorCode: 'ECR-JOB-0409', documentId: 42 })], false, onClose);

    const link = document.querySelector('[data-my-task] a[href=\"/documents/42\"]');
    expect(link).not.toBeNull();
    fireEvent.click(link as HTMLElement);

    expect(onClose).toHaveBeenCalled();
  });

  it('shows twenty tasks and says that there are more', () => {
    show(Array.from({ length: MyTasksLimit + 1 }, (_, i) => row({ jobId: `IExcelExportJob#${String(i)}` })));

    expect(document.querySelectorAll('[data-my-task]')).toHaveLength(MyTasksLimit);
    expect(screen.getByRole('note').textContent).toBe(`⟦common.shownSoFar (shown=${String(MyTasksLimit)})⟧`);
    expect(document.querySelector('[data-section-count]')?.textContent).toBe(`${String(MyTasksLimit)}+`);
  });

  it('tasks that are not shown here take no place among the twenty', () => {
    const hidden = Array.from({ length: MyTasksLimit }, (_, i) =>
      row({ jobId: `h${String(i)}`, jobCode: 'Ecr.Application.Ports.IFormulaRecalculationJob', state: 'Succeeded' }));
    show([...hidden, row({ jobId: 'seen' })]);

    expect(document.querySelectorAll('[data-my-task]')).toHaveLength(1);
    expect(screen.getByRole('note').textContent).toContain('common.shownSoFar');
    expect(screen.queryByText('⟦jobs.recentEmpty⟧')).toBeNull();
  });

  it('exactly twenty tasks are the whole list', () => {
    show(Array.from({ length: MyTasksLimit }, (_, i) => row({ jobId: `IExcelExportJob#${String(i)}` })));

    expect(document.querySelectorAll('[data-my-task]')).toHaveLength(MyTasksLimit);
    expect(screen.queryByRole('note')).toBeNull();
  });

  it('закрита шухляда не малює нічого (L2)', () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MemoryRouter>
            <MyTasksDrawer
              opened={false}
              onClose={() => undefined}
              jobs={[row({})]}
              isPending={false}
              error={null}
              onRetry={() => undefined}
            />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.querySelector('[data-my-task]')).toBeNull();
  });

  it('провал показує код каталогу, кореляцію і посилання на документ', () => {
    show([
      row({
        jobId: 'IExcelExportJob#9',
        state: 'Failed',
        errorCode: 'ECR-JOB-0409',
        correlationId: 'corr-abc-123',
        documentId: 42,
        attempt: 3,
        maxAttempts: 4,
      }),
    ]);

    // Failure code — through the error catalogue, not the raw server string.
    expect(screen.getByText('⟦err.ECR-JOB-0409⟧')).toBeTruthy();
    expect(screen.getByText('corr-abc-123')).toBeTruthy();

    // The attempt is shown only from the second — here it is the third of four.
    expect(document.querySelector('[data-job-attempt]')).not.toBeNull();

    const link = screen.getByRole('link');
    expect(link.getAttribute('href')).toBe('/documents/42');
  });

  // ⚠ Mark FR-14.26: NOT proven by mutation (permission classifier,
  // 2026-09-27/28; human decision — hand in with a note).
  it('ФВ-14.26: смуга прогресу лише в активної задачі, і рядок несе свій jobId', () => {
    show([row({ jobId: 'a', state: 'Running', percent: 40 })]);
    expect(document.querySelector('[data-my-task][data-job-id="a"]')).not.toBeNull();
    expect(document.querySelectorAll('[role="progressbar"]').length).toBeGreaterThan(0);

    cleanup();

    /*
     * ⛔ A finished task has no bar: "100 %" in `Succeeded` conveys nothing,
     * and in `Failed` it outright lies about the result.
     */
    show([row({ jobId: 'b', state: 'Failed', percent: 100 })]);
    expect(document.querySelectorAll('[role="progressbar"]')).toHaveLength(0);
  });

  it('порядок рядків — той, що віддав сервер (найновіша подія зверху)', () => {
    show([
      row({ jobId: 'newest', updatedAt: '2026-09-22T12:00:00Z' }),
      row({ jobId: 'older', updatedAt: '2026-09-22T08:00:00Z' }),
    ]);

    const ids = [...document.querySelectorAll('[data-my-task]')].map((node) =>
      node.getAttribute('data-job-id'),
    );

    expect(ids).toEqual(['newest', 'older']);
  });
});

/**
 * "Retry" and the result link (`UX-09`).
 *
 * ⛔ The drawer list is ALWAYS `mine=true` (`Q-156`, `useMyTasks`), so every
 * row here is OWN by construction: the check "foreign task without ViewHealth"
 * remains the proof of `JobFacts.canRestartJob` (a pure function, without network and
 * without a tree) — there is nothing here to substitute "foreignness" with, because the drawer
 * never shows foreign tasks.
 */
describe('«Повторити» і посилання на результат (UX-09)', () => {
  /** Intercepts the request to `/restart` and returns the address and method that were sent. */
  function stubRestart(): { url: () => string; method: () => string | undefined } {
    let url = '';
    let method: string | undefined;

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        url = String(input);
        method = init?.method;

        return new Response(JSON.stringify({ jobId: 'IExcelExportJob#9' }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }) as typeof fetch,
    );

    return { url: () => url, method: () => method };
  }

  it('провалена задача — кнопка «Повторити» є, клік шле POST на /restart', async () => {
    const sent = stubRestart();

    show([row({ jobId: 'IExcelExportJob#9', state: 'Failed', canRepeat: true })]);

    fireEvent.click(screen.getByRole('button', { name: '⟦jobs.restart⟧' }));

    // ⚠ The same reason as in `cancelJob.test.ts`: `#` in `jobId` starts a
    // URL fragment and must be encoded, otherwise the server sees a different path.
    await waitFor(() => expect(sent.url()).toBe('/api/v1/jobs/IExcelExportJob%239/restart'));
    expect(sent.method()).toBe('POST');
  });

  // Mutation: offer it for every failed job of one's own.
  it('a failed job that the server would not let its author repeat has no button', () => {
    show([row({ jobId: 'IUnarchiveProjectJob~project7-unarchive~1', state: 'Failed', canRepeat: false })]);

    expect(document.querySelector('[data-my-task]')).not.toBeNull();
    expect(screen.queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
  });

  it('мутація: не-Failed власна задача — кнопки «Повторити» немає (дзеркало)', () => {
    show([row({ jobId: 'x', state: 'Running' })]);

    expect(screen.queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
    expect(document.querySelector('[data-job-retry]')).toBeNull();
  });

  it('resultUrl не null — посилання «Завантажити файл» веде на нього як є', () => {
    show([
      row({
        jobId: 'y',
        state: 'Succeeded',
        resultUrl: '/api/v1/documents/42/export/abc-123',
      }),
    ]);

    /*
     * ⛔ Mutation proof. Substitute for `resultUrl` a construction from `message`
     * or from `documentId` — and `href` stops matching what the
     * server returned: the link would lead to a non-existent file.
     */
    const link = screen.getByRole('link', { name: '⟦jobs.resultDownload⟧' });
    expect(link.getAttribute('href')).toBe('/api/v1/documents/42/export/abc-123');
  });

  it('мутація: resultUrl = null — посилання ігнорується', () => {
    show([row({ jobId: 'z', state: 'Succeeded', resultUrl: null })]);

    expect(document.querySelector('[data-job-result]')).toBeNull();
    expect(screen.queryByRole('link', { name: '⟦jobs.resultDownload⟧' })).toBeNull();
  });
  it('F-27: експорт — людський текст і посилання, а не hex; успішний перерахунок формул прихований', () => {
    show([
      row({
        jobId: 'exp',
        state: 'Succeeded',
        message: '3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09',
        resultUrl: '/api/v1/documents/42/export/3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09',
      }),
      row({
        jobId: 'recalc',
        jobCode: 'Ecr.Application.Ports.IFormulaRecalculationJob',
        state: 'Succeeded',
        message: 'Recalculated cells: 0.',
      }),
    ]);

    expect(screen.getByText('⟦jobs.exportReady⟧')).toBeTruthy();
    expect(screen.queryByText('3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09')).toBeNull();
    expect(screen.getByRole('link', { name: '⟦jobs.resultDownload⟧' })).toBeTruthy();

    // ⛔ Mutation: remove `filter(isShownInMyTasks)` — the recalculation row will return.
    expect(document.querySelector('[data-job-id="recalc"]')).toBeNull();
    expect(screen.queryByText('Recalculated cells: 0.')).toBeNull();
  });
});

describe('перерахунок «з проблемами» і ім’я документа (AC-5, AC-6, AC-7)', () => {
  const recalc = (over: Partial<JobSummary>): JobSummary =>
    row({
      jobCode: 'Ecr.Application.Ports.IRecalculationJob',
      jobId: 'IRecalculationJob#96',
      state: 'Succeeded',
      percent: 100,
      documentId: 96,
      projectCode: 'LAND-TEST',
      documentKey: 'P1-V9-0001',
      ...over,
    });

  it('AC-5: бейдж — похідний стан SucceededWithIssues, а не голе Succeeded', () => {
    show([recalc({ effectiveState: 'SucceededWithIssues' })]);

    const card = document.querySelector('[data-my-task]');
    expect(card?.textContent).toContain('⟦status.job.SucceededWithIssues⟧');
    expect(card?.textContent).not.toContain('⟦status.job.Succeeded⟧');
  });

  it('AC-6: «Open issues» веде на Issues документа і закриває шухляду; без проблем посилання немає', () => {
    const onClose = vi.fn();
    show([recalc({ effectiveState: 'SucceededWithIssues' })], false, onClose);

    const issues = document.querySelector('[data-job-issues]');
    expect(issues?.getAttribute('href')).toBe('/documents/96?panel=issues');
    expect(issues?.textContent).toBe('⟦jobs.openIssues⟧');
    fireEvent.click(issues as HTMLElement);
    expect(onClose).toHaveBeenCalled();

    cleanup();
    show([recalc({ effectiveState: null })]);
    expect(document.querySelector('[data-job-issues]')).toBeNull();
  });

  it('AC-7: документ названо кодом проєкту й ключем (або назвою), а не «Document 96»', () => {
    show([recalc({})]);
    expect(document.querySelector('[data-job-document]')?.textContent).toBe('LAND-TEST · P1-V9-0001');

    cleanup();
    show([recalc({ documentNameL10n: { values: { en: 'Land all methodologies' } } })]);
    expect(document.querySelector('[data-job-document]')?.textContent).toBe('LAND-TEST · Land all methodologies');
  });
});

describe('закриття шухляди (RC15-E)', () => {
  it('onExited викликається після завершення закриття - сюди лаунчер повертає фокус', async () => {
    const onExited = vi.fn();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const tree = (opened: boolean) => (
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MemoryRouter>
            <MyTasksDrawer
              opened={opened}
              onClose={() => undefined}
              onExited={onExited}
              jobs={[]}
              isPending={false}
              error={null}
              onRetry={() => undefined}
            />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>
    );

    const view = render(tree(true));
    expect(onExited).not.toHaveBeenCalled();

    view.rerender(tree(false));
    await waitFor(() => expect(onExited).toHaveBeenCalledTimes(1));
  });
});
