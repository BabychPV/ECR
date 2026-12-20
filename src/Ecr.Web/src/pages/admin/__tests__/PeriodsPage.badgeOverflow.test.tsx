import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * Audit pass 5: the period state `Badge` (`periods.state`) was truncated with an ellipsis
 * as soon as the page narrowed — Mantine `Badge .label` (`overflow: hidden;
 * text-overflow: ellipsis`) reacts to any narrowing of an ancestor. `SecurityPage.tsx`
 * already caught and fixed the same defect for the roles matrix by wrapping
 * the `<Table>` in `<ScrollArea>`: the scroll container takes the narrowing on itself
 * instead of the table/badge itself.
 *
 * ⛔ The mutation proof is structural, not visual: jsdom does not compute layout, so
 * the test cannot measure the ellipsis itself. Instead it checks what CURES
 * the defect — the table really is inside `ScrollArea` (Mantine marks it
 * with the stable class `mantine-ScrollArea-root`, not only a hash), and not a bare
 * `<div>`/the page.
 */
const project = {
  id: 7,
  code: 'PRJ-7',
  status: 'Active' as const,
  periodKind: 'Monthly' as const,
  periodCount: 1,
  currentPeriodId: null,
  timeZoneId: 'Europe/Kyiv',
};

const calendar = {
  projectId: 7,
  periodKind: 'Monthly' as const,
  currentPeriodMode: 'Auto' as const,
  timeZoneId: 'Europe/Kyiv',
  // Q-337, lane 2: `PeriodCalendarDto.Policy` — the tooltips of the "Range"/
  // "Grace until" headings now substitute these numbers.
  policy: { id: 1, code: 'ECR-Standard', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
  periods: [
    {
      id: 1,
      periodKey: 202601,
      sequence: 1,
      startsAt: '2026-01-01',
      endsAt: '2026-02-01',
      state: 'Open',
      graceEndsAt: null,
      reopenedUntil: null,
      isCurrent: true,
    },
  ],
};

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Project.Manage'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/projects') && url.includes('/periods')) {
        return new Response(JSON.stringify(calendar), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/projects')) {
        return new Response(JSON.stringify({ items: [project], nextCursor: null, totalCount: 1 }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(): void {
  openPeriodDetails();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/periods?projectId=7']}>
        <QueryClientProvider client={client}>
          <PeriodsPage projectId={7} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('PeriodsPage: таблиця періодів у ScrollArea (аудит-пас 5)', () => {
  it(
    'таблиця з бейджем стану — всередині ScrollArea, а не голою на сторінці',
    async () => {
      mockFetch();
      show();

      const table = await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });
      const scrollArea = table.closest('.mantine-ScrollArea-root');

      expect(scrollArea).not.toBeNull();
    },
    SlowEnvTimeout,
  );
});
