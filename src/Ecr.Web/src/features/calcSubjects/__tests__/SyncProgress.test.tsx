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
 * ✎ all1217-pi-data-flow — дефект людини 17.12 (live, потік FLERT_CONT_SG_PI, calc subject 19): після «Synchronise» тост
 * «Synchronisation is queued.» крутився без кінця, у панелі — «running now» і «NO DATA REACHES IT», задача жива з
 * Percent=0 / Message=NULL понад 5 хв.
 *
 * AC-0 (випадок людини на копії): короткий тост «запущено» без спінера; у панелі — смуга, «місяць 3 з 12 … 420 рядків», час,
 * «Скасувати»; жодного «No data reaches it», поки синк іде. AC-U (те саме правило — будь-який потік): збій показує текст
 * помилки, скасування — «скасовано».
 *
 * ⛔ Доказ: повернути `loading: true, autoClose: false` у `jobTracker.track` — «тост не крутиться» червоний; у `chainOf` не
 * замінювати idle на syncing — «No data reaches it» червоний; не рендерити `SyncProgress` — смуги немає.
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

/** Стенд: перший синк потоку (нічого не збережено), задача — у стані `job`; решта — фікстури сторінки. */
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

    // Перший рендер файлу тягне лінивий чанк сторінки — довший запас лише тут.
    fireEvent.click(await screen.findByTestId('extcalc-sync', {}, { timeout: 30_000 }));

    // Тост короткий: текст «запущено», без індикатора завантаження.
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

    // Перший синк іде: жоден крок не каже «дані не доходять».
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

  it('час — «чч:хх:сс» без слів', () => {
    expect(elapsedText(0)).toBe('00:00:00');
    expect(elapsedText(65_000)).toBe('00:01:05');
    expect(elapsedText(3_725_000)).toBe('01:02:05');
  });
});
