import type { ReactNode } from 'react';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { notifications } from '@mantine/notifications';
import { ExportButton } from '../ExportButton';
import { testTheme } from '@/test/render';

/**
 * Tracking the export job (Q-234).
 *
 * ⛔ Before this test `ExportButton` had NONE: that is why the button stayed
 * on the old, hand-written version of polling (`refetchInterval` by
 * `job.data?.state`, without `job.isError`), while the same pattern for
 * «Recalculate» (`PeriodsPage.tsx`) already got protection via `jobFollow.ts`
 * (`outcomeOf`, `Q-156`). Consequence — when `GET /jobs/{id}` failed (no
 * right, network), `job.data` stayed `undefined` FOREVER: the button spun
 * «Building…» forever, and `refetchInterval` saw `undefined` instead of
 * `'Queued'`/`'Running'` and stopped polling — there was nothing to fetch the file with and
 * nothing reported it.
 *
 * ⛔ A second defect of the same family: the failure message read
 * `JobStatus.Message` (last progress, `IJobProgress.ReportAsync`) instead of
 * `JobStatus.Error` (the real cause, `FinishAsync(..., ex.Message, ...)`).
 * Both fields are strings, both can be empty — so tsc did not catch this.
 */

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

interface JobBody {
  jobId: string;
  state: string;
  percent: number;
  message: string | null;
  error: string | null;
  errorCode?: string | null;
}

/**
 * Routes the fake `fetch` by address: queuing and polling.
 *
 * ⚠ Returns the mock itself — the format tests (FR-4.2) read `init.body` from it
 * of the queuing request, not just the response status: the body carries the
 * chosen `format`, and without this the test would only check that the button
 * went somewhere at all, not WHAT it sent.
 */
function mockFetch(job: JobBody): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);

    if (url.includes('/export') && !url.includes('/jobs/')) {
      return new Response(JSON.stringify({ jobId: job.jobId }), {
        status: 202,
        headers: { 'Content-Type': 'application/json' },
      });
    }

    if (url.includes(`/jobs/${job.jobId}`)) {
      return new Response(JSON.stringify(job), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }

    throw new Error(`неочікуваний запит у тесті: ${url}`);
  });

  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

/** Body of the export queuing request from a call of the fake `fetch`. */
function exportRequestBodyOf(fetchMock: ReturnType<typeof vi.fn>): Record<string, unknown> {
  const call = (fetchMock.mock.calls as unknown[][]).find((args) => {
    const url = String(args[0]);
    return url.includes('/export') && !url.includes('/jobs/');
  });

  if (call === undefined) throw new Error('запиту на постановку в чергу не було');

  const init = call[1] as RequestInit;
  return JSON.parse(String(init.body)) as Record<string, unknown>;
}

/** The same route, but job polling refuses (no right, `Q-156`). */
function mockFetchUnreadableJob(jobId: string): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/export') && !url.includes('/jobs/')) {
        return new Response(JSON.stringify({ jobId }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes(`/jobs/${jobId}`)) {
        return new Response(
          JSON.stringify({
            title: 'Немає права',
            status: 403,
            errorCode: 'ECR-ACCS-0403',
            correlationId: 'cid-1',
          }),
          { status: 403, headers: { 'Content-Type': 'application/json' } },
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ExportButton documentId={1} periodKey={202601} language="en" />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(notifications.show).mockClear();
});

describe('ExportButton: стеження за задачею побудови книги', () => {
  it('завершену задачу — дає посилання на файл', async () => {
    mockFetch({
      jobId: 'job-1',
      state: 'Succeeded',
      percent: 100,
      message: 'export-key-abc',
      error: null,
    });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button'));

    // ✎ `U-25`: the link arrives as a TOAST, not as an element in the button row —
    // so it is taken from the `notifications.show` call and rendered separately.
    await waitFor(() => expect(notifications.show).toHaveBeenCalled());

    const call = vi.mocked(notifications.show).mock.calls[0]?.[0] as { message: ReactNode };
    render(<MantineProvider theme={testTheme}>{call.message}</MantineProvider>);

    const link = screen.getByRole('link', { name: '⟦document.exportReady⟧' });
    expect(link.getAttribute('href')).toContain('export-key-abc');
  });

  it('table filter AC-D: an active table filter (session) and sort (link) do not reach the export request', async () => {
    const query = { filters: [{ col: 'A', op: 'ge', v: '3' }], sort: [{ col: 'A', dir: 'desc' }] };
    window.history.replaceState(null, '', `/?tq=${btoa(JSON.stringify({ 77: { sort: query.sort } })).replace(/=+$/, '')}`);
    window.sessionStorage.setItem('ecr.tq.77', JSON.stringify(query));
    const fetchMock = mockFetch({ jobId: 'job-1', state: 'Running', percent: 10, message: null, error: null });
    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button'));

    await waitFor(() => expect(exportRequestBodyOf(fetchMock)).toBeTruthy());
    // The whole document period is exported: no rows, filters or sort in the request.
    expect(Object.keys(exportRequestBodyOf(fetchMock)).sort()).toEqual(['format', 'includeFormulas', 'includeStyles', 'language', 'periodKey']);
    window.sessionStorage.clear();
    window.history.replaceState(null, '', '/');
  });

  it.each([
    ['⟦document.exportFormatCsv⟧', '⟦document.exportReadyCsv⟧'],
    ['⟦document.exportFormatJson⟧', '⟦document.exportReadyJson⟧'],
  ])('V-10: посилання на файл формату %s підписане за форматом, а не «книга»', async (option, label) => {
    mockFetch({ jobId: 'job-1', state: 'Succeeded', percent: 100, message: 'export-key-abc', error: null });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('radio', { name: option }));
    await user.click(screen.getByRole('button'));

    await waitFor(() => expect(notifications.show).toHaveBeenCalled());

    const call = vi.mocked(notifications.show).mock.calls[0]?.[0] as { message: ReactNode };
    render(<MantineProvider theme={testTheme}>{call.message}</MantineProvider>);

    expect(screen.getByRole('link', { name: label })).toBeTruthy();
    expect(screen.queryByRole('link', { name: '⟦document.exportReady⟧' })).toBeNull();
  });

  it('X-04: провалену задачу — причина з каталогу за кодом, а не сирий `error` і не прогрес', async () => {
    mockFetch({
      jobId: 'job-1',
      state: 'Failed',
      percent: 40,
      // ⚠ Deliberately THREE different sources: `message` — progress before the failure, `error`
      // — the server's `ex.Message` (in Ukrainian, as on the live stand), the code — what
      // the screen translates. The catalogue is not loaded in the test, so there is no known
      // string — and the fallback text must be shown, not the raw one.
      message: 'Формується… 40%',
      error: 'Violation of PRIMARY KEY constraint PK_CellValue',
      errorCode: 'ECR-PRD-0409',
    });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button'));

    await waitFor(() => {
      expect(notifications.show).toHaveBeenCalled();
    });

    const call = vi.mocked(notifications.show).mock.calls[0]?.[0] as { message: string };
    // ⛔ The mutation «bring back `job.data?.error ?? …`» gives raw DB text here.
    expect(call.message).toBe('⟦document.exportFailed⟧');
    expect(call.message).not.toContain('PRIMARY KEY');
    expect(call.message).not.toBe('Формується… 40%');

    // ⛔ The button does not stay «Building…» forever — the main assertion
    // of the regression: the old condition `state !== 'Failed'` would still work here, since
    // the state was READ successfully. Defect no. 1 below checks the case when the state
    // could not be read at all.
    await waitFor(() => {
      // ✎ `U-25`: both labels are now always in the DOM (width does not jump),
      // so the state is read from `data-export-state`, not from `textContent`.
      expect(screen.getByRole('button').getAttribute('data-export-state')).toBe('idle');
    });
  });

  it('стан задачі прочитати не вдалося (`Q-156`) — кнопка НЕ крутиться вічно', async () => {
    mockFetchUnreadableJob('job-2');

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button'));

    // AN-28/L8-01: a click now first saves the unsaved (async) and only then
    // queues the job. Without waiting for the read, «idle» passed vacuously
    // BEFORE the start, and the deferred request leaked into the next test.
    await waitFor(() => {
      expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes('/jobs/'))).toBe(true);
    });

    // ⛔ The main assertion of the regression. Before the fix `job.data` stayed
    // `undefined` FOREVER (the state request failed), `refetchInterval`
    // saw `undefined` instead of `'Queued'`/`'Running'` and stopped polling,
    // while `building` stayed `true` — the button spun «Building…» forever, and
    // the built file (if there was one) could not be fetched.
    await waitFor(() => {
      // ✎ `U-25`: both labels are now always in the DOM (width does not jump),
      // so the state is read from `data-export-state`, not from `textContent`.
      expect(screen.getByRole('button').getAttribute('data-export-state')).toBe('idle');
    });

    // ⚠ And without a toast: the cause is a missing right to READ the job state, not
    // an export failure itself (`PeriodsPage.tsx` follows the same
    // rule for «Recalculate»). Showing an error here would blame the export
    // for something it did not do.
    expect(notifications.show).not.toHaveBeenCalled();
  });
});

/**
 * Export format switch (FR-4.2).
 *
 * ⛔ Before this change `ExportButton` did not accept a format AT ALL: the request always
 * went without `format` (the server defaulted to `xlsx`), and there was no switch in
 * the UI. The test below is red before the change precisely because: `format` in the request body
 * did not appear under any user action.
 *
 * ⚠ The client does NOT validate the chosen value itself — the three allowed contract values
 * (`xlsx`/`csv`/`json`), and the switch shows exactly those; for an
 * unknown format the server responds (`422 err.ECR-REQ-0422.exportFormatUnknown`).
 * So there is no «invalid format» test here — the control is limited to three
 * switch items, a fourth item simply does not exist in the markup.
 */
describe('ExportButton: перемикач формату (ФВ-4.2)', () => {
  it('без вибору перемикача — запит іде з форматом за замовчуванням (`xlsx`)', async () => {
    const fetchMock = mockFetch({
      jobId: 'job-1',
      state: 'Succeeded',
      percent: 100,
      message: 'export-key-abc',
      error: null,
    });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button', { name: /export/i }));

    await waitFor(() => {
      expect(exportRequestBodyOf(fetchMock).format).toBe('xlsx');
    });
  });

  it('вибір «CSV» у перемикачі — запит іде з `format: \'csv\'`', async () => {
    const fetchMock = mockFetch({
      jobId: 'job-1',
      state: 'Succeeded',
      percent: 100,
      message: 'export-key-abc',
      error: null,
    });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('radio', { name: '⟦document.exportFormatCsv⟧' }));
    await user.click(screen.getByRole('button', { name: /export/i }));

    await waitFor(() => {
      expect(exportRequestBodyOf(fetchMock).format).toBe('csv');
    });
  });

  it('вибір «JSON» у перемикачі — запит іде з `format: \'json\'`', async () => {
    const fetchMock = mockFetch({
      jobId: 'job-1',
      state: 'Succeeded',
      percent: 100,
      message: 'export-key-abc',
      error: null,
    });

    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('radio', { name: '⟦document.exportFormatJson⟧' }));
    await user.click(screen.getByRole('button', { name: /export/i }));

    await waitFor(() => {
      expect(exportRequestBodyOf(fetchMock).format).toBe('json');
    });
  });

  it('перемикач показує рівно три пункти — xlsx/csv/json, не більше й не менше', () => {
    mockFetch({ jobId: 'job-1', state: 'Queued', percent: 0, message: null, error: null });

    show();

    expect(screen.getAllByRole('radio')).toHaveLength(3);
  });
});
