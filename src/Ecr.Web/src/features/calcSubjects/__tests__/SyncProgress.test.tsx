import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { serve } from '@/pages/admin/__tests__/externalCalculationsFixtures';
import { ExternalCalculationsPage } from '@/pages/admin/ExternalCalculationsPage';
import { elapsedText } from '../SyncProgress';

/**
 * ✎ all1217-pi-data-flow — human defect 17.12 (live, stream FLERT_CONT_SG_PI, calc subject 19): after «Synchronise» the toast
 * «Synchronisation is queued.» spun endlessly, the panel showed «running now» and «NO DATA REACHES IT», the job was alive with
 * Percent=0 / Message=NULL for over 5 min.
 *
 * AC-0 (the human's case on the copy): a short «started» toast without a spinner; in the panel — a bar, «month 3 of 12 … 420 rows», time,
 * «Cancel»; no «No data reaches it» while the sync runs. AC-U (the same rule — any stream): a failure shows the error
 * text, cancellation — «cancelled».
 *
 * ⛔ Proof: put back `loading: true, autoClose: false` in `jobTracker.track` — «the toast does not spin» goes red; in `chainOf` do not
 * replace idle with syncing — «No data reaches it» goes red; do not render `SyncProgress` — no bar.
 */
configure({ asyncUtilTimeout: 10_000 });

const StepMessage = 'Month 3 of 12 (2026-03): 420 rows read so far';

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <Notifications />
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/external-calculations?panel=subject-7']}>
          <Routes>
            <Route path="/admin/external-calculations" element={<ExternalCalculationsPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Stand: the first sync of a stream (nothing stored), the job is in state `job`; the rest are page fixtures. */
function stand(job: Record<string, unknown>): ReturnType<typeof vi.fn> {
  const base = serve({ pipeline: { subjectId: 7, steps: [{ step: 'source', count: 0, label: 'Never', message: null }, { step: 'stored', count: 0, label: null, message: null }, { step: 'results', count: 0, label: null, message: null }] } });
  const inner = base.getMockImplementation() as (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/api/v1/jobs/') && url.endsWith('/cancel')) {
      return new Response(JSON.stringify({ jobId: 'job-sync' }), { status: 202, headers: { 'Content-Type': 'application/json' } });
    }
    if (url.includes('/api/v1/jobs/')) {
      return new Response(JSON.stringify({ jobId: 'job-sync', createdAt: new Date(Date.now() - 65_000).toISOString(), ...job }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }
    return inner(input, init);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  sessionStorage.removeItem('extcalc-jobs');
});

describe('all1217: хід синку потоку замість нескінченного спінера', () => {
  it('AC-0: тост «запущено» без спінера; смуга з місяцем/рядками/часом; «Скасувати»; жодного «No data reaches it»', { timeout: 60_000 }, async () => {
    sessionStorage.removeItem('extcalc-jobs');
    const fetchMock = stand({ state: 'Running', percent: 16, message: StepMessage, error: null });
    await loadCatalog('en', 'private');
    show();

    // The first render of the file pulls the lazy page chunk — a longer margin only here.
    fireEvent.click(await screen.findByTestId('extcalc-sync', {}, { timeout: 30_000 }));

    // The toast is short: the «started» text, without a loading indicator.
    const toast = await screen.findByText(Catalog['extcalc.syncStarted']!);
    const root = toast.closest('.mantine-Notification-root');
    expect(root).not.toBeNull();
    expect(root?.querySelector('.mantine-Notification-loader')).toBeNull();
    expect(root?.querySelector('.mantine-Notification-closeButton')).not.toBeNull();
    expect(screen.queryByText(Catalog['extcalc.syncQueued']!)).toBeNull();

    const panel = await screen.findByTestId('extcalc-sync-progress');
    await waitFor(() => expect(screen.getByTestId('extcalc-sync-message').textContent).toBe(StepMessage));
    expect(screen.getByTestId('extcalc-sync-bar').getAttribute('data-percent')).toBe('16');
    expect(screen.getByTestId('extcalc-sync-elapsed').textContent).toMatch(/00:01:0\d/);
    expect(panel.textContent).toContain(Catalog['extcalc.syncProgress.title']);

    // The first sync is running: no step says «data is not arriving».
    expect(document.querySelector('[data-step-state="idle"]')).toBeNull();
    expect(document.querySelectorAll('[data-step-state="syncing"]').length).toBeGreaterThan(0);
    expect(document.body.textContent).not.toContain(Catalog['pipeline.state.idle']);

    fireEvent.click(screen.getByTestId('extcalc-sync-cancel'));
    await screen.findByTestId('extcalc-sync-cancel-asked');
    expect(
      fetchMock.mock.calls.some(([u, i]) => String(u).endsWith('/api/v1/jobs/job-sync/cancel') && (i as RequestInit | undefined)?.method === 'POST'),
    ).toBe(true);
  });

  it('AC-U: збій — підсумок із текстом помилки в панелі; скасування — «скасовано»', async () => {
    stand({ state: 'Failed', percent: 41, message: null, error: 'PI read stopped after 60 min' });
    await loadCatalog('en', 'private');
    show();
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    const result = await screen.findByTestId('extcalc-sync-result');
    expect(result.getAttribute('data-sync-state')).toBe('Failed');
    expect(result.textContent).toContain(Catalog['extcalc.syncResult.Failed']);
    expect(result.textContent).toContain('PI read stopped after 60 min');
    cleanup();
    sessionStorage.removeItem('extcalc-jobs');

    stand({ state: 'Cancelled', percent: 25, message: null, error: null });
    show();
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    const cancelled = await screen.findByTestId('extcalc-sync-result');
    expect(cancelled.getAttribute('data-sync-state')).toBe('Cancelled');
    expect(cancelled.textContent).toContain(Catalog['extcalc.syncResult.Cancelled']);
  });

  // ✎ review L #1312 MED-1: the job state cannot be read (404 — job removed / restart; network down) — not «queued» with an
  // animated bar and a live «Cancel» forever, but a «state unknown» summary without «Cancel»; the tracker key is removed.
  // ⛔ Proof: put back `state = job.data?.state ?? 'Queued'` without isError — red.
  it.each([
    ['404', (): Promise<Response> => Promise.resolve(new Response(JSON.stringify({ code: 'ECR-NF-0404' }), { status: 404, headers: { 'Content-Type': 'application/problem+json' } }))],
    ['мережа', (): Promise<Response> => Promise.reject(new TypeError('Failed to fetch'))],
  ])('MED-1: стан задачі не читається (%s) — «стан невідомий», без «Скасувати», ключ знято', async (_name, jobResponse) => {
    const base = serve({ pipeline: { subjectId: 7, steps: [{ step: 'source', count: 0, label: 'Never', message: null }, { step: 'stored', count: 0, label: null, message: null }, { step: 'results', count: 0, label: null, message: null }] } });
    const inner = base.getMockImplementation() as (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) =>
      String(input).includes('/api/v1/jobs/') ? jobResponse() : inner(input, init)));
    await loadCatalog('en', 'private');
    show();
    fireEvent.click(await screen.findByTestId('extcalc-sync'));

    const result = await screen.findByTestId('extcalc-sync-result');
    expect(result.getAttribute('data-sync-state')).toBe('Unknown');
    expect(result.textContent).toContain(Catalog['extcalc.syncResult.Unknown']);
    expect(result.textContent).toContain(Catalog['extcalc.syncResult.unknownDetail']);
    expect(screen.queryByTestId('extcalc-sync-progress')).toBeNull();
    expect(screen.queryByTestId('extcalc-sync-cancel')).toBeNull();
    await waitFor(() => expect(sessionStorage.getItem('extcalc-jobs') ?? '{}').not.toContain('job-sync'));
  });

  it('час — «чч:хх:сс» без слів', () => {
    expect(elapsedText(0)).toBe('00:00:00');
    expect(elapsedText(65_000)).toBe('00:01:05');
    expect(elapsedText(3_725_000)).toBe('01:02:05');
  });
});
