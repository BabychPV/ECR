import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectLifecycleTab } from '@/pages/projects/ProjectLifecycleTab';
import { testTheme } from '@/test/render';

/**
 * ✎ 25.11: «Delete project with all data…» на вкладці Lifecycle — лише з правом `Project.DeleteWithData`; діалог
 * показує документи з ключами, кількості й місяці; кнопка — лише після ТОЧНОГО коду й причини; залежні (B80) чи архів
 * (B69) — причина видима, видалення недоступне.
 *
 * Мутації (вручну, RED → GREEN): (1) у `ProjectLifecycleTab` показати рядок без `can(…'Project.DeleteWithData')` —
 * червоніє перший тест; (2) у `PurgeProjectModal` прибрати `typed === code` — червоніє «код набрано не точно»;
 * (3) прибрати `reason.trim().length > 0` — червоніє «без причини»; (4) прибрати `data.blocker !== null` — червоніє
 * «залежні».
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;

interface Preview {
  readonly blocker: string | null;
  readonly dependants: { documentId: number; businessKey: string; projectCode: string; reason: string }[];
  readonly eventMaps?: { documentId: number; businessKey: string; projectCode: string; reason: string }[];
  readonly warnings?: string[];
  /** ✎ b29 AC-5: видалення проєкту порціями обірвалось — видалено N з M. */
  readonly incomplete?: { deleted: number; total: number } | null;
  /** `PeriodKind` of the project; months without it. */
  readonly periodKind?: string;
  /** ✎ b29 AC-5: POST /purge відмовляє 409 (збій посередині). */
  readonly purgeFails?: boolean;
  /** ✎ project-window (§7.8): дані потоків розрахунку за місяці проєкту. */
  readonly streamData?: {
    sourceRows: number; runs: number; results: number; issues: number; periods: number; sourceProjectYears: number;
    approvedPeriods: number;
  } | null;
}

function respond(
  permissions: string[],
  preview: Preview = { blocker: null, dependants: [] },
): { posts: { url: string; body: string }[]; listReads: () => number } {
  const state = { posts: [] as { url: string; body: string }[], listCalls: 0, listReads: () => state.listCalls };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown, code = 200): Response =>
        new Response(JSON.stringify(body), { status: code, headers: { 'Content-Type': 'application/json' } });

      if (init?.method === 'POST') {
        state.posts.push({ url, body: String(init.body) });
        if (preview.purgeFails === true) {
          return json(
            {
              code: 'ECR-PRD-0409', title: 'purgeIncomplete', status: 409,
              details: { messageKey: 'err.ECR-PRD-0409.purgeIncomplete', deleted: '1', total: '3' },
            },
            409,
          );
        }
        return new Response(null, { status: 204 });
      }
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: { 'Project:7': 'Manage' },
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'admin',
        });
      }
      if (url.includes('/deletion-preview')) {
        return json({
          projectId: 7,
          code: 'HSE401_2026',
          status: 'Active',
          documents: [
            { documentId: 101, businessKey: 'HSE401-A', templateCode: 'HSE400', cells: 40 },
            { documentId: 102, businessKey: 'HSE401-B', templateCode: null, cells: 2 },
          ],
          counts: {
            cells: 42, calculationResults: 7, calculationRuns: 2, calculationIssues: 1,
            approvalEvents: 5, approvalStates: 4, submissionSnapshots: 3, periods: 12,
          },
          dataMonths: [202601, 202602],
          archivedPeriodKeys: [],
          dependants: preview.dependants,
          eventMaps: preview.eventMaps ?? [],
          approvedMonths: [202602],
          warnings: preview.warnings ?? [],
          blocker: preview.blocker,
          incomplete: preview.incomplete ?? null,
          calcSubjectStreams: preview.streamData == null ? [] : ['STREAM_A', 'STREAM_B'],
          calcSubjectStreamData: preview.streamData ?? null,
        });
      }
      // ✎ project-window (етап 7): готовність року — нічого не блокує.
      if (url.includes('/archive-readiness')) {
        return json({
          projectId: 7, projectStatus: 'Active', ready: true, manualBlockers: [], blockers: [], autoMarkEnabled: false,
          windowEndsAtUtc: '2027-02-14T19:00:00Z', windowClosed: false, openPeriodKeys: [], documentReopenPeriodKeys: [],
          returnedTotal: 0, returned: [], returnedDocuments: [], submittedNotApprovedTotal: 0, submittedNotApproved: [],
          waivedSheets: 0, recalculationsActive: 0, streamSyncsActive: 0, waivers: [], canWaive: true, returnedNotNamed: 0, submittedNotNamed: 0,
        });
      }
      if (url.includes('/documents/summary')) {
        return json({ draft: 2, partlySubmitted: 0, submitted: 0, approved: 0, rejected: 0, withIssues: 0, noApproval: 0 });
      }
      if (url.includes('/periods')) {
        return json({
          projectId: 7, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'Asia/Aqtau',
          policy: { id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
          periods: [],
        });
      }
      // ✎ §8.5: блок «Next-year project» читає стан переходу року — без нього рядок впав би в перелік проєктів.
      if (url.includes('/rollover')) {
        return json({
          projectId: 7, predecessor: null, successor: null, status: null, targetYear: 2027, createdAutomatically: false,
          createdAt: null, activatedAt: null, message: null, rolloverEnabled: null, rolloverLeadDays: null, eligible: true,
          suggestedCode: null, canCreate: false, effectiveRolloverEnabled: true, effectiveRolloverLeadDays: 60, activationWarnings: [],
        });
      }
      if (url.includes('/api/v1/projects')) {
        state.listCalls += 1;

        return json({
          items: [
            {
              id: 7, code: 'HSE401_2026', status: 'Active', periodKind: preview.periodKind ?? 'Monthly', periodCount: 12, currentPeriodId: null,
              timeZoneId: 'Asia/Aqtau', purgeIncomplete: preview.incomplete ?? null,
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

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/projects/7/lifecycle']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <ProjectLifecycleTab projectId={7} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const Admin = ['Project.Manage', 'Project.DeleteWithData'];

async function openDialog(): Promise<HTMLElement> {
  await userEvent.click(await screen.findByRole('button', { name: '⟦projects.lifecycle.purge⟧' }));
  return screen.findByRole('dialog');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ProjectLifecycleTab: Delete project with all data (✎ 25.11)', () => {
  it(
    'the periods of a project of quarters are named as quarters',
    async () => {
      respond(Admin, { blocker: null, dependants: [], periodKind: 'Quarterly' });
      show();

      const dialog = await openDialog();
      await waitFor(() => expect(dialog.textContent).toContain('periods.quarterOf (quarter=2, year=2026)'));
      expect(dialog.textContent).not.toMatch(/January|February/);
    },
    Slow,
  );

  it(
    'без права Project.DeleteWithData рядка немає (Project.Manage не досить)',
    async () => {
      respond(['Project.Manage']);
      show();

      await screen.findByRole('button', { name: '⟦projects.lifecycle.delete⟧' });
      expect(screen.queryByRole('button', { name: '⟦projects.lifecycle.purge⟧' })).toBeNull();
      expect(document.querySelector('[data-lifecycle-action="purge"]')).toBeNull();
    },
    Slow,
  );

  it(
    'діалог показує документи з ключами, кількості й місяці; кнопка — лише після точного коду й причини; POST із тілом',
    async () => {
      const state = respond(Admin);
      show();
      const dialog = await openDialog();

      await within(dialog).findByText(/projects\.purge\.documentCells \(key=HSE401-A, template=HSE400, cells=40\)/);
      expect(within(dialog).getByText(/projects\.purge\.documentCells \(key=HSE401-B, template=—, cells=2\)/)).toBeTruthy();
      expect(dialog.querySelector('[data-purge-counts]')?.textContent).toContain('cells=42');
      expect(dialog.querySelector('[data-purge-counts]')?.textContent).toContain('events=5');
      expect(dialog.querySelector('[data-purge-irreversible]')).not.toBeNull();

      const confirm = within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' });
      const code = within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ });
      const reason = within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ });

      // ✎ Підпис — звичайний текст; моноширинний лише сам код (елемент Code у підписі), а не весь підпис.
      const label = dialog.querySelector(`label[for="${code.id}"]`);
      expect(label?.querySelector('[data-purge-code]')?.textContent).toBe('HSE401_2026');
      expect(label?.closest('[style*="monospace"]')).toBeNull();

      // Код набрано не точно (регістр) — недоступна.
      await userEvent.type(code, 'hse401_2026');
      await userEvent.type(reason, 'тестовий проєкт');
      expect(confirm.hasAttribute('disabled')).toBe(true);

      // Точний код, але без причини — недоступна.
      await userEvent.clear(code);
      await userEvent.type(code, 'HSE401_2026');
      await userEvent.clear(reason);
      expect(confirm.hasAttribute('disabled')).toBe(true);

      await userEvent.type(reason, 'тестовий проєкт');
      await waitFor(() => expect(confirm.hasAttribute('disabled')).toBe(false));
      await userEvent.click(confirm);

      await waitFor(() => expect(state.posts.map((p) => p.url)).toEqual(['/api/v1/projects/7/purge']));
      expect(JSON.parse(state.posts[0]!.body)).toEqual({ code: 'HSE401_2026', reason: 'тестовий проєкт' });
    },
    Slow,
  );

  it(
    'залежні документи інших проєктів (B80): перелік видно, видалення недоступне',
    async () => {
      const state = respond(Admin, {
        blocker: 'err.ECR-PRD-0409.purgeHasDependants',
        dependants: [{ documentId: 501, businessKey: 'LAND-2026', projectCode: 'LANDUI2026', reason: 'Source:HSE400:2026' }],
      });
      show();
      const dialog = await openDialog();

      const blocker = await waitFor(() => {
        const node = dialog.querySelector('[data-purge-blocker="dependants"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(blocker.textContent).toContain('project=LANDUI2026, key=LAND-2026');
      expect(within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ }).hasAttribute('disabled')).toBe(true);
      expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
      // Мапи подій — інша причина: окремого блоку тут немає.
      expect(dialog.querySelector('[data-purge-blocker="eventMaps"]')).toBeNull();
    },
    Slow,
  );

  it(
    '✎ b27 AC-2: частина залежних невидима — перегляд каже лише «приховані», без назв і кількості; видалення недоступне',
    async () => {
      const state = respond(Admin, { blocker: 'err.ECR-PRD-0409.purgeHasDependantsHidden', dependants: [] });
      show();
      const dialog = await openDialog();

      const hidden = await waitFor(() => {
        const node = dialog.querySelector('[data-purge-blocker="dependantsHidden"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(hidden.textContent).toContain('⟦projects.purge.dependantsHidden⟧');
      expect(dialog.querySelector('[data-purge-blocker="dependants"]')).toBeNull();
      expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
    },
    Slow,
  );

  it(
    '✎ R3 C2-b: мапи подій на власних документах — окрема причина з посиланням на Sources, не «читають інші проєкти»',
    async () => {
      const state = respond(Admin, {
        blocker: 'err.ECR-PRD-0409.purgeHasEventMap',
        dependants: [],
        eventMaps: [{ documentId: 101, businessKey: 'HSE401-A', projectCode: 'HSE401_2026', reason: 'SourceEventMap' }],
      });
      show();
      const dialog = await openDialog();

      const blocker = await waitFor(() => {
        const node = dialog.querySelector('[data-purge-blocker="eventMaps"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(blocker.textContent).toContain('⟦projects.purge.eventMaps⟧');
      expect(blocker.textContent).toContain('HSE401-A');
      expect(blocker.querySelector('[data-purge-sources-link]')?.getAttribute('href')).toBe('/admin/sources');
      expect(dialog.querySelector('[data-purge-blocker="dependants"]')).toBeNull();
      expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
    },
    Slow,
  );

  it(
    '✎ R3 C2-g/C2-f: попередження про проєкт для інструментів і затверджені місяці видно, але видалення доступне',
    async () => {
      respond(Admin, { blocker: null, dependants: [], warnings: ['keptForTools'] });
      show();
      const dialog = await openDialog();

      await waitFor(() => expect(dialog.querySelector('[data-purge-warning="keptForTools"]')).not.toBeNull());
      expect(dialog.querySelector('[data-purge-warning="keptForTools"]')?.textContent).toContain(
        '⟦projects.purge.warning.keptForTools⟧',
      );
      expect(dialog.querySelector('[data-purge-approved-months]')?.textContent).toContain('projects.purge.approvedMonths');

      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ }), 'gold');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ }), 'HSE401_2026');
      await waitFor(() =>
        expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(false),
      );
    },
    Slow,
  );

  it(
    '✎ b29 AC-5: видалення обірвалось — вкладка і діалог кажуть «видалено N з M», кнопка — «Продовжити видалення», POST той самий',
    async () => {
      const state = respond(Admin, { blocker: null, dependants: [], incomplete: { deleted: 2, total: 5 } });
      show();

      // Банер на вкладці й підпис дії.
      await waitFor(() => expect(document.querySelector('[data-purge-incomplete-banner]')?.textContent).toContain('deleted=2'));
      expect(document.querySelector('[data-purge-incomplete-banner]')?.textContent).toContain('total=5');
      await userEvent.click(await screen.findByRole('button', { name: '⟦projects.lifecycle.purge.continue⟧' }));
      const dialog = await screen.findByRole('dialog');

      await waitFor(() => expect(dialog.querySelector('[data-purge-incomplete]')).not.toBeNull());
      expect(dialog.querySelector('[data-purge-incomplete]')?.textContent).toContain('deleted=2');
      expect(screen.queryByRole('button', { name: '⟦projects.purge.confirm⟧' })).toBeNull();
      const resume = within(dialog).getByRole('button', { name: '⟦projects.purge.continue⟧' });

      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ }), 'продовжити');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ }), 'HSE401_2026');
      await waitFor(() => expect(resume.hasAttribute('disabled')).toBe(false));
      await userEvent.click(resume);

      await waitFor(() => expect(state.posts.map((p) => p.url)).toEqual(['/api/v1/projects/7/purge']));
    },
    Slow,
  );

  it(
    '✎ b29 AC-5: збій POST (409 purgeIncomplete) — перелік проєктів перечитується (проєкт позначається), діалог лишається відкритим',
    async () => {
      const state = respond(Admin, { blocker: null, dependants: [], purgeFails: true });
      show();
      const dialog = await openDialog();
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ }), 'тест');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ }), 'HSE401_2026');
      const confirm = within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' });
      await waitFor(() => expect(confirm.hasAttribute('disabled')).toBe(false));

      const before = state.listReads();
      await userEvent.click(confirm);

      await waitFor(() => expect(state.listReads()).toBeGreaterThan(before));
      expect(screen.queryByRole('dialog')).not.toBeNull();
    },
    Slow,
  );

  /**
   * ✎ project-window (§7.8; рішення 14.12): кількості даних потоків за місяці проєкту видно до підтвердження; погоджені
   * місяці потоку НЕ блокують видалення — лише окремий рядок із числом. Без даних потоків (null або самі нулі) блоку немає.
   * Мутації: прибрати `streamTotal > 0` — червоніє «самі нулі»; прибрати умову `approvedPeriods > 0` — червоніє «без погоджених».
   */
  it(
    'дані потоків розрахунку: кількості й погоджені місяці видно, видалення доступне; без даних блоку немає',
    async () => {
      respond(Admin, {
        blocker: null, dependants: [],
        streamData: { sourceRows: 310, runs: 12, results: 96, issues: 4, periods: 11, sourceProjectYears: 1, approvedPeriods: 3 },
      });
      show();
      const dialog = await openDialog();

      await waitFor(() => expect(dialog.querySelector('[data-purge-stream-data]')).not.toBeNull());
      expect(dialog.querySelector('[data-purge-streams]')?.textContent).toContain('streams=STREAM_A, STREAM_B');
      const counts = dialog.querySelector('[data-purge-stream-data]')?.textContent ?? '';
      for (const part of ['rows=310', 'runs=12', 'results=96', 'issues=4', 'periods=11', 'years=1']) {
        expect(counts).toContain(part);
      }
      expect(dialog.querySelector('[data-purge-stream-approved]')?.textContent).toContain('count=3');

      // Погоджені місяці потоку не блокують: точний код і причина — кнопка доступна.
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.typeCode/ }), 'HSE401_2026');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ }), 'причина');
      expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(false);
    },
    Slow,
  );

  it.each([
    ['без погоджених — рядка про погоджені немає', { sourceRows: 5, runs: 1, results: 2, issues: 0, periods: 1, sourceProjectYears: 0, approvedPeriods: 0 }, true],
    ['самі нулі — блоку немає', { sourceRows: 0, runs: 0, results: 0, issues: 0, periods: 0, sourceProjectYears: 0, approvedPeriods: 0 }, false],
    ['null — блоку немає', null, false],
  ] as const)(
    'дані потоків розрахунку: %s',
    async (_name, streamData, shown) => {
      respond(Admin, { blocker: null, dependants: [], streamData });
      show();
      const dialog = await openDialog();

      await waitFor(() => expect(dialog.querySelector('[data-purge-counts]')).not.toBeNull());
      expect(dialog.querySelector('[data-purge-stream-data]') !== null).toBe(shown);
      expect(dialog.querySelector('[data-purge-stream-approved]')).toBeNull();
    },
    Slow,
  );
});
