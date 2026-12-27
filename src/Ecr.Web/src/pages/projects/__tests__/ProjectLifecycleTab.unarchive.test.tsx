import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectLifecycleTab } from '@/pages/projects/ProjectLifecycleTab';
import { addDays } from '@/features/projects/policyPreviewDates';
import { siteToday, unarchiveStateKey } from '@/features/projects/archive/unarchiveApi';
import { testTheme } from '@/test/render';

/**
 * ✎ project-window (етап 7, порція 2, P8b, §10.5): «Повернути з архіву» на вкладці Lifecycle — рядок лише з
 * `Project.Unarchive` і лише для заархівованого проєкту; позначка «заплановано на ніч» зі стану сервера (бачить і
 * керівник без права); діалог — наслідки (#1), обов'язкова причина, останній день вікна ≥ сьогодні + 7 (П9), запит —
 * зміщенням від кінця року; відмова сервера — у діалозі.
 *
 * ⛔ Мутації (локально): рядок без перевірки `Project.Unarchive` — червоний «права»; `windowEndProblem` без межі «+7» —
 * червоний «закоротке вікно»; позначка без `pending` (завжди прихована) — червоний «позначка».
 * ✎ archive-tails: «Скасувати повернення» біля позначки — лише з `Project.Unarchive`, з підтвердженням, `DELETE`;
 * мутація: кнопка без перевірки `unarchives` — червоний «керівник без права».
 * ✎ restore-retry: запит після технічного збою (`attempts > 0`) — позначка «повторна спроба N з 3»; мутація: позначка без
 * перевірки `attempts` — червоний «позначка повторної спроби».
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;
const Zone = 'Asia/Aqtau';

interface Options {
  readonly status?: 'Active' | 'Archived';
  readonly permissions?: readonly string[];
  readonly pending?: boolean;
  readonly refuse?: boolean;
  readonly attempts?: number;
  /** H14: the press starts a job (or the job is already there), and these are the answers about it, one for each reading; the last one stays. */
  readonly returns?: readonly (Record<string, unknown> | null)[];
  readonly startsJob?: boolean;
  /** What the state says once somebody has asked to stop the return. */
  readonly afterStop?: Record<string, unknown>;
}

interface Sent {
  readonly url: string;
  readonly body: unknown;
}

function respond(options: Options = {}): { sent: Sent[]; stateReads: number; cancels: number; stops: string[] } {
  const state = { sent: [] as Sent[], stateReads: 0, cancels: 0, stops: [] as string[] };
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown, code = 200): Response =>
        new Response(JSON.stringify(body), {
          status: code,
          headers: { 'Content-Type': code >= 400 ? 'application/problem+json' : 'application/json' },
        });

      if (init?.method === 'POST' && url.includes('/api/v1/jobs/')) {
        state.stops.push(url);
        return json({ jobId: 'job-1' }, 202);
      }
      if (url.endsWith('/unarchive')) {
        if (init?.method === 'DELETE') {
          state.cancels += 1;
          return new Response(null, { status: 204 });
        }
        if (init?.method === 'POST') {
          state.sent.push({ url, body: JSON.parse(String(init.body)) as unknown });
          if (options.refuse === true) {
            return json(
              { status: 409, errorCode: 'ECR-PRD-0409', messageKey: 'err.ECR-PRD-0409.unarchivePending', projectCode: 'LANDUI2025', title: 'Conflict' },
              409,
            );
          }
          if (options.startsJob === true) {
            return json({ projectId: 7, state: 'Returning', year: 2025, restoreRequestId: null, window: {}, jobId: 'job-1' }, 202);
          }
          return json({ projectId: 7, state: 'PendingRestore', year: 2025, restoreRequestId: '5', window: {} });
        }
        state.stateReads += 1;
        return json({
          projectId: 7,
          pending:
            options.pending === true && state.cancels === 0
              ? { requestId: '5', year: 2025, windowOffsetDays: 60, requestedAtUtc: '2027-03-01T08:00:00Z', attempts: options.attempts ?? 0 }
              : null,
          return:
            state.stops.length > 0 && options.afterStop !== undefined
              ? options.afterStop
              : (options.returns?.[Math.min(state.stateReads, options.returns.length) - 1] ?? null),
        });
      }
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: { 'Project:7': 'Manage' },
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: options.permissions ?? ['Project.Manage', 'Project.Unarchive'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'admin',
        });
      }
      if (url.includes('/documents/summary')) {
        return json({ draft: 3, partlySubmitted: 0, submitted: 0, approved: 0, rejected: 0, withIssues: 0, noApproval: 0 });
      }
      if (url.includes('/rollover')) {
        return json({
          projectId: 7, predecessor: null, successor: null, status: null, targetYear: 2027, createdAutomatically: false,
          createdAt: null, activatedAt: null, message: null, rolloverEnabled: null, rolloverLeadDays: null, eligible: false,
          suggestedCode: null, canCreate: false, effectiveRolloverEnabled: true, effectiveRolloverLeadDays: 60, activationWarnings: [],
        });
      }
      if (url.includes('/archive-readiness')) return json(null, 404);
      if (url.includes('/periods')) {
        return json({
          projectId: 7,
          periodKind: 'Monthly',
          currentPeriodMode: 'Auto',
          timeZoneId: Zone,
          policy: { id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
          periods: [
            {
              id: 12, periodKey: 202512, year: 2025, sequence: 12, state: 'Closed', startsAt: '2025-12-01T00:00:00+05:00',
              endsAt: '2026-01-01T00:00:00+05:00', graceEndsAt: '2026-01-15T00:00:00+05:00', reopenedUntil: null, isCurrent: false,
            },
          ],
        });
      }
      if (url.includes('/api/v1/projects')) {
        return json({
          items: [
            {
              id: 7, code: 'LANDUI2025', status: options.status ?? 'Archived', periodKind: 'Monthly', periodCount: 12,
              currentPeriodId: null, timeZoneId: Zone,
              // Рік 2025, зміщення 45: останній день вікна 14.02.2026 (опівніч 15.02 у +05). ⚠ Рік давно скінчився — межа «сьогодні + 7»,
              // а не кінець року (інакше в грудні 2026 найраніший день — 31.12).
              effectiveWindowOffsetDays: 45, windowOffsetSource: 'System', windowEndsAtUtc: '2026-02-14T19:00:00Z',
            },
          ],
          nextCursor: null,
          totalCount: 1,
        });
      }
      return json(null);
    }),
  );
  return state;
}

function show(client: QueryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/projects/7/lifecycle']}>
        <QueryClientProvider client={client}>
          <ProjectLifecycleTab projectId={7} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const Action = '⟦projects.unarchive.action⟧';
const reason = (id: string): string | null => document.querySelector(`[data-lifecycle-reason="${id}"]`)?.textContent ?? null;

async function openDialog(): Promise<HTMLElement> {
  const button = await screen.findByRole('button', { name: Action });
  await waitFor(() => expect(button.hasAttribute('disabled')).toBe(false));
  fireEvent.click(button);
  return screen.findByRole('dialog', { name: '⟦projects.unarchive.title (code=LANDUI2025)⟧' });
}

const confirmOf = (dialog: HTMLElement): HTMLButtonElement =>
  within(dialog).getByRole('button', { name: '⟦projects.unarchive.confirm⟧' }) as HTMLButtonElement;

function setDate(dialog: HTMLElement, value: string): void {
  const input = within(dialog).getByLabelText('⟦projects.unarchive.windowEnd⟧');
  fireEvent.focus(input);
  fireEvent.change(input, { target: { value } });
  fireEvent.blur(input);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ProjectLifecycleTab: повернення з архіву (P8b)', () => {
  it(
    'права: без Project.Unarchive рядка немає; заархівований проєкт із правом — рядок з описом',
    async () => {
      respond({ permissions: ['Project.Manage'] });
      show();
      await screen.findByRole('button', { name: '⟦projects.lifecycle.archive⟧' });
      await new Promise((resolve) => setTimeout(resolve, 50));
      expect(screen.queryByRole('button', { name: Action })).toBeNull();
    },
    Slow,
  );

  it(
    'активний проєкт — рядка немає й стан не читається навіть із правом',
    async () => {
      const state = respond({ status: 'Active' });
      show();
      await screen.findByRole('button', { name: '⟦projects.lifecycle.archive⟧' });
      await new Promise((resolve) => setTimeout(resolve, 50));
      expect(screen.queryByRole('button', { name: Action })).toBeNull();
      expect(state.stateReads).toBe(0);
    },
    Slow,
  );

  it(
    'позначка: повернення вже заплановано — видно позначку, кнопка вимкнена з причиною; керівник без права бачить позначку',
    async () => {
      respond({ pending: true });
      show();
      const button = await screen.findByRole('button', { name: Action });
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending]')).not.toBeNull());
      expect(document.querySelector('[data-unarchive-pending]')?.textContent).toContain('⟦projects.unarchive.pending⟧');
      expect(document.querySelector('[data-unarchive-pending]')?.textContent).toContain('⟦projects.unarchive.pendingHint (year=2025)⟧');
      expect(button.hasAttribute('disabled')).toBe(true);
      expect(reason('unarchive')).toBe('⟦projects.unarchive.pendingReason⟧');
    },
    Slow,
  );

  it(
    'позначка повторної спроби: після збою (attempts=1) — «повторна спроба 2 з 3», скасувати можна, як і звичайне повернення',
    async () => {
      respond({ pending: true, attempts: 1 });
      show();
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending="2025"]')).not.toBeNull());
      const badge = document.querySelector('[data-unarchive-pending="2025"]') as HTMLElement;
      expect(badge.textContent).toContain('⟦projects.unarchiveRetry.pending (attempt=2, max=3)⟧');
      expect(badge.textContent).not.toContain('⟦projects.unarchive.pending⟧');
      expect(badge.textContent).toContain('⟦projects.unarchive.pendingHint (year=2025)⟧');
      expect(within(badge).getByRole('button', { name: '⟦projects.unarchiveCancel.action⟧' })).toBeTruthy();
    },
    Slow,
  );

  it(
    'позначка для керівника без Project.Unarchive (рядка дії немає)',
    async () => {
      respond({ pending: true, permissions: ['Project.Manage'] });
      show();
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending="2025"]')).not.toBeNull());
      expect(screen.queryByRole('button', { name: Action })).toBeNull();
    },
    Slow,
  );

  it(
    'діалог: наслідки, причина обов\'язкова, закоротке вікно вимикає кнопку; запит — зміщенням від кінця року',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();
      const dialog = await openDialog();

      expect(dialog.querySelector('[data-unarchive-consequence]')?.textContent).toBe('⟦projects.unarchive.consequence (year=2025)⟧');
      const today = siteToday(Zone) ?? '';
      const suggested = addDays(today, 30);
      const input = within(dialog).getByLabelText('⟦projects.unarchive.windowEnd⟧') as HTMLInputElement;
      expect(input.value).toBe(suggested);
      // Без причини — вимкнена.
      expect(confirmOf(dialog).disabled).toBe(true);

      await user.type(within(dialog).getByRole('textbox', { name: /projects\.unarchive\.reason⟧/ }), 'Звірка');
      await waitFor(() => expect(confirmOf(dialog).disabled).toBe(false));

      // Сьогодні + 6 — закоротко (П9: ≥ сьогодні + 7).
      setDate(dialog, addDays(today, 6));
      await waitFor(() => expect(dialog.querySelector('[data-unarchive-window-problem="tooEarly"]')).not.toBeNull());
      expect(confirmOf(dialog).disabled).toBe(true);

      // Рівно сьогодні + 7 — можна.
      const lastDay = addDays(today, 7);
      setDate(dialog, lastDay);
      await waitFor(() => expect(confirmOf(dialog).disabled).toBe(false));
      expect(dialog.querySelector('[data-unarchive-window-problem]')).toBeNull();
      fireEvent.click(confirmOf(dialog));

      await waitFor(() => expect(state.sent.length).toBe(1));
      const offset = Math.round((Date.parse(lastDay) - Date.parse('2025-12-31')) / 86_400_000);
      expect(state.sent[0]).toEqual({ url: '/api/v1/projects/7/unarchive', body: { reason: 'Звірка', windowOffsetDays: offset } });
      await waitFor(() => expect(screen.queryByRole('dialog', { name: '⟦projects.unarchive.title (code=LANDUI2025)⟧' })).toBeNull());
    },
    Slow,
  );

  it(
    'відмова сервера (повернення вже поставлено) лишається в діалозі',
    async () => {
      const state = respond({ refuse: true });
      const user = userEvent.setup();
      show();
      const dialog = await openDialog();
      await user.type(within(dialog).getByRole('textbox', { name: /projects\.unarchive\.reason⟧/ }), 'Ще раз');
      await waitFor(() => expect(confirmOf(dialog).disabled).toBe(false));
      fireEvent.click(confirmOf(dialog));

      await waitFor(() => expect(state.sent.length).toBe(1));
      await waitFor(() =>
        expect(within(dialog).getAllByRole('alert').some((alert) => alert.textContent?.includes('ECR-PRD-0409'))).toBe(true),
      );
      expect(screen.getByRole('dialog', { name: '⟦projects.unarchive.title (code=LANDUI2025)⟧' })).toBe(dialog);
    },
    Slow,
  );

  it(
    'скасування: кнопка біля позначки, підтвердження, DELETE — позначка зникає',
    async () => {
      const state = respond({ pending: true });
      show();
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending="2025"]')).not.toBeNull());
      const cancel = within(document.querySelector('[data-unarchive-pending="2025"]') as HTMLElement).getByRole('button', {
        name: '⟦projects.unarchiveCancel.action⟧',
      });
      fireEvent.click(cancel);

      const confirm = await screen.findByRole('dialog', { name: '⟦projects.unarchiveCancel.title (code=LANDUI2025)⟧' });
      expect(confirm.textContent).toContain('⟦projects.unarchiveCancel.text⟧');
      expect(state.cancels).toBe(0);
      fireEvent.click(within(confirm).getByRole('button', { name: '⟦projects.unarchiveCancel.action⟧' }));

      await waitFor(() => expect(state.cancels).toBe(1));
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending]')).toBeNull());
    },
    Slow,
  );

  const job = (state: string, more: Record<string, unknown> = {}): Record<string, unknown> => ({
    jobId: 'job-1', state, percent: 0, message: null, error: null, updatedAtUtc: '2027-03-01T08:00:00Z', mayStop: false, ...more,
  });
  const panel = (): HTMLElement | null => document.querySelector('[data-unarchive-return]');

  // Mutations: show the return only to those who may start it; leave the button on while it runs.
  it(
    'a return that runs is shown with its progress after a reload, also to a manager who cannot start one',
    async () => {
      respond({ permissions: ['Project.Manage'], returns: [job('Running', { percent: 42, message: 'part 5 of 12' })] });
      show();
      await waitFor(() => expect(panel()?.getAttribute('data-unarchive-return')).toBe('Running'));
      expect(panel()?.textContent).toContain('part 5 of 12');
      expect(panel()?.textContent).toContain('⟦projects.unarchiveReturn.runningHint⟧');
      expect(within(panel() as HTMLElement).getByRole('progressbar').getAttribute('aria-valuenow')).toBe('42');
      expect(screen.queryByRole('button', { name: Action })).toBeNull();
    },
    Slow,
  );

  it(
    'while a return runs the button is off and says why',
    async () => {
      respond({ returns: [job('Queued')] });
      show();
      await waitFor(() => expect(panel()).not.toBeNull());
      expect((await screen.findByRole('button', { name: Action })).hasAttribute('disabled')).toBe(true);
      expect(reason('unarchive')).toBe('⟦projects.unarchiveReturn.runningReason⟧');
    },
    Slow,
  );

  // Mutations: ask for the state only once; take a failed return for one that runs.
  it(
    'the page follows the return to its end: a failure is told with its reason, and the button is on again',
    async () => {
      respond({ returns: [job('Running', { percent: 10 }), job('Failed', { error: 'The window is too short.' })] });
      show();
      await waitFor(() => expect(panel()?.getAttribute('data-unarchive-return')).toBe('Running'));
      await waitFor(() => expect(panel()?.getAttribute('data-unarchive-return')).toBe('Failed'));
      expect(panel()?.textContent).toBe('⟦projects.unarchiveReturn.failed (error=The window is too short.)⟧');
      await waitFor(() => expect(screen.getByRole('button', { name: Action }).hasAttribute('disabled')).toBe(false));
    },
    Slow,
  );

  it(
    'a stopped return says that the project is still in the archive, and can be pressed again',
    async () => {
      respond({ returns: [job('Cancelled')] });
      show();
      await waitFor(() => expect(panel()?.textContent).toBe('⟦projects.unarchiveReturn.stopped⟧'));
      await waitFor(() => expect(screen.getByRole('button', { name: Action }).hasAttribute('disabled')).toBe(false));
    },
    Slow,
  );

  // Mutations: stop at the first click; leave the page without the end of the return.
  it(
    'whoever may stop the return stops it on this page, after a question that says what happens',
    async () => {
      const state = respond({ returns: [job('Running', { percent: 40, mayStop: true })], afterStop: job('Cancelled') });
      show();
      await waitFor(() => expect(panel()?.getAttribute('data-unarchive-return')).toBe('Running'));
      fireEvent.click(within(panel() as HTMLElement).getByRole('button', { name: '⟦projects.unarchiveReturn.stop⟧' }));

      const question = await screen.findByRole('dialog', { name: '⟦projects.unarchiveReturn.stopTitle (code=LANDUI2025)⟧' });
      expect(question.textContent).toContain('⟦projects.unarchiveReturn.stopText⟧');
      expect(state.stops).toEqual([]);
      fireEvent.click(within(question).getByRole('button', { name: '⟦projects.unarchiveReturn.stop⟧' }));

      await waitFor(() => expect(state.stops).toEqual(['/api/v1/jobs/job-1/cancel']));
      await waitFor(() => expect(panel()?.textContent).toBe('⟦projects.unarchiveReturn.stopped⟧'));
      await waitFor(() =>
        expect(screen.queryByRole('dialog', { name: '⟦projects.unarchiveReturn.stopTitle (code=LANDUI2025)⟧' })).toBeNull(),
      );
    },
    Slow,
  );

  // Mutation: show the button to everybody who sees the return.
  it(
    'who may not stop the return sees its progress without the button',
    async () => {
      respond({ returns: [job('Running', { percent: 40 })] });
      show();
      await waitFor(() => expect(panel()).not.toBeNull());
      expect(within(panel() as HTMLElement).queryByRole('button')).toBeNull();
    },
    Slow,
  );

  // Mutation: take the return from the cache whatever the list says.
  it(
    'a project that is open is not "being returned", although the last answer about its return says so',
    async () => {
      respond({ status: 'Active' });
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      client.setQueryData(unarchiveStateKey(7), { projectId: 7, pending: null, return: job('Running', { percent: 95, mayStop: true }) });
      show(client);
      await screen.findByRole('button', { name: '⟦projects.lifecycle.archive⟧' });
      expect(panel()).toBeNull();
    },
    Slow,
  );

  // Mutation: tell «back in work» after a press that has only started a job.
  it(
    'a press that starts a job closes the dialog and shows the return at once',
    async () => {
      const state = respond({ startsJob: true, returns: [null, job('Running', { percent: 5, message: 'part 0 of 12' })] });
      const user = userEvent.setup();
      show();
      const dialog = await openDialog();
      await user.type(within(dialog).getByRole('textbox', { name: /projects\.unarchive\.reason⟧/ }), 'Again');
      await waitFor(() => expect(confirmOf(dialog).disabled).toBe(false));
      fireEvent.click(confirmOf(dialog));

      await waitFor(() => expect(state.sent.length).toBe(1));
      await waitFor(() => expect(panel()?.textContent).toContain('part 0 of 12'));
      await waitFor(() => expect(screen.queryByRole('dialog', { name: '⟦projects.unarchive.title (code=LANDUI2025)⟧' })).toBeNull());
      expect(reason('unarchive')).toBe('⟦projects.unarchiveReturn.runningReason⟧');
    },
    Slow,
  );

  it(
    'скасування: керівник без Project.Unarchive бачить позначку без кнопки',
    async () => {
      respond({ pending: true, permissions: ['Project.Manage'] });
      show();
      await waitFor(() => expect(document.querySelector('[data-unarchive-pending="2025"]')).not.toBeNull());
      expect(document.querySelector('[data-unarchive-cancel]')).toBeNull();
    },
    Slow,
  );
});
