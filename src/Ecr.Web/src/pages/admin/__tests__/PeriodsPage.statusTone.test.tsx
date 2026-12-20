import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { statusTable } from '@/shared/ui/StatusBadge';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * The period state is colored by the set, not by the page itself.
 *
 * ⛔ There was a custom `stateColor(state)` with `default: 'blue'`, and this
 * `default` caught `Scheduled` — a state that EXISTS in the domain list
 * (`PeriodState`). So "not open yet, nothing to do" was drawn in the same
 * color as a state the page knows nothing about: on the screen these two
 * cases were indistinguishable. In the set `Scheduled` is `muted` ("the state exists, but
 * there is nothing to do in it"), an unknown one is `warning` ("look into it").
 *
 * ⚠ `Grace` stays a separate tone, and this is the same decision that was in
 * the helper: an edit in the grace period is marked as late (`D-70`) and
 * looks different in the audit, so it cannot be reduced to "open".
 *
 * ⚠ The tone is read from the markup (`data-status-tone`), not from the CSS color.
 * The contrast of the tones themselves is guarded by `shared/ui/__tests__/statusBadgeContrast.test.ts`.
 */
const project = {
  id: 7,
  code: 'PRJ-7',
  status: 'Active' as const,
  periodKind: 'Monthly' as const,
  periodCount: 5,
  currentPeriodId: null,
  timeZoneId: 'Europe/Kyiv',
};

function periodWith(state: string, n: number) {
  return {
    id: n,
    periodKey: 202600 + n,
    sequence: n,
    startsAt: '2026-01-01',
    // ✎ lane A (effective state): the boundary is in the future — otherwise Open/Grace after a past boundary are shown as Closed.
    endsAt: '2099-02-01',
    state,
    graceEndsAt: null,
    reopenedUntil: null,
    isCurrent: false,
  };
}

/*
 * ⚠ ALL four `PeriodState` states at once, plus a fifth — an unknown one. A test on
 * a single `Open` would stay green even when all states became identical:
 * the proof is exactly the distinction.
 */
const states = ['Scheduled', 'Open', 'Grace', 'Closed', 'Frozen'];

const calendar = {
  projectId: 7,
  periodKind: 'Monthly' as const,
  currentPeriodMode: 'Auto' as const,
  timeZoneId: 'Europe/Kyiv',
  policy: {
    id: 1,
    code: 'ECR-Standard',
    openOffsetDays: 0,
    graceOffsetDays: 15,
    hardCloseOffsetDays: 45,
    yearGraceOffsetDays: 45,
  },
  periods: states.map((state, index) => periodWith(state, index + 1)),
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

function badgeOf(state: string): Element | null {
  return document.querySelector(`[data-status-state="${state}"]`);
}

function toneOf(state: string): string | null {
  return badgeOf(state)?.getAttribute('data-status-tone') ?? null;
}

/** ⚠ The same boundary as in the rest of this page's tests: it is heavy in jsdom. */
const SlowEnvTimeout = 400_000;

async function ready(): Promise<void> {
  await screen.findByText((_, el) => el?.getAttribute('data-period-key') === '202605', {}, { timeout: SlowEnvTimeout });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

// ✎ Projects (08.11): there is no project picker on the Periods tab anymore — the status in the /projects list is drawn by
// StatusBadge (catalog key), see pages/projects/__tests__/ProjectsPage.test.tsx.

describe('PeriodsPage: тон стану періоду приходить із набору', () => {
  it(
    'чотири стани домену — і вони РІЗНІ, а не один колір на всіх',
    async () => {
      mockFetch();
      show();
      await ready();

      // ⛔ Mutation proof (RED, if `stateColor` is brought back): the local
      // helper leaves neither `data-status-tone` nor
      // `data-status-state` in the markup, so each line below becomes `expected null to be …`.
      expect(toneOf('Grace')).toBe('warning');
      expect(toneOf('Scheduled')).toBe('muted');
      expect(toneOf('Open')).toBe('neutral');
      expect(toneOf('Closed')).toBe('neutral');
    },
    SlowEnvTimeout,
  );

  it(
    '«ще не відкрито» відрізняється від стану, якого набір не знає',
    async () => {
      /*
       * ⛔ The main assertion of this file. `Scheduled` is a full member of
       * `PeriodState`, and the old `default: 'blue'` merged it with an unknown state
       * into one color.
       */
      expect(statusTable.period['Frozen'], 'фікстура має бути СПРАВДІ невідомим станом').toBeUndefined();
      expect(statusTable.period['Scheduled'], '`Scheduled` — відомий стан домену').toBeDefined();

      mockFetch();
      show();
      await ready();

      expect(toneOf('Frozen')).toBe('warning');
      expect(toneOf('Scheduled')).not.toBe(toneOf('Frozen'));

      expect(badgeOf('Frozen')?.getAttribute('data-status-known')).toBe('false');
      expect(badgeOf('Scheduled')?.getAttribute('data-status-known')).toBe('true');
    },
    SlowEnvTimeout,
  );

  it(
    'підпис бере рядок каталогу, а не друкує код сервера',
    async () => {
      mockFetch();
      show();
      await ready();

      /*
       * ⚠ This file does not load the catalog, so `t()` returns the marked key
       * (`D-138`) — and the key is the proof that the label went through `t()`, and not
       * through `{period.state}`. In the seed `status.period.Scheduled` is
       * "Not open yet", not "Scheduled": the label on the screen changes, and this is
       * deliberate (a server code is not UI text).
       */
      expect(badgeOf('Scheduled')?.textContent).toBe('⟦status.period.Scheduled⟧');
      expect(badgeOf('Scheduled')?.textContent).not.toBe('Scheduled');
    },
    SlowEnvTimeout,
  );
});
