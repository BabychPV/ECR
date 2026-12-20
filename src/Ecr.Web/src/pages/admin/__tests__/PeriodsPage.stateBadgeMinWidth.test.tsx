import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * UI audit, lane 8: `lane8-period-state-badge-truncated.md` — the previous
 * fix (Audit pass 5, `PeriodsPage.badgeOverflow.test.tsx`) wrapped the table
 * in `ScrollArea`, but this turned out to be INSUFFICIENT: a live check in
 * the browser (~554px, the typical Browser pane width) showed the state badge as
 * an unreadable "S…" instead of "SCHEDULED".
 *
 * The root cause — `table-layout: auto` takes the column width from what is actually
 * RENDERED; `.mantine-Badge-label`'s own `overflow: hidden` lets
 * it "fit" into any width, so the table stays at 100% of the
 * container width instead of switching `ScrollArea` to horizontal scrolling.
 * `miw="fit-content"` on the `Badge` itself keeps its minimum width exactly
 * equal to the text — confirmed by a live measurement in the browser: without this style
 * `label`'s `clientWidth` (9px) is many times smaller than `scrollWidth` (65px
 * for "Scheduled"); with the style both match.
 *
 * ⛔ The mutation proof is structural (jsdom does not compute layout): it checks that
 * EXACTLY the inline style that cures the defect (`min-width: fit-content`) is
 * applied EXACTLY on the state badge.
 *
 * ✎ 2026-09-19. The assertion has NOT changed — what changed is WHO fulfils it. The style
 * was a `miw="fit-content"` prop on this page's `Badge`; now the state is drawn by
 * `StatusBadge`, and minimum width became its unconditional property (the
 * same defect had to be caught separately for `SnapshotsPage` too, i.e. the next
 * table would have forgotten this prop a third time). That the set holds it for ALL kinds and
 * in both fill variants is proved by `shared/ui/__tests__/StatusBadge.test.tsx`;
 * this file remains the proof that it reaches the live page.
 *
 * ⚠ The locator was moved from `findByText('Scheduled')` to `data-status-state`:
 * the badge label now comes from the catalog (`status.period.Scheduled` — in
 * the seed it is "Not open yet"), and is not a server code. A search by code would look for text
 * that is no longer on the screen.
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
      state: 'Scheduled',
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

describe('PeriodsPage: бейдж стану не стискається нижче власного тексту (lane8)', () => {
  it(
    'бейдж «Scheduled» має min-width: fit-content',
    async () => {
      mockFetch();
      show();

      // ⚠ The period row in the table, not the badge itself: we wait for the painted
      // list, and only then take the badge root by state.
      await screen.findByText((_, el) => el?.getAttribute('data-period-key') === '202601', {}, { timeout: SlowEnvTimeout });

      const badgeRoot = document.querySelector<HTMLElement>('[data-status-state="Scheduled"]');

      expect(badgeRoot).not.toBeNull();
      expect(badgeRoot?.classList.contains('mantine-Badge-root')).toBe(true);
      // ⛔ Mutation proof: without this style the table (100% of the container width)
      // squeezes the badge to an unreadable "S…" instead of switching ScrollArea
      // to horizontal scrolling.
      expect(badgeRoot?.style.minWidth).toBe('fit-content');
    },
    SlowEnvTimeout,
  );
});
