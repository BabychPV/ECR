import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * Period reopen deadline: a promise the server did not keep.
 *
 * ⛔ The "Reopen period" button sent a hard-coded `until: null` with the comment
 * "Indefinitely". The server NEVER does that: with an empty `until`
 * `ReopenPeriodHandler` takes `EndOfSiteDay` (`D-68`), i.e. the period closes
 * by itself at midnight in the site's time zone. A person clicked "reopen", thought they
 * had opened it forever, and learned about the boundary the next morning.
 *
 * ⚠ The request BODY is checked, not the fact of the call: the defect was exactly in the body, and
 * a test for "the request went out" would stay green on broken code.
 *
 * ⚠ The catalog is not loaded in the run, so `t()` returns `⟦key⟧`. In the regexes
 * there is a closing bracket — without it `⟦periods.reopenUntil` matches both
 * `⟦periods.reopenUntilHint⟧`.
 */

/**
 * The site's time zone is `Asia/Aqtau` (+05:00, no daylight saving).
 *
 * ⛔ Not `Europe/Kyiv` and not the time zone of the machine running the test: the expected moment below
 * is computed BY HAND from this offset, and a zone with a transition would make this number
 * depend on the time of year.
 */
const SiteZone = 'Asia/Aqtau';

/** The date typed by the user: in the future, so nothing blocks the action itself. */
const FutureDay = '2030-06-15';

/**
 * What should go in the body for `FutureDay`.
 *
 * ⚠ The number was computed by hand, not by our own transformation: the end of the site's day for
 * 15 June is midnight of 16 June at `+05:00`, i.e. `2030-06-15T19:00:00Z`.
 * An expectation built with the same code it verifies proves nothing.
 */
const FutureDeadline = '2030-06-15T19:00:00.000Z';

/** A date that has already passed: the year 2020 will not come a second time with any offset. */
const PastDay = '2020-01-01';

const project = {
  id: 7,
  code: 'PRJ-7',
  status: 'Active' as const,
  periodKind: 'Monthly' as const,
  periodCount: 1,
  currentPeriodId: null,
  timeZoneId: SiteZone,
};

const calendar = {
  projectId: 7,
  periodKind: 'Monthly' as const,
  currentPeriodMode: 'Auto' as const,
  timeZoneId: SiteZone,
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
      id: 42,
      periodKey: 202601,
      sequence: 1,
      startsAt: '2026-01-01',
      endsAt: '2026-02-01',
      state: 'Closed',
      graceEndsAt: null,

      // ⚠ `null` on purpose: otherwise the table row draws the badge with the same key
      // (`periods.reopenedUntil`) that the dialog uses to name the reason for refusal, and
      // the assertion about the visible reason would become ambiguous.
      reopenedUntil: null,
      isCurrent: false,
    },
  ],
};

/** Reopen request bodies — exactly what this file exists for. */
function respond(
  grants: Record<string, string> = { 'Project:7': 'Manage' },
): { bodies: Record<string, unknown>[] } {
  const state = { bodies: [] as Record<string, unknown>[] };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants,
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Period.Reopen'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/reopen')) {
        state.bodies.push(JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>);

        return new Response(JSON.stringify(null), { status: 200 });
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

  return state;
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

const Ceiling = 10_000;
const TestTimeout = 30_000;

type Session = {
  user: ReturnType<typeof userEvent.setup>;
  dialog: HTMLElement;
  until: HTMLElement;
  confirm: HTMLButtonElement;
};

/**
 * Opens the reopen dialog and fills in the required reason.
 *
 * ⚠ The deadline field is awaited via `find*`: it ships as a separate chunk
 * (`lazy(() => import('@mantine/dates'))`), i.e. in the dialog's first frame it
 * is not there yet.
 */
async function openReopen(): Promise<Session> {
  const user = userEvent.setup();
  show();

  const open = await screen.findByRole(
    'button',
    { name: /⟦periods\.reopen⟧/ },
    { timeout: Ceiling },
  );
  await user.click(open);

  const dialog = await screen.findByRole('dialog', {}, { timeout: Ceiling });

  await user.type(
    within(dialog).getByLabelText(/⟦workflow\.reason⟧/),
    'Уточнення даних за січень',
  );

  const until = await within(dialog).findByLabelText(
    /⟦periods\.reopenUntil⟧/,
    {},
    { timeout: Ceiling },
  );

  const buttons = within(dialog).getAllByRole('button', { name: /⟦periods\.reopen⟧/ });
  const confirm = buttons[buttons.length - 1] as HTMLButtonElement;

  return { user, dialog, until, confirm };
}

/**
 * ⛔ Warm-up of the date field chunk. A cold `import('@mantine/dates')` takes 200–280 ms
 * idle and 440–560 ms under load (measured 2026-09-21), and the first
 * test of the file paid for it inside its own timeout. The field is still
 * mounted via the page's `lazy()` — the module is warmed up, not bypassed.
 */
beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PeriodsPage: строк перевідкриття періоду', () => {
  it(
    'Live-прохід 08.11 (P3): заголовок діалогу називає місяць, а не безособове «Reopen period»',
    async () => {
      respond();
      const { dialog } = await openReopen();

      // ⛔ Without the fix the heading is `⟦periods.reopen⟧`, without the month.
      const heading = within(dialog).getByRole('heading');
      expect(heading.textContent).toMatch(/^⟦periods\.reopenTitle \(period=.+ \d{4}\)⟧$/);
    },
    TestTimeout,
  );

  it(
    'А: порожнє поле — у тілі `until: null`, і межу названо на екрані',
    async () => {
      const state = respond();
      const { user, dialog, confirm } = await openReopen();

      // ⛔ The label under the field says what the server will ACTUALLY do with an empty
      // `until`. The word "indefinitely" is not on the screen and cannot be.
      expect(within(dialog).getByText(/⟦periods\.reopenUntilHint⟧/)).toBeDefined();

      await user.click(confirm);

      await waitFor(() => expect(state.bodies).toHaveLength(1), { timeout: Ceiling });

      // ⛔ Exactly the BODY. `null` here is a value, not a default that goes unmentioned.
      expect(state.bodies[0]).toHaveProperty('until', null);
      expect(state.bodies[0]).toHaveProperty('reason', 'Уточнення даних за січень');
    },
    TestTimeout,
  );

  it(
    'Б: обрана дата — у тілі кінець ТІЄЇ доби в поясі майданчика',
    async () => {
      const state = respond();
      const { user, until, confirm } = await openReopen();

      await user.type(until, FutureDay);
      await user.tab();

      await waitFor(() => expect(confirm.disabled).toBe(false), { timeout: Ceiling });
      await user.click(confirm);

      await waitFor(() => expect(state.bodies).toHaveLength(1), { timeout: Ceiling });

      /*
       * ⛔ The main assertion of the file. A hard-coded `until: null` in the code makes it
       * red; `getDate()` instead of `getDate() + 1` in the transformation does too
       * (it would give `2030-06-14T19:00:00.000Z`, i.e. a window shorter by a day);
       * midnight in the VIEWER's time zone instead of the site's time zone does too, because the run is not
       * obliged to be on `+05:00`.
       */
      expect(state.bodies[0]).toHaveProperty('until', FutureDeadline);
    },
    TestTimeout,
  );

  it(
    'В: дата в минулому — зберегти не можна, і причину видно',
    async () => {
      const state = respond();
      const { user, dialog, until, confirm } = await openReopen();

      await user.type(until, PastDay);
      await user.tab();

      // ⛔ The button is disabled. The server does not reject such a deadline — it would accept it and
      // close the period on the next `PeriodStateJob` run, i.e. silently.
      await waitFor(() => expect(confirm.disabled).toBe(true), { timeout: Ceiling });

      /*
       * ⛔ The reason is VISIBLE, and it is a dedicated catalog string, not a state label:
       * `periods.reopenedUntil` ("open until …") would read as "the period is already
       * open until", although it has not been opened yet — a description of the consequence instead of
       * the reason for refusal. Remove `error={…}` — and this line fails.
       */
      expect(within(dialog).getByText('⟦periods.reopenUntilPast⟧')).toBeDefined();

      await user.click(confirm);

      expect(state.bodies).toHaveLength(0);
    },
    TestTimeout,
  );

  it(
    'Г (дзеркало): коректна дата — зберегти МОЖНА',
    async () => {
      respond();
      const { user, dialog, until, confirm } = await openReopen();

      /*
       * ⚠ Without this case "fixing" it could be a permanently disabled
       * button: a prohibition that does not turn back on is not a safeguard.
       */
      await user.type(until, FutureDay);
      await user.tab();

      await waitFor(() => expect(confirm.disabled).toBe(false), { timeout: Ceiling });

      expect(within(dialog).queryByText('⟦periods.reopenUntilPast⟧')).toBeNull();
    },
    TestTimeout,
  );

  it(
    'Д: право Period.Reopen без гранта Manage на проєкт — кнопки немає',
    async () => {
      // ⛔ The server refuses with 403 without the Manage grant (`ReopenPeriodHandler`).
      // The Write grant is deliberate: the boundary is exactly Manage, not "any grant at all".
      respond({ 'Project:7': 'Write' });
      show();

      // The closed period row is already drawn — otherwise "no button"
      // would mean only "the page has not loaded yet".
      await screen.findByText((_, el) => el?.getAttribute('data-period-key') === '202601', {}, { timeout: Ceiling });

      expect(screen.queryByRole('button', { name: /⟦periods\.reopen⟧/ })).toBeNull();
    },
    TestTimeout,
  );
});
