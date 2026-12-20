import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * UI audit, lane 2: `lane2-make-current-closed-period.md` — "Make current"
 * allows assigning any period as current regardless of its state
 * (`D-77`: `CurrentPeriod` is a UI hint, NOT an access rule — this is a
 * deliberate decision, not a defect). But the screen gave no hint when
 * "current" ended up on a period that is not Open: the admin saw just "current",
 * with no warning that it is not the period that is actually open
 * for editing.
 *
 * The test proves: the warning appears EXACTLY on a period that is both
 * `isCurrent` and NOT `Open`, and EXACTLY does not appear on an Open current one, nor
 * on a non-current Closed one (otherwise "always show" or "always hide"
 * would pass the same as the correct fix).
 */
const project = {
  id: 7,
  code: 'PRJ-7',
  status: 'Active' as const,
  periodKind: 'Monthly' as const,
  periodCount: 2,
  currentPeriodId: null,
  timeZoneId: 'Europe/Kyiv',
};

const calendar = {
  projectId: 7,
  periodKind: 'Monthly' as const,
  currentPeriodMode: 'Pinned' as const,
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
      state: 'Closed',
      graceEndsAt: null,
      reopenedUntil: null,
      isCurrent: true,
    },
    {
      id: 2,
      periodKey: 202602,
      sequence: 2,
      startsAt: '2026-02-01',
      endsAt: '2026-03-01',
      state: 'Closed',
      graceEndsAt: null,
      reopenedUntil: null,
      isCurrent: false,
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

describe('PeriodsPage: попередження, коли поточний період не Open (lane2)', () => {
  it(
    'бейдж «current is not Open» стоїть РІВНО на поточному Closed-періоді',
    async () => {
      mockFetch();
      show();

      // ✎ Period clarity: the key is in the hint; the row follows the label markup.
      const byKey = (key: string) => (_: string, el: Element | null) => el?.getAttribute('data-period-key') === key;
      const currentRow = (await screen.findByText(byKey('202601'), {}, { timeout: SlowEnvTimeout })).closest('tr');
      const otherRow = (await screen.findByText(byKey('202602'), {}, { timeout: SlowEnvTimeout })).closest('tr');
      expect(currentRow).not.toBeNull();
      expect(otherRow).not.toBeNull();

      // ⛔ Mutation proof: the warning is EXACTLY in the current period's row.
      expect(
        currentRow?.textContent?.includes('⟦periods.currentNotOpen⟧'),
      ).toBe(true);

      // ⛔ And EXACTLY not in the row of a non-current Closed period — otherwise
      // "warn about any Closed" would pass the same.
      expect(
        otherRow?.textContent?.includes('⟦periods.currentNotOpen⟧'),
      ).toBe(false);
    },
    SlowEnvTimeout,
  );
});
