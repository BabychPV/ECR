import { createElement, type JSX, type ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentActionBar } from '../DocumentActionBar';
import { gridColumns } from '@/features/grid/DocumentGrid';
import { NoLocalFlags } from '@/features/grid/cellState';
import { pickDecisionMonth, useDecisionView } from '@/features/workflow/decisionTarget';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import type { DocumentLock } from '../documentLock';
import type { HeadPeriod } from '../header/headModel';
import { publishRequiredHeader } from '../header/headSignals';

/**
 * D-6: документ з розкладкою «рік» у місячному проєкті — одна сітка на 12 місяців, стан погодження й ПРАВА в кожного
 * місяця свої; сторінка стоїть на якорі (січень). Approve/Reject/Return for edits беруть ЦІЛЬОВИЙ місяць
 * (`submission-target.monthColumns`: стан + `canDecide`/`canRecall`/`canReturn` цієї людини), як подання — свій (D-441):
 * кнопка називає місяць, ▾ перелічує місяці, над якими людина МОЖЕ діяти, посилання «Review» черги (`decideMonth`) і
 * позначка стану місяця в заголовку колонки задають ціль; «Recall: <місяць>» — пункт на кожен місяць, який можна
 * відкликати; банер каже про місяць.
 *
 * ⛔ На старому коді кнопки дивилися лише на стан якоря: квітень поданий, січень — чернетка → «Approve» не було взагалі.
 * Після першого фіксу (рецензія): право питалося лише для обраного місяця — квітень (крок не мій) ставав ціллю й кнопок
 * не було, травень (мій) був недосяжний; «Recall» ішов за ціллю «Approve»; до відповіді — «Approve» за якорем.
 * Мутації (звіт D-6): ігнорувати `canDecide` у `decideOptions` — «права різні по місяцях» червоні; `recall` за ціллю
 * Approve замість `recallMonths` — «відкликання по місяцях» червоні; прибрати `yearPending` — «поки місяців немає» червоні.
 */

const Jan = 202601;
const Feb = 202602;
const Mar = 202603;
const Apr = 202604;
const May = 202605;
const Table = 5;

const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Approve' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View', 'Document.Reopen'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'approver',
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const Codes: Record<number, string> = { 1: 'JAN', 2: 'FEB', 3: 'MAR', 4: 'APR', 5: 'MAY', 6: 'JUN' };

/** Стан місяця і права ЦІЄЇ людини; рядок — лише стан (поданий — `canDecide`, затверджений — `canReturn`). */
interface MonthSpec {
  readonly status: string;
  readonly decide?: boolean;
  readonly recall?: boolean;
  readonly ret?: boolean;
  /** Місяць джерела HSE400, ще не затверджений (затвердження цього місяця сервер відхилить). */
  readonly source?: number;
  /** `PeriodKind` of the project of the source. */
  readonly sourceKind?: string;
}

type Months = Record<number, string | MonthSpec>;

const specOf = (value: string | MonthSpec | undefined): MonthSpec =>
  value === undefined
    ? { status: 'Draft' }
    : typeof value === 'string'
      ? { status: value, decide: value === 'Submitted', ret: value === 'Approved' }
      : value;

interface Post {
  readonly url: string;
  readonly body: { periodKey?: number; approved?: boolean };
}

let posts: Post[] = [];
let gets: string[] = [];

interface MockOptions {
  /** Відповідь `submission-target` чекає на цей проміс (стан «ще вантажиться»). */
  readonly hold?: Promise<void>;
  /** Тримати лише запити цього аркуша (інші відповідають одразу). */
  readonly holdSheet?: number;
  /** `submission-target` відмовляє (500). */
  readonly failTarget?: boolean;
  /** Ціль подання й відкриті періоди відповіді. */
  readonly submit?: {
    readonly targetPeriodKey: number | null;
    readonly periods: readonly unknown[];
    readonly anchorUnapprovedSourcePeriodKey?: number | null;
    readonly anchorUnapprovedSourcePeriodKind?: string;
  };
  /** Статус відповіді на POST (`409` — стан змінився). */
  readonly postStatus?: number;
  /** Журнал переходів за період. */
  readonly history?: Record<number, readonly unknown[]>;
  /** Місяці, чиї події не вмістилися в річну відповідь сервера (він віддає лише найновіші). */
  readonly pushedOut?: readonly number[];
  /** Місяць → аркуш, чиї події випали, а події інших аркушів того ж місяця лишилися. */
  readonly pushedOutOf?: Readonly<Record<number, string>>;
  /** Відповідь `GET …/approver-edit` (якірний режим). */
  readonly approverEdit?: boolean;
  readonly user?: typeof CurrentUser;
  /** `staleMonths` of `GET …/calc-status`. */
  readonly staleMonths?: readonly unknown[];
}

/** `months`: стан (і права) за номером місяця; решта (1..6) — `Draft`. */
function mockFetch(months: Months, options: MockOptions = {}): void {
  posts = [];
  gets = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      gets.push(url);

      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: options.approverEdit ?? true });
      if (url.includes('/api/v1/me')) return json(options.user ?? CurrentUser);

      if (url.includes('/submission-target')) {
        if (options.hold !== undefined && (options.holdSheet === undefined || url.includes(`sheetDefId=${String(options.holdSheet)}`))) {
          await options.hold;
        }
        if (options.failTarget === true) return json({ status: 500, title: 'boom' }, 500);

        return json({
          targetPeriodKey: options.submit?.targetPeriodKey ?? null,
          nextPeriodKey: null,
          periods: options.submit?.periods ?? [],
          anchorUnapprovedSourcePeriodKey: options.submit?.anchorUnapprovedSourcePeriodKey ?? null,
          anchorUnapprovedSourcePeriodKind: options.submit?.anchorUnapprovedSourcePeriodKind ?? null,
          monthColumns: Object.entries(Codes).map(([month, code]) => {
            const spec = specOf(months[Number(month)]);

            return {
              tableDefId: Table,
              columnCode: code,
              monthNumber: Number(month),
              periodKey: 202600 + Number(month),
              sheetStatus: spec.status,
              canDecide: spec.decide === true,
              canRecall: spec.recall === true,
              canReturn: spec.ret === true,
              unapprovedSourcePeriodKey: spec.source ?? null,
              unapprovedSourcePeriodKind: spec.sourceKind ?? null,
            };
          }),
        });
      }

      if (init?.method === 'POST') {
        posts.push({ url, body: JSON.parse(String(init.body)) as Post['body'] });
        if (options.postStatus !== undefined) {
          return json(
            { status: options.postStatus, title: 'Conflict', errorCode: 'ECR-DOC-0409', detail: 'state changed' },
            options.postStatus,
          );
        }

        return new Response(null, { status: 204 });
      }

      if (url.includes('/calc-status') && options.staleMonths !== undefined) {
        return json({ activeJobs: [], calculatedAt: '2026-05-01T00:00:00Z', resultsStale: false, resultsStaleSince: null, lastFailure: null, staleMonths: options.staleMonths });
      }

      if (url.includes('/recall')) return json({ canRecall: false });
      if (url.includes('/workflow/history')) {
        // ✎ fx-returned-reason-year-strip: річний документ читає журнал ОДНИМ запитом за рік — подія несе свій місяць.
        if (url.includes('year=true')) {
          const all = Object.entries(options.history ?? {}).filter(([key]) => options.pushedOut?.includes(Number(key)) !== true).flatMap(([key, events]) => events.filter((event) => (event as { sheetCode?: string }).sheetCode !== (options.pushedOutOf?.[Number(key)] ?? '')).map((event) => ({ ...(event as { at: string }), periodKey: Number(key) })));

          all.sort((x, y) => y.at.localeCompare(x.at));
          // Обрізану відповідь сервер позначає на найстаршій події.
          const cut = options.pushedOut !== undefined || options.pushedOutOf !== undefined;

          return json(all.map((event, i) => (cut && i === all.length - 1 ? { ...event, olderOmitted: true } : event)));
        }
        const period = Number(/periodKey=(\d+)/.exec(url)?.[1]);

        return json(options.history?.[period] ?? []);
      }

      return json(null);
    }),
  );
}

interface ShowOptions extends MockOptions {
  readonly state?: string;
  readonly lock?: DocumentLock | null;
  readonly yearLayout?: boolean;
  readonly decideMonth?: number | null;
  readonly onDecideConsumed?: () => void;
  readonly recalculatedAfterSubmission?: boolean;
  readonly recalculatedAfterInputClosed?: boolean;
  readonly inputClosedMarks?: readonly { periodKey: number; kind: string | null; causePeriodKey: number | null }[];
  readonly extra?: JSX.Element;
  readonly periods?: readonly HeadPeriod[];
}

interface Shown {
  readonly client: QueryClient;
  readonly rerender: (sheetDefId: number) => void;
}

function show(months: Months, options: ShowOptions = {}): Shown {
  mockFetch(months, options);
  const state = options.state ?? 'Draft';

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, Jan], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: { S1: state },
  });

  const tree = (sheetDefId: number): JSX.Element => (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentActionBar
          documentId={1}
          periodKey={Jan}
          sheetDefId={sheetDefId}
          sheetCode="S1"
          sheetName="Water"
          state={state}
          lock={options.lock ?? null}
          readOnly={false}
          language="en"
          canImport={false}
          canExport={false}
          validate={{ loading: false, run: () => undefined }}
          documentItems={[]}
          yearLayout={options.yearLayout ?? true}
          decideMonth={options.decideMonth ?? null}
          recalculatedAfterSubmission={options.recalculatedAfterSubmission ?? false}
          recalculatedAfterInputClosed={options.recalculatedAfterInputClosed ?? false}
          inputClosedMarks={options.inputClosedMarks ?? []}
          {...(options.periods === undefined ? {} : { periods: options.periods })}
          {...(options.onDecideConsumed === undefined ? {} : { onDecideConsumed: options.onDecideConsumed })}
        />
        {options.extra}
      </QueryClientProvider>
    </MantineProvider>
  );

  const view = render(tree(42));

  return { client, rerender: (sheetDefId) => view.rerender(tree(sheetDefId)) };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

/**
 * ✎ P-1204-ACTION-BAR-A: кнопки дій НЕ називають місяць («Approve», не «Approve: April 2026») — місяць вибрано зверху
 * (✎ doc-header-redesign: смужкою місяців `document-month-strip` замість меню); на який місяць діє кнопка, каже `data-period-key`.
 */
const MonthKeys: Record<string, number> = {
  'January 2026': Jan,
  'February 2026': Feb,
  'March 2026': Mar,
  'April 2026': Apr,
  'May 2026': May,
  'June 2026': 202606,
};

/** Кнопка дії (за `data-testid`), що діє саме на цей місяць. */
const actionButton = (testId: string, month: string): Promise<HTMLElement> =>
  waitFor(() => {
    const button = screen.getByTestId(testId);
    expect(button.getAttribute('data-period-key')).toBe(String(MonthKeys[month]));

    return button;
  });

const approveButton = (month: string): Promise<HTMLElement> => actionButton('document-approve', month);
const rejectButton = (month: string): Promise<HTMLElement> => actionButton('document-reject', month);
const reopenButton = (month: string): Promise<HTMLElement> => actionButton('document-reopen', month);

/** Вибір місяця у смужці місяців шапки (✎ doc-header-redesign; доти — меню «Month: …»). */
async function chooseMonth(month: string): Promise<void> {
  const strip = await screen.findByTestId('document-month-strip');
  fireEvent.click(await waitFor(() => {
    const item = strip.querySelector<HTMLElement>(`[data-action-month="${String(MonthKeys[month])}"]`);
    expect(item).not.toBeNull();

    return item as HTMLElement;
  }));
}

/** Місяці смуги з міткою «чекає на вас» (`data-waiting`), за порядком. */
const waitingMonths = (kind?: string): string[] =>
  [...(screen.queryByTestId('document-month-strip')?.querySelectorAll<HTMLElement>('[data-waiting]') ?? [])]
    .filter((cell) => kind === undefined || cell.getAttribute('data-waiting') === kind)
    .map((cell) => cell.getAttribute('data-action-month') ?? '');

/** Місяць, який зараз вибрано в панелі дій. */
const selectedMonth = (): string | null =>
  screen.queryByTestId('document-month-strip')?.querySelector('[aria-pressed="true"]')?.getAttribute('data-action-month') ?? null;

const approvePosts = (): Post[] => posts.filter((p) => p.url.endsWith('/approve'));
const targetGets = (): number => gets.filter((u) => u.includes('/submission-target')).length;

async function openMore(): Promise<void> {
  fireEvent.click(await screen.findByTestId('document-more'));
}

describe('an approved month whose data was changed later (fx-approved-input-changed-same-document)', () => {
  it('the month strip names it, without opening the month; the other months stay as they were', async () => {
    show(
      { 1: 'Approved', 2: 'Approved', 3: 'Submitted' },
      {
        staleMonths: [
          { periodKey: Feb, since: '2026-05-02T00:00:00Z', recalculable: false, lockedReason: 'approved' },
          { periodKey: Mar, since: '2026-05-02T00:00:00Z', recalculable: true, lockedReason: null },
          { periodKey: Apr, since: '2026-05-02T00:00:00Z', recalculable: false, lockedReason: 'closed' },
        ],
      },
    );

    const named = (): string[] =>
      [...(screen.queryByTestId('document-month-strip')?.querySelectorAll<HTMLElement>('[data-action-month]') ?? [])]
        .filter((cell) => cell.getAttribute('aria-label')?.includes('document.head.strip.changedLater') === true)
        .map((cell) => cell.getAttribute('data-action-month') ?? '');
    await waitFor(() => expect(named()).toEqual([String(Feb)]));
    expect(document.querySelectorAll('.ecr-month-strip-changed')).toHaveLength(1);
    // The strip reads the answer of the chip: no request of its own.
    expect(gets.filter((u) => u.includes('/calc-status'))).toHaveLength(1);
  });
});

describe('річний документ: Approve над поданим місяцем (D-6)', () => {
  it('квітень поданий, січень — чернетка: «Approve: April 2026», запити — за 202604, не за якорем', async () => {
    show({ 4: 'Submitted' });

    const approve = await approveButton('April 2026');
    expect(approve.getAttribute('data-period-key')).toBe(String(Apr));
    expect(approve.textContent).toBe('⟦workflow.approve⟧');
    await rejectButton('April 2026');

    fireEvent.click(approve);
    // Діалог називає місяць.
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText(/workflow\.approvePeriodTitle \(period=April 2026\)/)).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));

    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(approvePosts()[0]?.body).toMatchObject({ periodKey: Apr, approved: true });
    // Право — з `monthColumns` (сервер): окремого запиту `approver-edit` річна розкладка не робить; вплив — за ціллю.
    expect(gets.some((u) => u.includes('/approver-edit'))).toBe(false);
    expect(gets.some((u) => u.includes('/source-impact') && u.includes(`periodKey=${String(Apr)}`))).toBe(true);
  });

  it('Reject — той самий місяць; діалог причини називає його, запит несе 202604', async () => {
    show({ 4: 'Submitted' });

    fireEvent.click(await rejectButton('April 2026'));
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText(/workflow\.rejectPeriodTitle \(period=April 2026\)/)).toBeTruthy();

    fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'wrong figures' } });
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.reject⟧$/ }));

    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(approvePosts()[0]?.body).toMatchObject({ periodKey: Apr, approved: false });
  });

  it('«Return for edits» — над затвердженим місяцем, якого людина вибрала; діалог називає його, запит несе 202603', async () => {
    show({ 3: 'Approved', 4: 'Submitted' });

    // За замовчуванням — квітень (чекає рішення): Approve; Return for edits — не для нього.
    expect(await approveButton('April 2026')).toBeTruthy();
    expect(screen.queryByTestId('document-reopen')).toBeNull();

    await chooseMonth('March 2026');
    const reopen = await reopenButton('March 2026');
    expect(reopen.textContent).toBe('⟦workflow.reopen⟧');
    // Approve — лише для поданого місяця, не для березня.
    expect(screen.queryByTestId('document-approve')).toBeNull();

    fireEvent.click(reopen);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText(/workflow\.reopenPeriodTitle \(period=March 2026\)/)).toBeTruthy();
    fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'revise' } });
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.reopen⟧$/ }));

    await waitFor(() => expect(posts.filter((p) => p.url.endsWith('/reopen'))).toHaveLength(1));
    expect(posts.find((p) => p.url.endsWith('/reopen'))?.body).toMatchObject({ periodKey: Mar });
  });
});

describe('права різні по місяцях (рецензія №1)', () => {
  it('сценарій A: квітень — крок не мій, травень — мій → ціль травень, квітня немає ні в ▾, ні серед кнопок-позначок', async () => {
    show({ 4: { status: 'Submitted', decide: false }, 5: { status: 'Submitted', decide: true } });

    const approve = await approveButton('May 2026');
    expect(approve.getAttribute('data-period-key')).toBe(String(May));
    await rejectButton('May 2026');
    // Квітень у меню місяців є (зі станом), але дій над ним ця людина не має.
    await chooseMonth('April 2026');
    await waitFor(() => expect(selectedMonth()).toBe(String(Apr)));
    expect(screen.queryByTestId('document-approve')).toBeNull();
    expect(screen.queryByTestId('document-reject')).toBeNull();
  });

  it('сценарій B: Approve є лише над місяцями, які людина може вирішувати; `decide` на чужий місяць ігнорується', async () => {
    show(
      {
        3: { status: 'Submitted', decide: true },
        4: { status: 'Submitted', decide: false },
        5: { status: 'Submitted', decide: true },
      },
      { decideMonth: Apr },
    );

    // Квітень із посилання не мій — ціль найраніший мій (березень), а не «нічого».
    expect((await approveButton('March 2026')).getAttribute('data-period-key')).toBe(String(Mar));
    await chooseMonth('May 2026');
    await approveButton('May 2026');
    await chooseMonth('April 2026');
    await waitFor(() => expect(selectedMonth()).toBe(String(Apr)));
    expect(screen.queryByTestId('document-approve')).toBeNull();
  });

  it('жодного місяця, який людина може вирішувати, — ні Approve, ні Reject, банер — «чекає рішення»', async () => {
    show({ 4: { status: 'Submitted', decide: false } });

    const banner = await screen.findByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-banner-period')).toBe(String(Apr));
    // ✎ doc-head-a2 (вада 7): замість речення-пояснення — роль словами: «View only — waiting for approver».
    await waitFor(() => expect(screen.getByTestId('document-head-role').getAttribute('data-role-line')).toBe('viewSubmitted'));
    expect(screen.queryByRole('button', { name: /workflow\.approve/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /workflow\.reject/ })).toBeNull();
  });

  it('«Return for edits» — лише затверджені місяці з `canReturn`', async () => {
    show({ 2: { status: 'Approved', ret: false }, 3: { status: 'Approved', ret: true } });

    const reopen = await reopenButton('March 2026');
    expect(reopen.getAttribute('data-period-key')).toBe(String(Mar));
    // Лютий затверджений, але повернути його цій людині не можна: дій над ним немає.
    await chooseMonth('February 2026');
    await waitFor(() => expect(selectedMonth()).toBe(String(Feb)));
    expect(screen.queryByTestId('document-reopen')).toBeNull();
  });
});

describe('відкликання по місяцях (рецензія №4)', () => {
  it('автор без права погодження: «Recall: <місяць>» на КОЖЕН місяць, який можна відкликати; запит — за ним', async () => {
    show({
      4: { status: 'Submitted', recall: true },
      5: { status: 'Submitted', recall: true },
      6: { status: 'Submitted', recall: false },
    });

    // Ні Approve, ні Reject: автор не погоджує.
    await waitFor(() => expect(targetGets()).toBeGreaterThan(0));
    // Місяць за замовчуванням — найраніший, що можна відкликати (квітень); «Recall» — лише для вибраного місяця.
    await waitFor(() => expect(selectedMonth()).toBe(String(Apr)));
    await openMore();
    expect((await screen.findAllByTestId('document-recall')).map((item) => item.getAttribute('data-period-key'))).toEqual([String(Apr)]);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Escape' });
    await chooseMonth('May 2026');
    await waitFor(() => expect(selectedMonth()).toBe(String(May)));
    await openMore();
    const items = await screen.findAllByTestId('document-recall');
    expect(items.map((item) => item.getAttribute('data-period-key'))).toEqual([String(May)]);
    expect(items[0]?.textContent).toBe('⟦workflow.recall⟧⟦workflow.recallMenuHint⟧');
    expect(screen.queryByRole('button', { name: /workflow\.approve/ })).toBeNull();

    fireEvent.click(items[0] as HTMLElement);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText(/workflow\.recallPeriodTitle \(period=May 2026\)/)).toBeTruthy();
    fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'typo' } });
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.recall⟧$/ }));

    await waitFor(() => expect(posts.filter((p) => p.url.endsWith('/recall'))).toHaveLength(1));
    expect(posts.find((p) => p.url.endsWith('/recall'))?.body).toMatchObject({ periodKey: May });
    // Річна розкладка не питає `GET …/recall` — право вже в місяцях.
    expect(gets.some((u) => u.includes('/recall?'))).toBe(false);
  });

  it('відкликання не залежить від цілі Approve: найраніший поданий не мій для відкликання — травень однаково є', async () => {
    show({
      4: { status: 'Submitted', decide: true, recall: false },
      5: { status: 'Submitted', decide: false, recall: true },
    });

    expect(await approveButton('April 2026')).toBeTruthy();
    // Над квітнем відкликання немає; травень — місяць, який можна відкликати, але вирішувати його не можна.
    await chooseMonth('May 2026');
    await waitFor(() => expect(selectedMonth()).toBe(String(May)));
    expect(screen.queryByTestId('document-approve')).toBeNull();
    await openMore();
    const items = await screen.findAllByTestId('document-recall');
    expect(items.map((item) => item.getAttribute('data-period-key'))).toEqual([String(May)]);
  });
});

describe('поки місяців немає — дій рішення немає (рецензія №5)', () => {
  it('відповідь `submission-target` у дорозі: ні «Approve», ні «Approve: …»; скелет; потім — квітень', async () => {
    let release = (): void => undefined;
    const hold = new Promise<void>((resolve) => {
      release = resolve;
    });
    // Якір теж поданий: старий код показав би «Approve» за січнем.
    show({ 1: 'Submitted', 4: 'Submitted' }, { state: 'Submitted', hold });

    await screen.findByTestId('document-actions-pending');
    await waitFor(() => expect(gets.some((u) => u.includes('/api/v1/me'))).toBe(true));
    expect(screen.queryByRole('button', { name: /workflow\.approve/ })).toBeNull();

    await act(async () => {
      release();
      await Promise.resolve();
    });

    expect((await approveButton('January 2026')).getAttribute('data-period-key')).toBe(String(Jan));
    expect(screen.queryByTestId('document-actions-pending')).toBeNull();
  });

  it('інший аркуш, його відповідь у дорозі (підставні дані попереднього): дій рішення немає зовсім', async () => {
    let release = (): void => undefined;
    const hold = new Promise<void>((resolve) => {
      release = resolve;
    });
    const shown = show({ 1: 'Submitted', 4: 'Submitted' }, { state: 'Submitted', hold, holdSheet: 43 });
    await approveButton('January 2026');

    shown.rerender(43);
    // Квітень попереднього аркуша (підставна відповідь) і «Approve» за якорем — обидва були б неправдою.
    await waitFor(() => expect(screen.queryByRole('button', { name: /workflow\.approve/ })).toBeNull());
    expect(screen.queryByTestId('document-actions-pending')).toBeNull();

    await act(async () => {
      release();
      await Promise.resolve();
    });
    expect(await approveButton('January 2026')).toBeTruthy();
  });

  it('збій `submission-target` — стара поведінка за якорем («Approve» без місяця)', async () => {
    show({}, { state: 'Submitted', failTarget: true });

    const approve = await screen.findByRole('button', { name: '⟦workflow.approve⟧' });
    expect(approve.getAttribute('data-period-key')).toBeNull();
  });
});

describe('банер річної розкладки (рецензія №3)', () => {
  it('поданий квітень: банер про квітень і його колонку, не «аркуш подано, правка закрита»', async () => {
    show({ 4: 'Submitted' });

    const banner = await screen.findByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-banner-period')).toBe(String(Apr));
    expect(banner.textContent).toContain('document.banner.submitted');
    expect(banner.textContent).toContain('April 2026');
    expect(banner.textContent).not.toContain('grid.submittedReadOnlyHint');
    // ✎ doc-head-a2 (вада 4): «чекає вашого рішення» — рядок «Waiting for you: Apr», а не речення в чипі.
    expect(banner.getAttribute('data-can-decide')).toBe('true');
    expect(screen.queryByTestId('document-head-waiting')).toBeNull();
    expect(waitingMonths()).toEqual([String(Apr)]);
  });

  it('затверджений березень: «March 2026 is approved; its column is read-only»', async () => {
    show({ 3: 'Approved' });

    const banner = await screen.findByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-sheet-state-chip')).toBe('Approved');
    expect(banner.textContent).toContain('March 2026');
    expect(banner.textContent).not.toContain('document.lock.sheetApproved');
  });

  // ✎ fx-returned-reason-year-strip (координатор 22.12; замінює «відхилений якір лишається поруч із банером поданого квітня»):
  // статус, причина повернення і «Відповісти» — про ВИБРАНИЙ місяць, хоч би як його вибрали.
  const returned = (month: number, reason: string, at: string, sheetCopyId: number | null = null): Record<string, unknown> => ({
    action: 'Reject', approvedBySubmitter: false, at, byDisplayName: 'D. Akhmetova', fromState: 'Submitted', toState: 'Rejected', periodKey: month, reason,
    sheetCode: 'S1', sheetCopyId, stepOrdinal: null,
  });
  const reason = (): string | null => screen.queryByTestId('document-banner-reason')?.textContent ?? null;
  const twoReturned: ShowOptions = {
    state: 'Rejected',
    submit: { targetPeriodKey: null, periods: [] },
    history: {
      [Jan]: [returned(Jan, 'wrong meter', '2026-02-03T10:00:00Z')],
      // Старша причина того самого місяця й причина КОПІЇ аркуша — не ті.
      [Mar]: [returned(Mar, 'no permit', '2026-04-05T10:00:00Z'), returned(Mar, 'an older reason', '2026-04-01T10:00:00Z'), returned(Mar, 'a reason of the copy', '2026-04-06T10:00:00Z', 9)],
      [Apr]: [{ ...returned(Apr, '', '2026-05-02T10:00:00Z'), action: 'Submit', fromState: 'Draft', toState: 'Submitted', reason: null }],
    },
  };
  const choose = async (month: number): Promise<void> => {
    const strip = await screen.findByTestId('document-month-strip');
    fireEvent.click(strip.querySelector(`[data-action-month="${String(month)}"]`) as HTMLElement);
  };

  it('два повернуті місяці: вибір у стрічці дає причину і «Відповісти» саме цього місяця, без нового запиту', async () => {
    show({ 1: 'Rejected', 3: 'Rejected', 4: 'Submitted' }, twoReturned);
    await choose(Mar);
    await waitFor(() => expect(reason()).toBe('«no permit»'));
    expect(screen.getByTestId('document-head-reply')).toBeTruthy();
    expect(screen.getByTestId('document-head-status').getAttribute('data-status')).toBe('Rejected');
    const asked = gets.filter((url) => url.includes('/workflow/history')).length;

    await choose(Jan);
    await waitFor(() => expect(reason()).toBe('«wrong meter»'));
    await choose(Apr); // поданий: причини й «Відповісти» немає
    await waitFor(() => expect(reason()).toBeNull());
    expect(screen.queryByTestId('document-head-reply')).toBeNull();
    await choose(May); // чернетка
    await waitFor(() => expect(screen.getByTestId('document-head-status').getAttribute('data-status')).toBe('Draft'));
    expect(reason()).toBeNull();

    expect(asked).toBe(1);
    expect(gets.filter((url) => url.includes('/workflow/history')).length).toBe(1);
  });

  it('місяць, чиї події не вмістилися в річну відповідь, питають окремо — причина не зникає', async () => {
    show({ 1: 'Rejected', 3: 'Rejected', 4: 'Submitted' }, { ...twoReturned, pushedOut: [Mar] });
    await choose(Mar);
    await waitFor(() => expect(reason()).toBe('«no permit»'));
    await choose(Jan);
    await waitFor(() => expect(reason()).toBe('«wrong meter»'));
  });

  // Огляд #1502, M1: «подія випала» — це про ЦЕЙ аркуш і ЦЕЙ стан, а не «за місяць немає нічого».
  const submitted = (month: number, at: string, sheetCode = 'S1'): Record<string, unknown> => ({
    ...returned(month, '', at), action: 'Submit', fromState: 'Draft', toState: 'Submitted', reason: null, sheetCode,
  });
  const historyAsked = (month: number): string[] => gets.filter((url) => url.includes('/workflow/history') && url.includes(`periodKey=${String(month)}`) && !url.includes('year=true'));

  it('M1 (а): події інших аркушів того ж місяця не заступають подію цього — місяць дочитується', async () => {
    show({ 1: 'Submitted', 3: 'Rejected' }, {
      state: 'Submitted', submit: { targetPeriodKey: null, periods: [] },
      history: { [Jan]: [submitted(Jan, '2026-02-01T10:00:00Z')], [Mar]: [submitted(Mar, '2026-04-07T10:00:00Z', 'S2'), returned(Mar, 'no permit', '2026-04-05T10:00:00Z')] },
      pushedOutOf: { [Mar]: 'S1' },
    });
    await choose(Mar);
    await waitFor(() => expect(reason()).toBe('«no permit»'));
    expect(historyAsked(Mar)).toHaveLength(1);
  });

  it('M1 (б): місяць повернули, поки відкрито інший — причина нова, а не стара; підказка стрічки теж', async () => {
    const months: Months = { 1: 'Rejected', 3: 'Submitted' };
    const history: Record<number, readonly unknown[]> = {
      [Jan]: [returned(Jan, 'wrong meter', '2026-02-03T10:00:00Z')],
      [Mar]: [submitted(Mar, '2026-04-04T10:00:00Z'), returned(Mar, 'the old reason', '2026-04-01T10:00:00Z')],
    };
    const { client } = show(months, { state: 'Rejected', submit: { targetPeriodKey: null, periods: [] }, history });
    await choose(Jan);
    await waitFor(() => expect(reason()).toBe('«wrong meter»'));
    const march = async (): Promise<string> => ((await screen.findByTestId('document-month-strip')).querySelector(`[data-action-month="${String(Mar)}"]`) as HTMLElement).title;
    const asked = gets.filter((url) => url.includes('/workflow/history')).length;

    // Опитування станів без змін — журнал не перечитують.
    await act(() => client.invalidateQueries({ queryKey: ['submission-target', 1] }));
    expect(gets.filter((url) => url.includes('/workflow/history')).length).toBe(asked);

    months[3] = 'Rejected';
    history[Mar] = [returned(Mar, 'the new reason', '2026-04-08T10:00:00Z'), ...(history[Mar] ?? [])];
    await act(() => client.invalidateQueries({ queryKey: ['submission-target', 1] }));
    await waitFor(async () => expect(await march()).toContain('«the new reason»'));
    await choose(Mar);
    await waitFor(() => expect(reason()).toBe('«the new reason»'));
    expect(document.body.textContent).not.toContain('the old reason');
  });

  it('M1 (в): місяць, відкритий для правок, чия подія випала з відповіді року будь-якої довжини, все одно має банер', async () => {
    const many = Array.from({ length: 3 }, (_, i) => submitted(Jan, `2026-06-01T10:${String(i % 60).padStart(2, '0')}:00Z`, 'S2'));
    const reopened = { ...returned(Mar, 'one more meter', '2026-04-05T10:00:00Z'), action: 'Reopen', fromState: 'Approved', toState: 'Draft' };
    show({ 1: 'Submitted', 3: 'Draft' }, {
      state: 'Submitted', submit: { targetPeriodKey: null, periods: [] },
      history: { [Jan]: [submitted(Jan, '2026-06-02T10:00:00Z'), ...many], [Mar]: [reopened] }, pushedOut: [Mar],
    });
    await choose(Mar);
    await waitFor(() => expect(reason()).toBe('«one more meter»'));
    expect(historyAsked(Mar)).toHaveLength(1);
  });

  it('підказка повернутого місяця в стрічці називає його причину; решта — без неї', async () => {
    show({ 1: 'Rejected', 3: 'Rejected', 4: 'Submitted' }, twoReturned);
    const button = async (month: number): Promise<HTMLElement> =>
      (await screen.findByTestId('document-month-strip')).querySelector(`[data-action-month="${String(month)}"]`) as HTMLElement;
    await waitFor(async () => expect((await button(Mar)).title).toContain('«no permit»'));
    expect((await button(Jan)).title).toContain('«wrong meter»');
    expect((await button(Mar)).getAttribute('aria-label')).toBe((await button(Mar)).title);
    expect((await button(Apr)).title).not.toContain('«');
  });

  it('посилання з переліку повернутих аркушів відкриває саме той місяць', async () => {
    show({ 1: 'Rejected', 3: 'Rejected', 4: 'Submitted' }, { ...twoReturned, decideMonth: Mar });
    await waitFor(() => expect(reason()).toBe('«no permit»'));
    expect(screen.getByTestId('document-head-month').getAttribute('data-period-key')).toBe(String(Mar));
  });

  it('«перераховано після подання» (позначка якоря) — лише коли банер про якір', async () => {
    show({ 4: 'Submitted' }, { recalculatedAfterSubmission: true });
    const banner = await screen.findByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-banner-period')).toBe(String(Apr));
    expect(document.querySelector('[data-warn="recalculatedAfterSubmit"]')).toBeNull();
  });

  it('«перераховано після подання» — є, коли поданий сам якір', async () => {
    show({ 1: 'Submitted' }, { state: 'Submitted', recalculatedAfterSubmission: true });
    const banner = await screen.findByTestId('document-sheet-banner');
    await waitFor(() => expect(banner.getAttribute('data-banner-period')).toBe(String(Jan)));
    // ✎ doc-head-a2 (вада 3): рядок CHECK із дією «Compare with submitted».
    const warn = await waitFor(() => {
      const row = document.querySelector<HTMLElement>('[data-warn="recalculatedAfterSubmit"]');
      expect(row).not.toBeNull();

      return row as HTMLElement;
    });
    expect(warn.getAttribute('data-tone')).toBe('check');
    expect(within(warn).getByTestId('document-head-warn-recalculatedAfterSubmit').textContent).toBe('⟦document.head.compareSubmitted⟧');
  });

  /** The card says it about the month the page stands on (January); the rest of the year has nothing to do with it. */
  const closedMark = (): Element | null => document.querySelector('[data-recalculated-after-input-closed]');

  it.each([
    ['submitted', { 4: 'Submitted' }, Apr],
    ['returned', { 4: 'Submitted', 5: 'Rejected' }, May],
    ['approved', { 3: 'Approved' }, Mar],
    ['still open for input', { 1: 'Approved' }, Feb],
  ] as const)('"recalculated after input closed" of the closed January is not said over another month: %s', async (_, months, chosen) => {
    show(months, { recalculatedAfterInputClosed: true });
    const strip = await screen.findByTestId('document-month-strip');
    fireEvent.click(strip.querySelector(`[data-action-month="${String(chosen)}"]`) as HTMLElement);
    await waitFor(() => expect(screen.getByTestId('document-head-month').getAttribute('data-period-key')).toBe(String(chosen)));
    expect(closedMark()).toBeNull();
  });

  it('"recalculated after input closed" is said when that closed month itself is on the screen, and in a document of one month', async () => {
    show({ 4: 'Submitted' }, { recalculatedAfterInputClosed: true });
    const strip = await screen.findByTestId('document-month-strip');
    fireEvent.click(strip.querySelector(`[data-action-month="${String(Jan)}"]`) as HTMLElement);
    await waitFor(() => expect(closedMark()).not.toBeNull());
    cleanup();

    show({}, { yearLayout: false, recalculatedAfterInputClosed: true });
    await waitFor(() => expect(closedMark()).not.toBeNull());
  });

  it.each([
    ['a number of the closed March itself', { periodKey: Mar, kind: 'month', causePeriodKey: null }, 'sheet.inputClosedMonth', 'March 2026'],
    ['only the total of the year, because of May', { periodKey: Mar, kind: 'yearTotal', causePeriodKey: May }, 'sheet.inputClosedYearTotal', 'May 2026'],
    ['only the total of the year, because of several months', { periodKey: Mar, kind: 'yearTotal', causePeriodKey: null }, 'sheet.inputClosedYearTotalOther', ''],
    ['an old entry without the kind', { periodKey: Mar, kind: null, causePeriodKey: null }, 'sheet.recalculatedAfterInputClosed', ''],
  ] as const)('a closed month that is not the first one has its mark over itself only: %s', async (_, mark, key, name) => {
    show({ 4: 'Submitted' }, { inputClosedMarks: [mark] });
    const strip = await screen.findByTestId('document-month-strip');
    const choose = (month: number): void => void fireEvent.click(strip.querySelector(`[data-action-month="${String(month)}"]`) as HTMLElement);
    choose(Mar);
    await waitFor(() => expect(closedMark()?.textContent).toContain(`⟦${key}`));
    expect(closedMark()?.textContent).toContain(name);
    choose(Feb);
    await waitFor(() => expect(closedMark()).toBeNull());
  });

  it('while the months are on their way nothing is said about the closed one', async () => {
    show({ 4: 'Submitted' }, { recalculatedAfterInputClosed: true, hold: new Promise<void>(() => undefined) });
    await screen.findByTestId('document-head');
    expect(closedMark()).toBeNull();
  });

  it('ширша причина (період закрито) важливіша за стан місяця', async () => {
    show({ 4: 'Submitted' }, { lock: 'periodClosed' });
    await approveButton('April 2026');

    expect(screen.queryByTestId('document-sheet-banner')).toBeNull();
    expect(document.querySelector('[data-document-lock="periodClosed"]')).not.toBeNull();
  });
});

describe('вибір місяця: ▾ і посилання «Review» (D-6)', () => {
  it('меню місяців: вибір перемикає ціль — кнопка без місяця, діє на травень, запит — травень', async () => {
    show({ 4: 'Submitted', 5: 'Submitted' });

    await approveButton('April 2026');
    await chooseMonth('May 2026');

    const mayApprove = await approveButton('May 2026');
    expect(mayApprove.getAttribute('data-period-key')).toBe(String(May));
    expect(mayApprove.textContent).toBe('⟦workflow.approve⟧');

    fireEvent.click(mayApprove);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));
    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(approvePosts()[0]?.body).toMatchObject({ periodKey: May });
  });

  it('посилання з `decide=202605` заздалегідь вибирає травень, хоча квітень теж чекає', async () => {
    show({ 4: 'Submitted', 5: 'Submitted' }, { decideMonth: May });

    const approve = await approveButton('May 2026');
    expect(approve.getAttribute('data-period-key')).toBe(String(May));
  });

  it('`decide` на місяць, що не чекає затвердження, ігнорується — найраніший поданий', async () => {
    show({ 4: 'Submitted', 5: 'Submitted' }, { decideMonth: 202606 });

    expect((await approveButton('April 2026')).getAttribute('data-period-key')).toBe(String(Apr));
  });
});

describe('`?decide` діє один раз (рецензія №9)', () => {
  it('щойно місяці відомі — сторінка прибирає параметр, а ціль лишається травнем', async () => {
    const consumed = vi.fn();
    show({ 4: 'Submitted', 5: 'Submitted' }, { decideMonth: May, onDecideConsumed: consumed });

    expect((await approveButton('May 2026')).getAttribute('data-period-key')).toBe(String(May));
    await waitFor(() => expect(consumed).toHaveBeenCalledTimes(1));
  });

  it('`decide` на чужий місяць теж прибирається', async () => {
    const consumed = vi.fn();
    show({ 4: 'Submitted' }, { decideMonth: 202606, onDecideConsumed: consumed });

    await approveButton('April 2026');
    await waitFor(() => expect(consumed).toHaveBeenCalledTimes(1));
  });

  it('зміна аркуша до застосування — параметр прибирається', async () => {
    let release = (): void => undefined;
    const hold = new Promise<void>((resolve) => {
      release = resolve;
    });
    const consumed = vi.fn();
    const shown = show({ 4: 'Submitted' }, { decideMonth: Apr, onDecideConsumed: consumed, hold });
    await screen.findByTestId('document-actions-pending');
    expect(consumed).not.toHaveBeenCalled();

    shown.rerender(43);
    await waitFor(() => expect(consumed).toHaveBeenCalled());
    release();
  });
});

describe('відмова 409 — стани місяців перечитуються (рецензія №10)', () => {
  it('Approve: 409 → `submission-target` запитується знову, відмова показана', async () => {
    show({ 4: 'Submitted' }, { postStatus: 409 });

    fireEvent.click(await approveButton('April 2026'));
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    const before = targetGets();
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));

    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    await waitFor(() => expect(targetGets()).toBeGreaterThan(before));
  });

  it('Recall: 409 → `submission-target` запитується знову', async () => {
    show({ 4: { status: 'Submitted', recall: true } }, { postStatus: 409 });

    await waitFor(() => expect(targetGets()).toBeGreaterThan(0));
    await openMore();
    fireEvent.click((await screen.findAllByTestId('document-recall'))[0] as HTMLElement);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'typo' } });
    const before = targetGets();
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.recall⟧$/ }));

    await waitFor(() => expect(posts.filter((p) => p.url.endsWith('/recall'))).toHaveLength(1));
    await waitFor(() => expect(targetGets()).toBeGreaterThan(before));
  });
});

describe('«Submit» і місяць джерела HSE400 (рецензія №11)', () => {
  const Submitter = { ...CurrentUser, grants: { 'Project:7': 'Submit' }, permissions: ['Document.View'] };

  it('місяць джерела для ЦІЛІ подання не затверджено — «Submit» недоступна з поясненням, клік нічого не відкриває', async () => {
    show(
      {},
      {
        user: Submitter,
        yearLayout: false,
        submit: {
          targetPeriodKey: Feb,
          periods: [
            { periodKey: Jan, state: 'Open', sheetStatus: 'Draft', submittable: false, unapprovedSourcePeriodKey: null },
            { periodKey: Feb, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: Feb },
          ],
        },
      },
    );

    const submit = await screen.findByTestId('document-submit');
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));
    expect(submit.getAttribute('aria-disabled')).toBe('true');
    expect(submit.getAttribute('data-blocked')).toBe('true');
    // Опис для читача — причина (підказка `Hint` описує кнопку завжди).
    // ✎ doc-head-a2: опис може посилатися й на видиму причину поруч — збираємо текст усіх вузлів опису.
    const describedBy = (submit.getAttribute('aria-describedby') ?? '').split(' ');
    expect(describedBy.map((id) => document.getElementById(id)?.textContent ?? '').join(' ')).toContain(
      'workflow.submitSourceNotApproved (period=February 2026, source=February 2026)',
    );

    fireEvent.click(submit);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('незатверджене джерело ІНШОГО періоду (не цілі) подання не блокує', async () => {
    show(
      {},
      {
        user: Submitter,
        yearLayout: false,
        submit: {
          targetPeriodKey: Feb,
          periods: [
            { periodKey: Feb, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: null },
            { periodKey: Mar, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: Mar },
          ],
        },
      },
    );

    const submit = await screen.findByTestId('document-submit');
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));
    expect(submit.getAttribute('aria-disabled')).toBeNull();
    fireEvent.click(submit);
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });
});

describe('«Approve» і місяць джерела HSE400 (борг координатора)', () => {
  const describedText = (element: HTMLElement): string =>
    (element.getAttribute('aria-describedby') ?? '')
      .split(' ')
      .map((id) => document.getElementById(id)?.textContent ?? '')
      .join(' ');

  it('річний документ: джерело місяця-цілі не затверджено — «Approve» недоступна з поясненням, «Reject» доступна', async () => {
    show({ 4: { status: 'Submitted', decide: true, source: Apr }, 5: 'Submitted' });

    const approve = await approveButton('April 2026');
    await waitFor(() => expect(approve.getAttribute('aria-disabled')).toBe('true'));
    expect(approve.getAttribute('data-blocked')).toBe('true');
    expect(describedText(approve)).toContain('workflow.approveSourceNotApproved (period=April 2026, source=April 2026)');

    fireEvent.click(approve);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByRole('dialog')).toBeNull();

    // Відхилення ворота не стосуються.
    const reject = await rejectButton('April 2026');
    expect(reject.getAttribute('aria-disabled')).toBeNull();
    fireEvent.click(reject);
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });

  it('J17: a source of quarters is named by its quarter: for a month of the year sheet, for the page and for Submit', async () => {
    show({ 4: { status: 'Submitted', decide: true, source: Feb, sourceKind: 'Quarterly' } });
    const month = await approveButton('April 2026');
    await waitFor(() => expect(describedText(month)).toContain('workflow.approveSourceNotApproved (period=April 2026, source=⟦periods.quarterOf (quarter=2, year=2026)⟧)'));
    cleanup();

    const target = { periodKey: Jan, state: 'Open', sheetStatus: 'Submitted', submittable: false, unapprovedSourcePeriodKey: null };
    show(
      {},
      {
        state: 'Submitted',
        yearLayout: false,
        submit: { targetPeriodKey: null, anchorUnapprovedSourcePeriodKey: Jan, anchorUnapprovedSourcePeriodKind: 'Quarterly', periods: [target] },
      },
    );
    const page = await screen.findByRole('button', { name: '⟦workflow.approvePeriod (period=January 2026)⟧' });
    await waitFor(() => expect(describedText(page)).toContain('workflow.approveSourceNotApproved (period=January 2026, source=⟦periods.quarterOf (quarter=1, year=2026)⟧)'));
    cleanup();

    show(
      {},
      {
        user: { ...CurrentUser, grants: { 'Project:7': 'Submit' }, permissions: ['Document.View'] },
        yearLayout: false,
        submit: {
          targetPeriodKey: Feb,
          periods: [
            {
              periodKey: Feb, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: Jan,
              unapprovedSourcePeriodKind: 'Quarterly',
            },
          ],
        },
      },
    );
    const submit = await screen.findByTestId('document-submit');
    await waitFor(() => expect(describedText(submit)).toContain('workflow.submitSourceNotApproved (period=February 2026, source=⟦periods.quarterOf (quarter=1, year=2026)⟧)'));
  });

  it('річний документ: інший місяць-ціль (джерело затверджене) — «Approve» знову доступна', async () => {
    show({ 4: { status: 'Submitted', decide: true, source: Apr }, 5: 'Submitted' });

    await approveButton('April 2026');
    await chooseMonth('May 2026');

    const may = await approveButton('May 2026');
    expect(may.getAttribute('aria-disabled')).toBeNull();
    fireEvent.click(may);
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });

  it('звичайний документ: джерело періоду сторінки (і закритого) не затверджено — «Approve» недоступна', async () => {
    show(
      {},
      {
        state: 'Submitted',
        yearLayout: false,
        submit: {
          // L2: період сторінки ЗАКРИТИЙ — серед відкритих `periods[]` його немає; ворота несе окреме поле.
          targetPeriodKey: null,
          periods: [],
          anchorUnapprovedSourcePeriodKey: Jan,
        },
      },
    );

    const approve = await screen.findByRole('button', { name: '⟦workflow.approvePeriod (period=January 2026)⟧' });
    await waitFor(() => expect(approve.getAttribute('aria-disabled')).toBe('true'));
    expect(describedText(approve)).toContain('workflow.approveSourceNotApproved (period=January 2026, source=January 2026)');
    expect(screen.getByRole('button', { name: '⟦workflow.rejectPeriod (period=January 2026)⟧' }).getAttribute('aria-disabled')).toBeNull();
  });

  it('звичайний документ: незатверджене джерело ІНШОГО періоду затвердження не блокує', async () => {
    show(
      {},
      {
        state: 'Submitted',
        yearLayout: false,
        submit: {
          targetPeriodKey: Feb,
          periods: [
            { periodKey: Jan, state: 'Open', sheetStatus: 'Submitted', submittable: false, unapprovedSourcePeriodKey: null },
            { periodKey: Feb, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: Feb },
          ],
        },
      },
    );

    const approve = await screen.findByRole('button', { name: '⟦workflow.approvePeriod (period=January 2026)⟧' });
    await waitFor(() => expect(gets.some((u) => u.includes('/submission-target'))).toBe(true));
    expect(approve.getAttribute('aria-disabled')).toBeNull();
    fireEvent.click(approve);
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });
});

describe('«Reject» над місяцем закритого періоду (UX)', () => {
  const open = (key: number): unknown => ({ periodKey: key, state: 'Open', sheetStatus: 'Submitted', submittable: false });

  it('закритий місяць: діалог відхилення попереджає, що період треба буде відкрити; відкритий — без примітки', async () => {
    show(
      { 4: 'Submitted', 5: 'Submitted' },
      // Квітень серед відкритих періодів, травня немає — він закритий.
      { submit: { targetPeriodKey: null, periods: [open(Apr)] } },
    );

    fireEvent.click(await rejectButton('April 2026'));
    const aprDialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(aprDialog.textContent).not.toContain('workflow.rejectClosedPeriodNote');
    fireEvent.click(within(aprDialog).getByRole('button', { name: /^⟦common\.cancel⟧$|cancel/i }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    await chooseMonth('May 2026');
    fireEvent.click(await rejectButton('May 2026'));
    const mayDialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(mayDialog.textContent).toContain('workflow.rejectClosedPeriodNote (period=May 2026)');
    // Відхилення — як завжди: причина й запит за травнем.
    fireEvent.change(within(mayDialog).getByRole('textbox'), { target: { value: 'wrong' } });
    fireEvent.click(within(mayDialog).getByRole('button', { name: /^⟦workflow\.reject⟧$/ }));
    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(approvePosts()[0]?.body).toMatchObject({ periodKey: May, approved: false });
  });
});

describe('панель дій: спершу місяць, потім його дії (P-1204-ACTION-BAR-A)', () => {
  const Jun = 202606;
  // Випадок людини: січень–лютий затверджено, березень–травень подано, червень — чернетка; роль — погоджувач і редактор.
  const humanCase: Months = { 1: 'Approved', 2: 'Approved', 3: 'Submitted', 4: 'Submitted', 5: 'Submitted', 6: 'Draft' };
  const humanOptions: MockOptions = {
    submit: { targetPeriodKey: Jun, periods: [{ periodKey: Jun, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: null }] },
  };
  const actionTexts = (): string[] =>
    [...screen.getByTestId('document-actions').querySelectorAll('button')].map((button) => button.textContent ?? '');
  const primaries = (): number =>
    screen.getByTestId('document-actions').querySelectorAll('button[data-variant="filled"]').length;

  it('AC-0: один вибір місяця; за замовчуванням — найстаріший, що чекає МОЄЇ дії; кнопки без місяця; одна головна', async () => {
    show(humanCase, humanOptions);

    // Березень: Approve (головна) + Reject; ні подання червня, ні повернення січня.
    await approveButton('March 2026');
    expect(selectedMonth()).toBe(String(Mar));
    await rejectButton('March 2026');
    expect(screen.queryByTestId('document-submit')).toBeNull();
    expect(screen.queryByTestId('document-reopen')).toBeNull();
    expect(screen.getAllByTestId('document-month-strip')).toHaveLength(1);

    // Жодна кнопка дії не називає місяць; ні ▾-вибірників подання/рішення.
    expect(actionTexts().some((text) => text.includes('period='))).toBe(false);
    expect(screen.queryByTestId('approve-period-pick')).toBeNull();
    expect(screen.queryByTestId('submit-period-pick')).toBeNull();
    // Рівно одна головна дія.
    expect(primaries()).toBe(1);
    expect(screen.getByTestId('document-approve').getAttribute('data-variant')).toBe('filled');
  });

  it('AC-1: червень (чернетка) — лише Validate і Submit; січень (затверджено) — лише Return for edits', async () => {
    show(humanCase, humanOptions);
    await approveButton('March 2026');

    await chooseMonth('June 2026');
    const submit = await actionButton('document-submit', 'June 2026');
    expect(submit.textContent).toBe('⟦document.submit⟧');
    expect(screen.queryByTestId('document-approve')).toBeNull();
    expect(screen.queryByTestId('document-reject')).toBeNull();
    expect(screen.queryByTestId('document-reopen')).toBeNull();
    expect(actionTexts()).toContain('⟦document.validate⟧');
    expect(primaries()).toBe(1);

    await chooseMonth('January 2026');
    await reopenButton('January 2026');
    expect(screen.queryByTestId('document-approve')).toBeNull();
    expect(screen.queryByTestId('document-submit')).toBeNull();
    expect(primaries()).toBe(0);
  });

  it('AC-2: кожен місяць у смужці зі СТАНОМ текстом (aria-label)', async () => {
    show(humanCase, humanOptions);
    await approveButton('March 2026');

    const expected: Record<string, string> = {
      [String(Jan)]: 'Approved',
      [String(Feb)]: 'Approved',
      [String(Mar)]: 'Submitted',
      [String(Apr)]: 'Submitted',
      [String(May)]: 'Submitted',
      [String(Jun)]: 'Draft',
    };
    for (const [key, status] of Object.entries(expected)) {
      const item = await waitFor(() => {
        const found = document.querySelector<HTMLElement>(`[data-action-month="${key}"]`);
        expect(found).not.toBeNull();

        return found as HTMLElement;
      });
      // ✎ doc-head-a2: слово стану — той самий набір, що на смузі переліку документів (`stripCellLabel`).
      const word = { Approved: 'approved', Submitted: 'submitted', Draft: 'open' }[status];
      expect(item.getAttribute('aria-label')).toMatch(new RegExp(`(status\.sheet\.${status}|documents\.strip\.${String(word)})`));
    }
  });
});

describe('звичайний документ без розкладки «рік»', () => {
  // F83: «Submit» named the month, «Approve» and its dialog ("Approve this sheet?") did not.
  it('F83: «Approve» і діалог називають місяць сторінки, без ▾; запит — за періодом сторінки', async () => {
    show({ 4: 'Submitted' }, { state: 'Submitted', lock: 'sheetSubmitted', yearLayout: false });

    const approve = await screen.findByTestId('document-approve');
    expect(approve.textContent).toBe('⟦workflow.approvePeriod (period=January 2026)⟧');
    expect(approve.getAttribute('data-period-key')).toBe(String(Jan));
    // No room in the head (`useHeadFit`): the month is not painted, the whole label is in the hint.
    expect(approve.querySelector('[data-short="⟦workflow.approve⟧"]')?.getAttribute('title')).toBe(approve.textContent);
    expect(screen.queryByRole('button', { name: '⟦workflow.pickApprovePeriod⟧' })).toBeNull();

    fireEvent.click(approve);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText('⟦workflow.approvePeriodTitle (period=January 2026)⟧')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));

    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(approvePosts()[0]?.body).toMatchObject({ periodKey: Jan });
    // ✎ doc-head-a2: банер — чип стану без речення посібника (вада «пояснення там, де досить кнопки»).
    expect((await screen.findByTestId('document-sheet-banner')).getAttribute('data-sheet-state-chip')).toBe('Submitted');
  });

  it('F83: "Return for edits" and its dialog name the month of the page, as "Approve" beside it', async () => {
    show({ 4: 'Submitted' }, { state: 'Submitted', lock: 'sheetSubmitted', yearLayout: false });

    const reject = await screen.findByTestId('document-reject');
    expect(reject.textContent).toBe('⟦workflow.rejectPeriod (period=January 2026)⟧');
    expect(reject.getAttribute('data-period-key')).toBe(String(Jan));
    expect(reject.querySelector('[data-short="⟦workflow.reject⟧"]')?.getAttribute('title')).toBe(reject.textContent);

    fireEvent.click(reject);
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText('⟦workflow.rejectPeriodTitle (period=January 2026)⟧')).toBeTruthy();
  });
});

// ── Заголовок місячної колонки: підсвітка цілі й позначка-кнопка ──────────────────────────────

function column(code: string, header: string): ColumnDto {
  return {
    id: 1,
    code,
    header,
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
  } as ColumnDto;
}

const headerSlice = {
  tableInstanceId: 1,
  periodKey: Jan,
  columns: Object.values(Codes).map((code) => column(code, code)),
  rows: [{ rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false }],
  cellPermissions: {},
  cellConfirmations: {},
} as unknown as TableSliceDto;

/** Заголовки місячних колонок так, як їх збирає сітка, зі справжнім сховищем цілі (`useDecisionView`). */
function Headers({ months }: { readonly months: Months }): JSX.Element {
  const view = useDecisionView(1, 42);
  const marked = new Map<string, 'Submitted' | 'Approved'>();
  const periodOf = new Map<string, { periodKey: number }>();
  for (const [month, code] of Object.entries(Codes)) {
    periodOf.set(code, { periodKey: 202600 + Number(month) });
    const status = specOf(months[Number(month)]).status;
    if (status === 'Submitted' || status === 'Approved') marked.set(code, status);
  }

  const columns = gridColumns(
    headerSlice,
    false,
    NoLocalFlags,
    {},
    { blocked: new Map(), warning: new Map() },
    new Map(),
    new Map(),
    new Map(),
    new Set(),
    null,
    null,
    new Set(),
    new Map(),
    marked,
    new Map(),
    new Map(),
    Table,
    { view, periodOf, choose: (month, kind) => pickDecisionMonth(1, 42, month, kind) },
  );

  // Мінімальний `h` для React: `class` → `className`, обробники лишаються.
  const h = (tag: string, props: Record<string, unknown> | null, children?: unknown): JSX.Element => {
    const { class: className, ...rest } = props ?? {};
    const kids = (Array.isArray(children) ? children : children === undefined ? [] : [children]) as ReactNode[];

    return createElement(tag, { ...rest, className }, ...kids);
  };

  return (
    <div>
      {columns.map((c) => {
        const template = c.columnTemplate as unknown as ((create: typeof h) => JSX.Element) | undefined;
        const props = (c.columnProperties as unknown as (() => Record<string, unknown>) | undefined)?.() ?? {};

        return (
          <div
            key={String(c.prop)}
            data-col={String(c.prop)}
            data-decision-target={props['data-decision-target'] as string | undefined}
            className={String(props['class'] ?? '')}
          >
            {template === undefined ? String(c.name) : template(h)}
          </div>
        );
      })}
    </div>
  );
}

describe('заголовок місячної колонки (D-6)', () => {
  const months: Months = { 4: 'Submitted', 5: 'Submitted' };
  const col = (code: string): HTMLElement => document.querySelector<HTMLElement>(`[data-col="${code}"]`) as HTMLElement;
  const chip = (code: string, month: string): HTMLElement =>
    within(col(code)).getByRole('button', { name: new RegExp(`period=${month}`) });

  it('колонка-ціль підсвічена; позначка доступного місяця — кнопка з назвою; чернетка — без кнопки', async () => {
    show(months, { extra: <Headers months={months} /> });
    await approveButton('April 2026');

    await waitFor(() => expect(col('APR').className).toContain('ecr-header-decision-target'));
    expect(col('APR').getAttribute('data-decision-target')).toBe('decide');
    expect(col('MAY').className).not.toContain('ecr-header-decision-target');
    expect(col('JAN').className).not.toContain('ecr-header-decision-target');

    // Кнопка з доступною назвою — на поданих місяцях; на січні (чернетка) позначки немає зовсім.
    expect(chip('APR', 'April 2026').getAttribute('aria-pressed')).toBe('true');
    expect(chip('MAY', 'May 2026').getAttribute('aria-pressed')).toBe('false');
    expect(within(col('JAN')).queryByRole('button')).toBeNull();
  });

  it('доступна назва позначки починається з видимого стану (WCAG 2.5.3)', async () => {
    show(months, { extra: <Headers months={months} /> });
    await approveButton('April 2026');

    const apr = await waitFor(() => chip('APR', 'April 2026'));
    const visible = apr.textContent ?? '';
    expect(visible.length).toBeGreaterThan(0);
    const name = apr.getAttribute('aria-label') ?? '';
    expect(name).toContain('grid.monthMakeDecision');
    expect(name).toContain(`status=${visible}`);
  });

  it('місяць, який людина не може вирішувати, — текст, не кнопка', async () => {
    const mixed: Months = { 4: { status: 'Submitted', decide: false }, 5: 'Submitted' };
    show(mixed, { extra: <Headers months={mixed} /> });
    await approveButton('May 2026');

    await waitFor(() => expect(chip('MAY', 'May 2026').getAttribute('aria-pressed')).toBe('true'));
    expect(within(col('APR')).queryByRole('button')).toBeNull();
    expect(col('APR').querySelector('[data-month-status="Submitted"]')).not.toBeNull();
  });

  it('клік по позначці травня робить травень ціллю: кнопка Approve, підсвітка й діалог — травень', async () => {
    show(months, { extra: <Headers months={months} /> });
    await approveButton('April 2026');

    fireEvent.click(await waitFor(() => chip('MAY', 'May 2026')));

    const approve = await approveButton('May 2026');
    expect(approve.getAttribute('data-period-key')).toBe(String(May));
    await waitFor(() => expect(col('MAY').className).toContain('ecr-header-decision-target'));
    expect(col('APR').className).not.toContain('ecr-header-decision-target');

    fireEvent.click(approve);
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    expect(within(dialog).getByText(/workflow\.approvePeriodTitle \(period=May 2026\)/)).toBeTruthy();
  });

  it('клавіатура: Enter і Space на сфокусованій позначці теж задають ціль; фокус лишається на ТІЙ САМІЙ позначці', async () => {
    const user = userEvent.setup();
    show(months, { extra: <Headers months={months} /> });
    await approveButton('April 2026');

    // Enter → травень; фокус — на тому самому елементі (без миготіння кнопка → текст → кнопка).
    const may = await waitFor(() => chip('MAY', 'May 2026'));
    may.focus();
    await user.keyboard('{Enter}');
    expect((await approveButton('May 2026')).getAttribute('data-period-key')).toBe(String(May));
    await waitFor(() => expect(may.getAttribute('aria-pressed')).toBe('true'));
    expect(may.isConnected).toBe(true);
    expect(document.activeElement).toBe(may);

    // Space → назад на квітень.
    const apr = chip('APR', 'April 2026');
    apr.focus();
    expect(document.activeElement).toBe(apr);
    await user.keyboard(' ');
    expect((await approveButton('April 2026')).getAttribute('data-period-key')).toBe(String(Apr));
    await waitFor(() => expect(apr.getAttribute('aria-pressed')).toBe('true'));
    expect(document.activeElement).toBe(apr);
  });

  it('затверджений місяць: позначка задає ціль «Return for edits» — свій вигляд і `aria-pressed` (рецензія №7)', async () => {
    const approved: Months = { 3: 'Approved', 5: 'Approved' };
    show(approved, { extra: <Headers months={approved} /> });
    await reopenButton('March 2026');

    await waitFor(() => expect(col('MAR').className).toContain('ecr-header-return-target'));
    expect(col('MAR').getAttribute('data-decision-target')).toBe('return');
    const mayChip = within(col('MAY')).getByRole('button', { name: /grid\.monthMakeReturn .*period=May 2026/ });
    expect(mayChip.getAttribute('aria-pressed')).toBe('false');

    fireEvent.click(mayChip);
    expect(
      (await reopenButton('May 2026')).getAttribute('data-period-key'),
    ).toBe(String(May));
    await waitFor(() => expect(mayChip.getAttribute('aria-pressed')).toBe('true'));
    expect(col('MAY').className).toContain('ecr-header-return-target');
    expect(col('MAR').className).not.toContain('ecr-header-return-target');
  });
});

/**
 * ✎ doc-header-redesign (макет v5, людина 09.12): шапка — «<Month YYYY>» + чип стану, смужка 12 місяців замість меню
 * «Month: …», блок дій сталої ширини, рядок «Next step» сталої висоти; дії — ті самі, що дає модель (без нових).
 */
describe('шапка документа за макетом A″ (doc-head-a2)', () => {
  const Jun = 202606;
  const Owner = { ...CurrentUser, grants: { 'Project:7': 'Write' }, permissions: ['Document.View'], userName: 'owner' };
  const draftOpen = (keys: readonly number[]) => ({
    targetPeriodKey: keys[0] ?? null,
    periods: keys.map((periodKey) => ({ periodKey, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: null })),
  });
  const head = () => ({
    month: screen.getByTestId('document-head-month').textContent,
    chip: screen.getByTestId('document-head-status').getAttribute('data-status'),
    role: screen.queryByTestId('document-head-role')?.getAttribute('data-role-line') ?? null,
  });
  const allMonths: Months = { 1: 'Approved', 2: 'Submitted', 3: 'Rejected', 4: 'Draft', 5: 'Draft', 6: 'Draft' };

  const Panel = {};
  afterEach(() => publishRequiredHeader(null, Panel));

  it('AC-1: смуга місяців без легенди і без «Next step»; чип і клітинка вибраного місяця — одна палітра; блок дій сталий', async () => {
    show(allMonths, { submit: draftOpen([Mar, Apr, May, Jun]) });
    await approveButton('February 2026');

    expect(screen.queryByTestId('document-month-picker')).toBeNull();
    expect(screen.queryByTestId('document-month-legend')).toBeNull();
    // ⛔ Вада 5 (A′): рядок «Your decision / Next step» прибрано — дію кажуть кнопки.
    expect(screen.queryByTestId('document-next-step')).toBeNull();
    expect(screen.queryByTestId('document-idle-note')).toBeNull();
    const pressed = screen.getByTestId('document-month-strip').querySelector('[aria-pressed="true"]');
    expect(pressed?.getAttribute('data-action-month')).toBe(String(Feb));
    expect(screen.getByTestId('document-head-status').getAttribute('data-cell')).toBe(pressed?.getAttribute('data-cell'));
    expect(head()).toMatchObject({ month: 'February 2026', chip: 'Submitted' });
    const block = screen.getByTestId('document-actions');
    expect(block.className).toContain('ecr-doc-actions--fixed');
    await chooseMonth('June 2026');
    await actionButton('document-submit', 'June 2026');
    expect(screen.getByTestId('document-actions')).toBe(block);
  });

  it('вада 7: погоджувач — Submitted: Approve + Return; Approved: «You can return this month»; Draft/Returned без дій — без «read-only»', async () => {
    show(allMonths, { submit: { targetPeriodKey: null, periods: [] } });

    await approveButton('February 2026');
    expect((await rejectButton('February 2026')).textContent).toBe('⟦workflow.reject⟧');
    expect(head()).toMatchObject({ chip: 'Submitted', role: null });

    await chooseMonth('January 2026');
    expect((await reopenButton('January 2026')).textContent).toBe('⟦workflow.reopen⟧');
    await waitFor(() => expect(head()).toMatchObject({ chip: 'Approved', role: 'canReturn' }));
    expect(screen.queryByTestId('document-approve')).toBeNull();

    await chooseMonth('April 2026');
    await waitFor(() => expect(head()).toMatchObject({ chip: 'Draft', role: null }));
    expect(screen.queryByTestId('document-submit')).toBeNull();
    expect(screen.queryByTestId('document-reopen')).toBeNull();
    expect(document.body.textContent).not.toMatch(/read-?only/i);
  });

  it('вада 7: власник — Submitted: «View only — waiting for approver»; Approved без права повернути: «View only — approved»', async () => {
    const ownerMonths: Months = {
      1: { status: 'Approved' },
      2: { status: 'Submitted' },
      3: { status: 'Rejected' },
      4: { status: 'Draft' },
      5: { status: 'Draft' },
      6: { status: 'Draft' },
    };
    show(ownerMonths, { user: Owner, submit: draftOpen([Mar, Apr, May, Jun]) });

    const submit = await actionButton('document-submit', 'March 2026');
    expect(submit.textContent).toBe('⟦document.submit⟧');
    expect(head()).toMatchObject({ chip: 'Rejected', role: null });

    await chooseMonth('February 2026');
    await waitFor(() => expect(head()).toMatchObject({ chip: 'Submitted', role: 'viewSubmitted' }));
    expect(screen.queryByTestId('document-approve')).toBeNull();

    await chooseMonth('January 2026');
    await waitFor(() => expect(head()).toMatchObject({ chip: 'Approved', role: 'viewApproved' }));
    expect(screen.getByTestId('document-head-role').textContent).toBe('⟦document.head.role.viewApproved⟧');
  });

  it('«хто · коли» — лише з журналу переходів вибраного місяця; журналу немає — без імені й дати', async () => {
    show(allMonths, {
      submit: { targetPeriodKey: null, periods: [] },
      history: {
        [Feb]: [
          { sheetCode: 'S1', sheetCopyId: null, action: 'Submit', fromState: 'Draft', toState: 'Submitted', at: '2026-03-02T10:00:00Z', byDisplayName: 'Ivan P.', reason: null },
        ],
      },
    });
    await approveButton('February 2026');
    await waitFor(() => expect(screen.getByTestId('document-sheet-banner').textContent).toContain('name=Ivan P.'));
    expect(screen.getByTestId('document-sheet-banner').textContent).toContain('document.head.whoWhen');

    await chooseMonth('January 2026');
    await waitFor(() => expect(screen.getByTestId('document-sheet-banner').getAttribute('data-sheet-state-chip')).toBe('Approved'));
    expect(screen.getByTestId('document-sheet-banner').textContent).not.toContain('Ivan P.');
  });

  it('вада 4: місяці, що чекають, позначені в смузі; «Next waiting ›» вибирає наступний місяць', async () => {
    show({ 2: 'Submitted', 4: 'Submitted' }, { submit: { targetPeriodKey: null, periods: [] } });
    await approveButton('February 2026');

    expect(screen.queryByTestId('document-head-waiting')).toBeNull();
    expect(waitingMonths()).toEqual([String(Feb), String(Apr)]);
    fireEvent.click(within(screen.getByTestId('document-month-strip')).getByTestId('document-head-next-waiting'));
    await approveButton('April 2026');
    expect(selectedMonth()).toBe(String(Apr));
  });

  it('вада 4: після «Approve» відкривається наступний місяць, що чекає, і підсумок «<Mon> approved. Opened next…»', async () => {
    const months: Record<number, string> = { 2: 'Submitted', 4: 'Submitted' };
    show(months, { submit: { targetPeriodKey: null, periods: [] } });

    fireEvent.click(await approveButton('February 2026'));
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    months[2] = 'Approved';
    fireEvent.click(within(dialog).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));

    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    const result = await screen.findByTestId('document-head-result');
    expect(result.textContent).toContain('document.head.approvedNext (month=February 2026, next=April 2026)');
    await approveButton('April 2026');
    expect(selectedMonth()).toBe(String(Apr));
  });

  it('огляд L: підсумок рішення — «Return for edits» лише тому, хто може повернути; зміна місяця прибирає підсумок', async () => {
    const months: Record<number, string | MonthSpec> = { 2: 'Submitted', 4: 'Submitted' };
    show(months, { submit: { targetPeriodKey: null, periods: [] } });

    fireEvent.click(await approveButton('February 2026'));
    months[2] = 'Approved';
    fireEvent.click(within(await changesAreRead(await screen.findByRole('dialog'))).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));
    await screen.findByTestId('document-head-result');
    await waitFor(() => expect(screen.queryByTestId('document-head-undo-hint')).not.toBeNull());

    // Будь-яка зміна місяця (смуга, маркер колонки, `?decide`) — підсумок зникає.
    await chooseMonth('February 2026');
    await waitFor(() => expect(screen.queryByTestId('document-head-result')).toBeNull());
  });

  it('огляд L: без права повернути затверджений місяць — підсумок без підказки про повернення', async () => {
    const months: Record<number, string | MonthSpec> = { 2: 'Submitted', 4: 'Submitted' };
    show(months, { submit: { targetPeriodKey: null, periods: [] } });

    fireEvent.click(await approveButton('February 2026'));
    months[2] = { status: 'Approved', ret: false };
    fireEvent.click(within(await changesAreRead(await screen.findByRole('dialog'))).getByRole('button', { name: /^⟦workflow\.approve⟧$/ }));
    await screen.findByTestId('document-head-result');
    await waitFor(() => expect(approvePosts()).toHaveLength(1));
    expect(screen.queryByTestId('document-head-undo-hint')).toBeNull();
  });

  it('огляд L: раніший неподаний місяць відкритий — CHECK з дією «Submit January 2026 first»; замкнений — CHECK без дії', async () => {
    const Owner2 = { ...CurrentUser, grants: { 'Project:7': 'Write' }, permissions: ['Document.View'], userName: 'owner' };
    const options = (janState: string) => ({
      user: Owner2,
      submit: draftOpen([Jan, Feb]),
      periods: [
        { periodKey: Jan, state: janState, graceEndsAt: null, endsAt: null },
        { periodKey: Feb, state: 'Open', graceEndsAt: null, endsAt: null },
      ],
    });

    show({}, options('Open'));
    await chooseMonth('February 2026');
    await screen.findByTestId('submit-earlier-period');
    expect(screen.getByTestId('document-head-warn-earlierPeriod').textContent).toContain('document.head.submitEarlierFirst');
    cleanup();

    show({}, options('Closed'));
    await chooseMonth('February 2026');
    const text = await screen.findByTestId('submit-earlier-period');
    expect(text.textContent).toContain('workflow.submitEarlierPeriod');
    expect(screen.queryByTestId('document-head-warn-earlierPeriod')).toBeNull();
  });

  it('вада 8: біля «Approve» немає ▾ (ні річна, ні звичайна розкладка)', async () => {
    show({ 2: 'Submitted', 4: 'Submitted' });
    await approveButton('February 2026');
    expect(screen.queryByRole('button', { name: '⟦workflow.pickApprovePeriod⟧' })).toBeNull();
    expect(screen.queryByTestId('submit-period-pick')).toBeNull();
  });

  it('вада 2: порожні обов\'язкові поля шапки — «Submit» недоступна, поруч «Fill required fields (2)», клік відкриває шапку', async () => {
    const reveal = vi.fn();
    show({}, { user: Owner, yearLayout: false, submit: draftOpen([Jan]) });
    act(() => publishRequiredHeader({ missing: 2, reveal }, Panel));

    const submit = await actionButton('document-submit', 'January 2026');
    await waitFor(() => expect(submit.getAttribute('data-blocked-by')).toBe('requiredHeader'));
    expect(submit.getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(submit);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByRole('dialog')).toBeNull();

    const link = screen.getByTestId('document-head-fill-required');
    expect(link.textContent).toBe('⟦document.head.fillRequired (count=2)⟧');
    fireEvent.click(link);
    expect(reveal).toHaveBeenCalledTimes(1);

    // Поля заповнено (сигнал знято) — кнопка знову доступна, посилання немає.
    act(() => publishRequiredHeader(null, Panel));
    await waitFor(() => expect(submit.getAttribute('aria-disabled')).toBeNull());
    expect(screen.queryByTestId('document-head-fill-required')).toBeNull();
  });

  it('вада 6: «Due <дата>» з календаря — лише поки місяць треба подати; ≤ 2 дні — термінове', async () => {
    const soon = new Date(Date.now() + 36 * 3600 * 1000).toISOString();
    show({}, {
      user: Owner,
      yearLayout: false,
      submit: draftOpen([Jan]),
      periods: [{ periodKey: Jan, state: 'Open', graceEndsAt: soon, endsAt: soon }],
    });
    await actionButton('document-submit', 'January 2026');
    const due = await screen.findByTestId('document-head-due');
    expect(due.getAttribute('data-urgent')).toBe('true');
  });

  it('вада 6: календаря немає — терміну немає (не вигадуємо)', async () => {
    show({}, { user: Owner, yearLayout: false, submit: draftOpen([Jan]) });
    await actionButton('document-submit', 'January 2026');
    expect(screen.queryByTestId('document-head-due')).toBeNull();
  });
});

/** ✎ ux-head-waiting-in-strip: рядка «Waiting for you» немає — місяці, що чекають цю людину, позначені в самій смузі. */
describe.each([
  {
    name: 'погоджувач (випадок людини: березень–травень подано)',
    months: { 1: 'Approved', 2: 'Approved', 3: 'Submitted', 4: 'Submitted', 5: 'Submitted', 6: 'Draft' } as Months,
    options: { submit: { targetPeriodKey: null, periods: [] } } as ShowOptions,
    kind: 'decide',
    expected: [Mar, Apr, May],
  },
  {
    name: 'погоджувач, інший розподіл (лютий і червень)',
    months: { 2: 'Submitted', 6: 'Submitted' } as Months,
    options: { submit: { targetPeriodKey: null, periods: [] } } as ShowOptions,
    kind: 'decide',
    expected: [Feb, 202606],
  },
  {
    name: 'погоджувач, що й подає (e2e-admin): лише подані місяці, чернетки не позначені',
    months: { 1: 'Approved', 2: 'Submitted', 3: { status: 'Draft', decide: false }, 4: { status: 'Draft', decide: false }, 5: 'Submitted' } as Months,
    options: {
      submit: {
        targetPeriodKey: Mar,
        periods: [Mar, Apr].map((key) => ({ periodKey: key, state: 'Open', sheetStatus: 'Draft', submittable: true })),
      },
    } as ShowOptions,
    kind: 'decide',
    expected: [Feb, May],
  },
  {
    name: 'виконавець: місяці «треба подати»',
    months: { 1: 'Approved', 2: { status: 'Draft', decide: false }, 3: { status: 'Draft', decide: false } } as Months,
    options: {
      user: { ...CurrentUser, grants: { 'Project:7': 'Submit' }, permissions: ['Document.View'] },
      submit: {
        targetPeriodKey: Feb,
        periods: [Feb, Mar].map((key) => ({ periodKey: key, state: 'Open', sheetStatus: 'Draft', submittable: true })),
      },
    } as ShowOptions,
    kind: 'submit',
    expected: [Feb, Mar],
  },
])('мітка «чекає на вас» у смузі: $name', ({ months, options, kind, expected }) => {
  it('рядка немає; позначені саме ці місяці, з title/aria; одна «Next waiting ›» у смузі', async () => {
    show(months, options);
    await screen.findByTestId('document-month-strip');
    await waitFor(() => expect(waitingMonths()).toEqual(expected.map(String)));

    expect(screen.queryByTestId('document-head-waiting')).toBeNull();
    expect(waitingMonths(kind)).toEqual(expected.map(String));
    const strip = screen.getByTestId('document-month-strip');
    for (const cell of strip.querySelectorAll<HTMLElement>('[data-waiting]')) {
      expect(cell.getAttribute('aria-label')).toContain(kind === 'decide' ? 'document.head.strip.waitDecide' : 'document.head.strip.waitSubmit');
      expect(cell.getAttribute('title')).toBe(cell.getAttribute('aria-label'));
    }
    expect(strip.querySelectorAll('[data-testid="document-head-next-waiting"]')).toHaveLength(1);
  });
});
