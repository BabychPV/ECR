import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';

/**
 * The periods page: the "error", "empty", "loading" states of the two
 * main requests — the projects list and the period calendar (`FV-14.22`).
 *
 * ⚠ There are TWO projects in the fixture: with one, the auto-select (`U-10`) would fire and
 * mix the calendar request in where only the list is checked.
 */
configure({ asyncUtilTimeout: 10_000 });

const projects = [
  { id: 1, code: 'PRJ_ONE', status: 'Active' },
  { id: 2, code: 'PRJ_TWO', status: 'Active' },
];

const json = (body: unknown): Promise<Response> =>
  Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));

const problem = (status: number, errorCode: string): Promise<Response> =>
  Promise.resolve(
    new Response(
      JSON.stringify({
        title: status === 403 ? 'Forbidden' : 'Server error',
        status,
        errorCode,
        correlationId: 'corr-periods',
        detail: null,
      }),
      { status, headers: { 'Content-Type': 'application/problem+json' } },
    ),
  );

const pending = (): Promise<Response> => new Promise<Response>(() => undefined);

/** The addresses the page went to. */
let requested: string[] = [];

function serve(answer: { projects: () => Promise<Response>; periods?: () => Promise<Response> }): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);

      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: [],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      // ⚠ The calendar comes before the list: its address contains the list's address.
      if (/\/api\/v1\/projects\/\d+\/periods/.test(url)) return (answer.periods ?? pending)();
      if (url.includes('/api/v1/projects')) return answer.projects();

      return json(null);
    }),
  );
}

function show(path = '/admin/periods'): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <PeriodsPage projectId={1} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  requested = [];
  vi.unstubAllGlobals();
});


describe('PeriodsPage — стани календаря обраного проєкту', () => {
  const listed = (): Promise<Response> => json({ items: projects, nextCursor: null, totalCount: projects.length });

  it('500: показує помилку з кодом, а не «періодів немає»', async () => {
    serve({ projects: listed, periods: () => problem(500, 'ECR-SYS-0500') });
    show('/admin/periods?projectId=1');

    expect(await screen.findByText('ECR-SYS-0500', { exact: false })).toBeTruthy();
    expect(screen.queryByText('⟦periods.noPeriods⟧')).toBeNull();
  });

  it('403: стан «немає права», а не «періодів немає»', async () => {
    serve({ projects: listed, periods: () => problem(403, 'ECR-AUTH-0403') });
    show('/admin/periods?projectId=1');

    const alerts = await screen.findAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('ECR-AUTH-0403');
    expect(screen.queryByText('⟦periods.noPeriods⟧')).toBeNull();
  });

  it('порожній календар: пояснення «періодів немає» і жодної таблиці', async () => {
    serve({
      projects: listed,
      periods: () =>
        json({
          timeZoneId: 'Asia/Aqtau',
          policy: { code: 'ECR-Standard', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45 },
          periods: [],
        }),
    });
    show('/admin/periods?projectId=1');

    expect(await screen.findByText('⟦periods.noPeriods⟧')).toBeTruthy();
    // ✎ UI-33: the "All projects" table under the calendar is a different table; there is no project
    // calendar (period rows).
    const tables = screen.queryAllByRole('table');
    expect(tables.filter((table) => table.closest('[data-testid="periods-overview"]') === null)).toHaveLength(0);
    expect(document.querySelector('[data-period-row]')).toBeNull();
  });

  it('у дорозі: «завантаження», а не «періодів немає»', async () => {
    serve({ projects: listed, periods: pending });
    show('/admin/periods?projectId=1');

    // The calendar request really went out — exactly it is in flight.
    await waitFor(() => {
      expect(requested.some((url) => url.includes('/api/v1/projects/1/periods'))).toBe(true);
    });
    const busy = await screen.findAllByRole('status');
    expect(busy.some((node) => node.getAttribute('aria-busy') === 'true')).toBe(true);
    expect(screen.queryByText('⟦periods.noPeriods⟧')).toBeNull();
  });
});
