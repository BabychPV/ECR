import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { openPeriodDetails } from './periodDetailsOpen';
import { StructureChangesPanel } from '@/features/audit/StructureChangesPanel';
import { formatDateTime } from '@/shared/format';
import { formatDateTime24 } from '@/shared/format/datetime';
import { testTheme } from '@/test/render';

/**
 * `UI-07`: moments on admin screens are readable, and the exact ones are in the markup.
 *
 * ⛔ Why this suite is separate from `shared/ui/__tests__/Timestamp.test.tsx`. That one
 * proves the behavior of the COMPONENT and would stay green if no page
 * called it. The `shared/format` module lived in exactly that state all along:
 * written, tested, and **no product consumer** - seventeen
 * places printed raw ISO straight into a table. So a different assertion is checked here:
 * a specific screen shows the moment through the suite.
 *
 * ⚠ Both halves are mandatory, and each alone is empty:
 *   • mere equality with `formatDateTime(...)` would stay green on a
 *     component that formats nothing (if `formatDateTime` returned its input);
 *   • mere «text is not equal to the input» would stay green on anything
 *     that corrupted the value.
 *
 * ⚠ The expected text is taken from `shared/format`, NOT written as a literal:
 * a literal would be a check of the ICU version in Node and would go red from an environment
 * update without anything having broken.
 */

const Session = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

/** Stub: one response by address substring, the rest - `null`. */
function respond(routes: readonly (readonly [string, unknown])[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(Session), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      for (const [needle, body] of routes) {
        if (url.includes(needle)) {
          return new Response(JSON.stringify(body), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(node: React.ReactElement, url: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[url]}>
        <QueryClientProvider client={client}>{node}</QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** A `<time>` node with exactly this `dateTime`. */
function timeNode(iso: string): HTMLElement | null {
  return document.querySelector(`time[datetime="${iso}"]`);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('AuditPage: момент правки', () => {
  const ChangedAt = '2026-01-05T10:00:00Z';

  it(
    'читабельний на екрані, точний у розмітці',
    async () => {
      respond([
        [
          '/api/v1/audit/cells',
          {
            items: [
              {
                changedAt: ChangedAt,
                changedByUserId: 41,
                columnDefId: 11,
                documentId: 7,
                isLateEdit: false,
                newValue: '2',
                oldValue: '1',
                origin: 'Import',
                periodKey: 202601,
                rowKey: 'R1',
              },
            ],
            nextCursor: null,
            totalCount: null,
          },
        ],
      ]);
      show(<AuditPage />, '/admin/audit');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      const node = timeNode(ChangedAt);

      /*
       * ⛔ This is exactly where the argument «the log is evidence, so raw ISO» is dropped:
       * the exact value has not gone anywhere - it is in `dateTime`. Only
       * what the eye sees has changed.
       */
      expect(node, 'момент не пройшов через набір').not.toBeNull();
      // ✎ P-1124-4: audit logs - 24-hour format in the reader's time zone (`formatDateTime24`).
      expect(node?.textContent).toBe(formatDateTime24(ChangedAt));
      expect(node?.textContent).not.toBe(ChangedAt);
      expect(node?.textContent).not.toMatch(/T\d{2}:\d{2}/);
    },
    SlowEnvTimeout,
  );
});

describe('Журнал структурних змін: момент правки', () => {
  const ChangedAt = '2026-02-11T07:05:00Z';

  it(
    'останнє з сімнадцяти місць — теж через набір',
    async () => {
      /*
       * ⚠ The panel is rendered DIRECTLY, not via `AuditPage`: on the page it is
       * hidden behind the «Structure changes» switch, and clicking it would add
       * to the test a step that has nothing to do with the subject - the moment format.
       */
      respond([
        [
          '/api/v1/audit/structure',
          {
            items: [
              {
                changedAt: ChangedAt,
                changedByUserId: 5,
                entityType: 'TableDef',
                entityId: 42,
                operation: 'Update',
                changeReason: 'правка опису',
              },
            ],
            nextCursor: null,
            totalCount: null,
          },
        ],
      ]);
      show(<StructureChangesPanel from="2026-02-01" to="2026-02-28" />, '/admin/audit');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      const node = timeNode(ChangedAt);

      expect(node, 'момент структурної зміни не пройшов через набір').not.toBeNull();
      expect(node?.textContent).toBe(formatDateTime24(ChangedAt));
      expect(node?.textContent).not.toBe(ChangedAt);
    },
    SlowEnvTimeout,
  );
});

describe('PeriodsPage: межі періоду і крайні строки', () => {
  const StartsAt = '2026-01-01';
  const GraceEndsAt = '2026-02-15T18:00:00Z';

  const project = {
    id: 7,
    code: 'P7',
    nameL10n: { values: { en: 'Проєкт' } },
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
    policy: {
      id: 1,
      code: 'ECR-Standard',
      openOffsetDays: 0,
      graceOffsetDays: 15,
      hardCloseOffsetDays: 45,
      yearGraceOffsetDays: 45,
    },
    periods: [
      {
        id: 1,
        periodKey: 202601,
        sequence: 1,
        startsAt: StartsAt,
        endsAt: '2026-02-01',
        state: 'Open',
        graceEndsAt: GraceEndsAt,
        reopenedUntil: null,
        isCurrent: true,
      },
    ],
  };

  /*
   * ✎ Period clarity (human 07.11, item a): a month row has ONE date - «Locks on» (the lock moment). The month is named
   * by a label (without a date), and the Range and Grace until columns are gone. The test intent stays: the DEADLINE - with
   * the hour and in the site time zone; dates without an hour (period boundaries) are no longer on the row at all.
   */
  it(
    'Locks on — крайній строк із годиною в поясі майданчика; меж періоду й пільгового строку в рядку немає',
    async () => {
      const LocksAt = '2026-03-16T22:00:00Z';
      respond([
        ['/periods', { ...calendar, periods: [{ ...calendar.periods[0], endsAt: LocksAt }] }],
        ['/api/v1/projects', { items: [project], nextCursor: null, totalCount: 1 }],
      ]);
      openPeriodDetails();
      show(<PeriodsPage projectId={7} />, '/admin/periods?projectId=7');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(timeNode(LocksAt), '«Locks on» не намальовано елементом <time>').not.toBeNull(), {
        timeout: SlowEnvTimeout,
      });

      // ⛔ The mutation «bring back the Range/Grace until columns» gives here the <time> of the start and of the grace deadline.
      expect(timeNode(StartsAt)).toBeNull();
      expect(timeNode(GraceEndsAt)).toBeNull();

      const grace = timeNode(LocksAt);
      /*
       * ⚠ `timeZone` is REQUIRED here and must match what is passed by
       * `SiteTime`/`siteMomentText` in `PeriodsPage.tsx` (`calendar.timeZoneId`,
       * not the runner's system zone): without it `formatDateTime` silently takes
       * the runtime environment's `Intl.DateTimeFormat().resolvedOptions().timeZone`,
       * and the assertion coincidentally matches only where the system
       * zone equals the site zone (i.e. NOT on a CI runner with UTC).
       */
      expect(grace?.textContent).toBe(
        formatDateTime(LocksAt, { dateStyle: 'medium', timeStyle: 'short', timeZone: calendar.timeZoneId }),
      );
      expect(grace?.textContent).toMatch(/\d{1,2}:\d{2}/);
    },
    SlowEnvTimeout,
  );
});
