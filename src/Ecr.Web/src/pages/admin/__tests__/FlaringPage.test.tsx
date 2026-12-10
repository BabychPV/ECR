import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { FlaringPage } from '../FlaringPage';

/**
 * Екран «Факели» (✎ integ-flert-ui, L3): перелік суб'єктів, шторка з періодами, «Перерахувати» / «Погодити» і позначка
 * «склад змінено». Дані вигадані (правило власника 10.12: без реальних факелів).
 *
 * ⛔ Доказ: у `CalcSubjectPanel.tsx` прибрати `approved ? … :` з причини вимкнення «Перерахувати» — «погоджений період:
 * дії вимкнені» червоний; прибрати рендер `compositionChanged` — «позначка складу» червоний.
 */
configure({ asyncUtilTimeout: 10_000 });

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const Subject = {
  id: 7,
  code: 'TEST_FLARE_A',
  name: 'Test flare A',
  methodologyId: 3,
  methodologyCode: 'TEST_FLARING',
  dataSourceCode: 'TEST_SRC',
  grain: 'Flare',
  isActive: true,
};

const Open = {
  periodKey: 209703,
  status: 'Open',
  lastRunId: 41,
  sourceRows: 2,
  resultRows: 4,
  calculatedAt: '2097-04-02T08:00:00Z',
  approvedAt: null,
  compositionChanged: false,
};

/** Відкритий період, чий склад змінився після прогону (у черзі на перерахунок). */
const Stale = { ...Open, periodKey: 209704, lastRunId: 42, compositionChanged: true };

const Approved = {
  periodKey: 209702,
  status: 'Approved',
  lastRunId: 40,
  sourceRows: 2,
  resultRows: 4,
  calculatedAt: '2097-03-02T08:00:00Z',
  approvedAt: '2097-03-05T08:00:00Z',
  compositionChanged: true,
};

function serve(options: { canRun?: boolean; canApprove?: boolean } = {}): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
    if (url.includes('/api/v1/me')) {
      return json({
        denies: [],
        grants: {},
        isSimulation: false,
        language: 'en',
        mustChangePassword: false,
        permissions: ['Calculation.View'],
        simulatedForUserId: null,
        userId: 1,
        userName: 'tester',
      });
    }
    if (url.endsWith('/api/v1/calc-subjects')) {
      return json({ items: [Subject], canRun: options.canRun ?? true, canApprove: options.canApprove ?? true });
    }
    if (url.endsWith('/api/v1/calc-subjects/7/periods')) return json([Stale, Open, Approved]);
    if (url.includes('/api/v1/calc-subjects/7/periods/') && url.endsWith('/results')) {
      return json({
        truncated: false,
        items: [{ sourceRowKey: 'F-1', outputCode: 'CO2', value: '12.5', unitId: 1, unitCode: 't', methodologyVersionId: 5 }],
      });
    }
    if (url.endsWith('/periods/209703/approve') && init?.method === 'POST') return json({ ...Open, status: 'Approved', approvedAt: '2097-04-03T08:00:00Z' });
    if (url.endsWith('/periods/209703/run') && init?.method === 'POST') return json({ jobId: 'job-7' }, 202);
    if (url.includes('/api/v1/jobs/')) return json({ jobId: 'job-7', state: 'Running', percent: 10, message: null, error: null });
    return json(null);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

function show(path = '/admin/flaring'): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[path]}>
          <FlaringPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const text = (key: string): string => Catalog[key]!;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('integ-flert-ui: екран «Факели»', () => {
  it('перелік: назва-кнопка, код, методика і джерело', async () => {
    serve();
    await loadCatalog('en', 'private');
    show();

    const name = await screen.findByRole('button', { name: Subject.name });
    const row = name.closest('tr')!;
    expect(within(row).getByText(Subject.code)).toBeTruthy();
    expect(within(row).getByText(Subject.methodologyCode)).toBeTruthy();
    expect(within(row).getByText(Subject.dataSourceCode)).toBeTruthy();
    expect(screen.getByTestId('flaring-export-all')).toBeTruthy();
  });

  it('погоджений період: «Перерахувати» і «Погодити» вимкнені; відкритий — увімкнені', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    const approvedRecalc = await screen.findByTestId('flaring-recalc-209702');
    expect((approvedRecalc as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-approve-209702') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-recalc-209703') as HTMLButtonElement).disabled).toBe(false);
    expect((screen.getByTestId('flaring-approve-209703') as HTMLButtonElement).disabled).toBe(false);
  });

  it('позначка складу: відкритий — «перераховується», погоджений — «змінено після погодження»', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    await screen.findByTestId('flaring-recalc-209704');
    const badges = screen.getAllByTestId('flaring-composition-changed').map((b) => b.textContent);
    expect(badges).toContain(text('flaring.compositionChangedOpen'));
    expect(badges).toContain(text('flaring.compositionChangedApproved'));
  });

  it('відкритий період зі зміненим складом: «Погодити» вимкнене, «Перерахувати» — ні (огляд #1100 №3)', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    const approve = await screen.findByTestId('flaring-approve-209704');
    expect((approve as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-recalc-209704') as HTMLButtonElement).disabled).toBe(false);
  });

  it('без права погодження «Погодити» вимкнене і на відкритому періоді', async () => {
    serve({ canApprove: false });
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    const approve = await screen.findByTestId('flaring-approve-209703');
    expect((approve as HTMLButtonElement).disabled).toBe(true);
  });

  it('«Погодити» → підтвердження → POST approve', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    fireEvent.click(await screen.findByTestId('flaring-approve-209703'));
    const dialog = await screen.findByRole('dialog', { name: /2097/ });
    fireEvent.click(within(dialog).getByRole('button', { name: text('flaring.approve') }));

    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([u, i]) => String(u).endsWith('/periods/209703/approve') && (i as RequestInit | undefined)?.method === 'POST')).toBe(true),
    );
  });

  it('«Перерахувати» → POST run, кнопки вимкнені, поки задача йде', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    fireEvent.click(await screen.findByTestId('flaring-recalc-209703'));
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([u, i]) => String(u).endsWith('/periods/209703/run') && (i as RequestInit | undefined)?.method === 'POST')).toBe(true),
    );
    await waitFor(() => expect((screen.getByTestId('flaring-recalc-209703') as HTMLButtonElement).disabled).toBe(true));
  });

  it('результати вибраного періоду: рядок, вихід, значення й одиниця', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');

    expect(await screen.findByText('F-1')).toBeTruthy();
    expect(screen.getByText('CO2')).toBeTruthy();
    expect(screen.getByText('12.5')).toBeTruthy();
  });
});
