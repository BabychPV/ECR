import { afterEach, describe, expect, it, vi } from 'vitest';
import type { JSX } from 'react';
import { act, cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';
import { CalcStatusChip } from '../CalcStatusChip';
import { NoPreviousMonths, previousMonthsAfter, previousShown, showsPreviousState } from '../previousMonths';
import { calcStatusOf, type CalcActiveJob, type CardStaleness, type DocumentCalcStatus, type LocalRecalc } from '../calcStatusModel';
import { useNotices, useRegisterNoticeLine } from '../../notices/noticeStore';
import { useStatusRequests } from '../../notices/useOpenStatus';
import { CalcStatusPollMs } from '../useDocumentCalcStatus';

/**
 * ✎ DOCUX L4 (§3.2 плану, Q2/Q3; контракт doc-ux-server `GET /documents/{id}/calc-status`): один чип стану розрахунку.
 * Стан — із сервера, тож переживає перезавантаження і показує чужі й автоматичні задачі (L4-1); провал лишається до Retry
 * з кодом і кореляцією (L4-2); правка під час прогону — одразу «Out of date» (L4-3, `resultsStale` сервера); закриті /
 * затверджені застарілі місяці — сіра довідка, не попередження (Q3).
 */
const Idle: LocalRecalc = { running: false, queued: false, failed: null };
const NoCard: CardStaleness = { resultsStale: null, resultsStaleSince: null };

function dto(over: Partial<DocumentCalcStatus> = {}): DocumentCalcStatus {
  return {
    documentId: 96,
    periodKey: 202601,
    year: null,
    resultsStale: false,
    resultsStaleSince: null,
    resultsStaleUndetermined: null,
    staleMonths: [],
    activeJobs: [],
    calculatedAt: '2026-11-26T14:02:00Z',
    lastFailure: null,
    ...over,
  };
}

function job(over: Partial<CalcActiveJob> = {}): CalcActiveJob {
  return {
    jobId: 'j1',
    state: 'Running',
    kind: 'manual',
    percent: 30,
    queuePosition: null,
    estimatedStartAt: null,
    stepDone: 3,
    stepTotal: 9,
    currentPeriodKey: 202603,
    queuedAt: null,
    startedAt: null,
    own: true,
    startedByDisplayName: null,
    ...over,
  };
}

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function show(responses: DocumentCalcStatus[], local: LocalRecalc = Idle, run = vi.fn(), issues = false, issuesPending = false, inputClosed = false, quiet = false): { run: typeof run; calls: () => number } {
  let index = 0;
  const fetchMock = vi.fn(async (_input: RequestInfo | URL) => json(responses[Math.min(index++, responses.length - 1)]));
  vi.stubGlobal('fetch', fetchMock);
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <CalcStatusChip documentId={96} periodKey={202601} card={NoCard} local={local} recalculate={{ run, loading: false, blockedReason: null }} issues={issues} issuesPending={issuesPending} recalculatedAfterInputClosed={inputClosed} quiet={quiet} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return { run, calls: () => fetchMock.mock.calls.filter((call) => String(call[0]).includes('/calc-status')).length };
}

const kind = (): string | null => screen.queryByTestId('calc-status')?.getAttribute('data-calc-status') ?? null;

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('calcStatusOf', () => {
  it('пріоритет: рахується (своя важливіша за чужу) > у черзі > провал > застаріло > актуально > невідомо', () => {
    const running = calcStatusOf(dto({ activeJobs: [job({ state: 'Queued', queuePosition: 2 }), job({ jobId: 'j2', own: false, startedByDisplayName: 'Olena K.' })] }), NoCard, Idle);
    expect(running.status).toMatchObject({ kind: 'running', done: 3, total: 9, periodKey: 202603, origin: { own: false, by: 'Olena K.' } });
    expect(running.active).toBe(true);
    expect(calcStatusOf(dto({ activeJobs: [job({ state: 'Queued', queuePosition: 3, kind: 'auto' })] }), NoCard, Idle).status).toMatchObject({
      kind: 'queued',
      position: 3,
      origin: { kind: 'auto' },
    });
    expect(calcStatusOf(dto({ resultsStale: true, lastFailure: { jobId: 'f', failedAt: 'x', errorCode: 'ECR-SYS-0500', correlationId: 'c', kind: 'manual', own: true } }), NoCard, Idle).status.kind).toBe('failed');
    expect(calcStatusOf(dto({ resultsStale: true, staleMonths: [{ periodKey: 202610, since: null, recalculable: true, lockedReason: null }] }), NoCard, Idle).status.kind).toBe('stale');
    expect(calcStatusOf(dto(), NoCard, Idle).status).toEqual({ kind: 'upToDate', at: '2026-11-26T14:02:00Z' });
    expect(calcStatusOf(undefined, NoCard, Idle).status.kind).toBe('unknown');
    // До відповіді сервера — запас із картки.
    expect(calcStatusOf(undefined, { resultsStale: true, resultsStaleSince: null }, Idle).status.kind).toBe('stale');
  });

  it('Q3: застарілі лише закриті / затверджені / не відкриті місяці — «актуально» і довідка з причиною', () => {
    const view = calcStatusOf(
      dto({
        staleMonths: [
          { periodKey: 202601, since: null, recalculable: false, lockedReason: 'closed' },
          { periodKey: 202602, since: null, recalculable: false, lockedReason: 'approved' },
          { periodKey: 202612, since: null, recalculable: false, lockedReason: 'notOpen' },
        ],
      }),
      NoCard,
      Idle,
    );
    expect(view.status.kind).toBe('upToDate');
    expect(view.lockedMonths.map((month) => month.reason)).toEqual(['closed', 'approved', 'notOpen']);
  });

  it('огляд B26: збій задачі закритого місяця — «збій», не «актуально»; збій при лише approved-довідці — як раніше «актуально»', () => {
    const failure = { jobId: 'f', failedAt: 'x', errorCode: 'ECR-SYS-0500', correlationId: 'c', kind: 'auto', own: false } as const;
    const closed = [{ periodKey: 202601, since: null, recalculable: false, lockedReason: 'closed' }] as const;
    const approved = [{ periodKey: 202602, since: null, recalculable: false, lockedReason: 'approved' }] as const;
    expect(calcStatusOf(dto({ lastFailure: failure, staleMonths: [...closed] }), NoCard, Idle).status.kind).toBe('failed');
    expect(calcStatusOf(dto({ lastFailure: failure, staleMonths: [...approved] }), NoCard, Idle).status.kind).toBe('upToDate');
  });
});

describe('F199: a calculation owed without a job can wait for hours', () => {
  const owed = job({ jobId: 'owed', kind: 'owed', state: 'Queued', percent: 0, stepDone: null, stepTotal: null, currentPeriodKey: null, own: false });
  const failure = { jobId: 'f', failedAt: 'x', errorCode: 'ECR-SYS-0500', correlationId: 'c', kind: 'auto', own: false } as const;
  const stale = [{ periodKey: 202601, since: null, recalculable: true, lockedReason: null }] as const;
  const describedBy = (): string => document.getElementById(screen.getByTestId('calc-status-chip').getAttribute('aria-describedby') ?? '')?.textContent ?? '';

  it('it hides neither the failure nor the old results, and is said beside them', () => {
    expect(calcStatusOf(dto({ activeJobs: [owed], lastFailure: failure, resultsStale: true }), NoCard, Idle)).toMatchObject({ status: { kind: 'failed' }, owed: true });
    expect(calcStatusOf(dto({ activeJobs: [owed], resultsStale: true, staleMonths: [...stale] }), NoCard, Idle)).toMatchObject({ status: { kind: 'stale' }, owed: true });
    const local: LocalRecalc = { ...Idle, failed: { errorCode: null, correlationId: null } };
    expect(calcStatusOf(dto({ activeJobs: [owed] }), NoCard, local)).toMatchObject({ status: { kind: 'failed' }, owed: true });
  });

  it('alone it is «owed», not «queued» and not «calculated»; a real job goes first', () => {
    expect(calcStatusOf(dto({ activeJobs: [owed] }), NoCard, Idle)).toMatchObject({ status: { kind: 'owed' }, active: false });
    expect(calcStatusOf(dto({ activeJobs: [owed] }), NoCard, { ...Idle, running: true }).status.kind).toBe('running');
    expect(calcStatusOf(dto({ activeJobs: [owed, job()] }), NoCard, Idle).status.kind).toBe('running');
    expect(calcStatusOf(dto(), NoCard, Idle)).toMatchObject({ owed: false });
  });

  it('the chip has its own words, and they go away with the calculation', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    show([dto({ activeJobs: [owed] }), dto()]);
    await waitFor(() => expect(kind()).toBe('owed'));
    expect(screen.getByTestId('calc-status-chip').textContent).toContain('⟦calcStatus.owed⟧');
    expect(screen.getByTestId('calc-status').textContent).not.toContain('calcStatus.queued');
    expect(describedBy()).toContain('⟦calcStatus.owedHint⟧');
    await act(async () => vi.advanceTimersByTimeAsync(20_000));
    await waitFor(() => expect(kind()).toBe('upToDate'));
    expect(screen.getByTestId('calc-status').textContent).not.toContain('calcStatus.owed');
  });

  it('beside a failure: Retry stays, and what is still to come is a note with its explanation', async () => {
    const { run } = show([dto({ activeJobs: [owed], lastFailure: failure, resultsStale: true })]);
    await waitFor(() => expect(kind()).toBe('failed'));
    fireEvent.click(screen.getByTestId('calc-status-action'));
    expect(run).toHaveBeenCalledTimes(1);
    const note = screen.getByTestId('calc-status-owed');
    expect(note.textContent).toContain('⟦calcStatus.owed⟧');
    expect(note.textContent).toContain('⟦calcStatus.owedHint⟧');
  });

  it('the formulas of an edit are no run of the methodologies: no month shows its previous results because of them', () => {
    const formulas = job({ kind: 'formulas', state: 'Running', stepDone: null, stepTotal: null, currentPeriodKey: 202601 });
    expect(showsPreviousState(dto({ activeJobs: [formulas] }), 202601)).toBe(false);
    expect(calcStatusOf(dto({ activeJobs: [formulas] }), NoCard, Idle).status).toMatchObject({ kind: 'running', origin: { kind: 'auto' } });
  });

  const seed = `${readSeedEnCatalog()}\n${readSeedSql()}`;
  it.each(['calcStatus.owed', 'calcStatus.owedHint', 'grid.formulasReady.owed'].flatMap((key) => ['en', 'ru', 'kz'].map((lang) => [key, lang])))('text %s %s', (key, lang) => {
    expect(seed).toContain(`(N'${String(key)}', N'${String(lang)}', N'`);
  });
});

describe('CalcStatusChip', () => {
  it('застаріло — жовтий чип «Results out of date» і «Recalculate» (F9) поруч; клік запускає ту саму дію', async () => {
    const { run } = show([dto({ resultsStale: true, resultsStaleSince: '2026-11-26T10:00:00Z', staleMonths: [{ periodKey: 202601, since: null, recalculable: true, lockedReason: null }] })]);
    await waitFor(() => expect(kind()).toBe('stale'));
    fireEvent.click(screen.getByTestId('calc-status-action'));
    expect(run).toHaveBeenCalledTimes(1);
    expect(screen.getByTestId('calc-status-action').getAttribute('aria-keyshortcuts')).toBe('F9');
  });

  it('L4-2: провал із сервера — червоний чип, Retry, у поясненні код і кореляція для підтримки', async () => {
    const { run } = show([
      dto({ resultsStale: true, lastFailure: { jobId: 'f', failedAt: '2026-11-26T13:00:00Z', errorCode: 'ECR-SYS-0500', correlationId: '7f3a', kind: 'manual', own: true } }),
    ]);
    await waitFor(() => expect(kind()).toBe('failed'));
    // Код і кореляція — опис чипа (aria-describedby), не його назва (RC b18: назви дій не збігаються з назвою чипа).
    const chip = screen.getByTestId('calc-status-chip');
    expect(chip.textContent).not.toContain('ECR-SYS-0500');
    expect(document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent).toContain('ECR-SYS-0500 · 7f3a');
    fireEvent.click(screen.getByTestId('calc-status-action'));
    expect(run).toHaveBeenCalledTimes(1);
  });

  it('L4-1: задача (чужа, автоматична) рахується — чип каже хто й що, стан перечитується кожні 3 с до кінця; далі «Calculated»', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const { calls } = show([
      dto({ resultsStale: true, activeJobs: [job({ kind: 'auto', own: false, startedByDisplayName: 'Olena K.' })] }),
      dto({ resultsStale: true, activeJobs: [job({ stepDone: 7 })] }),
      dto(),
    ]);
    await waitFor(() => expect(kind()).toBe('running'));
    expect(screen.getByTestId('calc-status-chip').textContent).toContain('calcStatus.kind.auto');
    await act(async () => {
      await vi.advanceTimersByTimeAsync(CalcStatusPollMs * 2 + 50);
    });
    await waitFor(() => expect(kind()).toBe('upToDate'));
    expect(calls()).toBeGreaterThanOrEqual(3);
    expect(screen.queryByTestId('calc-status-action')).toBeNull();
  });

  it('чужа ручна задача — «started by …»', async () => {
    show([dto({ activeJobs: [job({ state: 'Queued', queuePosition: 2, own: false, startedByDisplayName: 'Ivan P.' })] })]);
    await waitFor(() => expect(kind()).toBe('queued'));
    expect(screen.getByTestId('calc-status-chip').textContent).toContain('calcStatus.startedBy (name=Ivan P.)');
  });

  // ✎ perf-doc-cold-open (A-14): у черзі без часу старту (медіани кроку ще немає) — не голе «Waiting for other recalculations»,
  // а скільки задач попереду (позиція − 1); із часом старту — час; перший у черзі — «Next in line».
  it('у черзі без часу старту — підказка з числом задач попереду, а не голе «чекає інших»', async () => {
    show([dto({ activeJobs: [job({ state: 'Queued', queuePosition: 3, estimatedStartAt: null })] })]);
    await waitFor(() => expect(kind()).toBe('queued'));
    const chip = screen.getByTestId('calc-status-chip');
    expect(chip.textContent).toContain('calcStatus.queued (position=3)');
    const hint = document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent ?? '';
    expect(hint).toContain('calcStatus.queuedAhead (count=2)');
    expect(hint).not.toContain('calcStatus.queuedHint');
  });

  it('у черзі першим без часу старту — «Next in line»', async () => {
    show([dto({ activeJobs: [job({ state: 'Queued', queuePosition: 1, estimatedStartAt: null })] })]);
    await waitFor(() => expect(kind()).toBe('queued'));
    const chip = screen.getByTestId('calc-status-chip');
    expect(document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent).toContain('calcStatus.queuedNext');
  });

  it('у черзі із часом старту — «Expected to start», без числа попереду', async () => {
    show([dto({ activeJobs: [job({ state: 'Queued', queuePosition: 4, estimatedStartAt: '2026-12-08T10:15:00Z' })] })]);
    await waitFor(() => expect(kind()).toBe('queued'));
    const chip = screen.getByTestId('calc-status-chip');
    const hint = document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent ?? '';
    expect(hint).toContain('calcStatus.queuedEta');
    expect(hint).not.toContain('calcStatus.queuedAhead');
  });

  it('Q3: актуально + закриті місяці — сірий «✓ Calculated» і довідка, без дії', async () => {
    show([dto({ staleMonths: [{ periodKey: 202601, since: null, recalculable: false, lockedReason: 'closed' }] })]);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 9): «закритий — не перераховується» тепер лише поза
    // вікном проєкту, тож довідка каже про вікно (новий ключ тексту).
    expect(screen.getByTestId('calc-status-locked').textContent).toContain('calcStatus.windowClosedMonths');
    expect(screen.queryByTestId('calc-status-action')).toBeNull();
  });

  it('fx-approved-month-mark: an approved month with changed data is named with what to do, without an action', async () => {
    show([dto({ staleMonths: [{ periodKey: 202603, since: '2026-04-01T09:00:00Z', recalculable: false, lockedReason: 'approved' }] })]);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    const note = screen.getByTestId('calc-status-locked');
    expect(note.textContent).toContain('calcStatus.approvedMonths');
    expect(note.textContent).toContain('calcStatus.approvedMonthsHint');
    expect(screen.queryByTestId('calc-status-action')).toBeNull();
  });

  // F12. Mutations: the cause not read - red in all four; the months not grouped by cause - red in the last; `versionCount` not compared - red in "more".
  describe('an approved month says what has changed since', () => {
    const gas = { methodologyId: 3, code: 'GAS', nameL10n: { values: { en: 'Gas flaring' } }, approvedVersion: '1.0', version: '2.0', publishedAt: '2026-04-01T09:00:00Z' };
    const approved = (periodKey: number, cause: NonNullable<DocumentCalcStatus['staleMonths'][number]['cause']>) =>
      ({ periodKey, since: '2026-04-01T09:00:00Z', recalculable: false, lockedReason: 'approved', cause });
    const notes = async (...staleMonths: DocumentCalcStatus['staleMonths']): Promise<string[]> => {
      show([dto({ staleMonths })]);
      await waitFor(() => expect(kind()).toBe('upToDate'));
      return screen.getAllByTestId('calc-status-locked').map((note) => note.textContent ?? '');
    };

    it('another version: the methodology, both versions, since when, what to do; not a word of data', async () => {
      const [note] = await notes(approved(202603, { dataChanged: false, versions: [gas], versionCount: 1 }));
      expect(note).toContain('calcStatus.approvedMonthsVersions');
      expect(note).toMatch(/calcStatus\.approvedVersion \(.*name=Gas flaring.*from=1\.0.*to=2\.0.*date=.*2026/);
      expect(note).toContain('calcStatus.approvedMonthsNext');
      expect(note).not.toContain('calcStatus.approvedVersionsMore');
      expect(note).not.toContain('calcStatus.approvedMonthsData');
    });

    it('data only: no version is mentioned', async () => {
      const [note] = await notes(approved(202603, { dataChanged: true, versions: [], versionCount: 0 }));
      expect(note).toContain('calcStatus.approvedMonthsData');
      expect(note).toContain('calcStatus.approvedMonthsNext');
      expect(note).not.toContain('ersion');
    });

    it('both, more versions than are named, and one that was not valid at the approval', async () => {
      const [note] = await notes(approved(202603, { dataChanged: true, versions: [gas, { ...gas, methodologyId: 4, code: 'LIB', nameL10n: { values: {} }, approvedVersion: null }], versionCount: 7 }));
      expect(note).toContain('calcStatus.approvedMonthsBoth');
      expect(note).toMatch(/calcStatus\.approvedVersionFirst \(.*name=LIB.*to=2\.0/);
      expect(note).toMatch(/calcStatus\.approvedVersionsMore \(count=5\)/);
    });

    // One methodology may be told twice: two sheets approved with different versions of it.
    it('the rest is counted as changes of version, not as methodologies', () => {
      const words = (lang: string): string | undefined => new RegExp(`N'calcStatus\\.approvedVersionsMore', N'${lang}', N'([^']*)'`).exec(readSeedSql())?.[1];
      expect(words('en')).toMatch(/\{count\}.*changes? of version/i);
      expect(words('ru')).toMatch(/измен.*верси.*\{count\}/i);
      expect(words('kz')).toMatch(/\{count\}.*нұсқа.*өзгер/i);
      for (const lang of ['en', 'ru', 'kz']) expect(words(lang)).not.toMatch(/methodolog|методолог|әдістеме/i);
    });

    it('months with the same cause are one note, another cause is another one', async () => {
      const version = { dataChanged: false, versions: [gas], versionCount: 1 };
      const said = await notes(approved(202601, version), approved(202602, version), approved(202603, { dataChanged: true, versions: [], versionCount: 0 }));
      expect(said).toHaveLength(2);
      expect(said[0]).toMatch(/calcStatus\.approvedMonthsVersions \(months=[^,)]+, [^,)]+\)/);
    });
  });

  // ✎ doc-head-a2 (вада 7 «нормальне кричить»): у шапці (`quiet`) актуальний розрахунок без проблем — нічого; застаріло — чип на місці.
  it('quiet: «Calculated» без проблем не показується; застаріло — показується', async () => {
    show([dto({})], Idle, vi.fn(), false, false, false, true);
    await waitFor(() => expect(screen.queryByTestId('calc-status')).toBeNull());
    cleanup();
    show([dto({ resultsStale: true, staleMonths: [{ periodKey: 202601, since: null, recalculable: true, lockedReason: null }] })], Idle, vi.fn(), false, false, false, true);
    await waitFor(() => expect(kind()).toBe('stale'));
  });

  it('✎ recalc-window: чернетку перераховано після закриття вводу — рядок довідки чипа; без факту його немає', async () => {
    show([dto({})], Idle, vi.fn(), false, false, true);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    expect(screen.getByTestId('calc-status-locked').textContent).toContain('calcStatus.recalculatedAfterInputClosed');
  });

  it('✎ recalc-window: без перерахунку після закриття вводу довідки немає', async () => {
    show([dto({})]);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    expect(screen.queryByTestId('calc-status-locked')).toBeNull();
  });

  // ✎ DOCUX (живий прохід 27.11): чип «✓ Calculated 6:58 PM» поруч із рядком «Calculation not finished…» суперечили одне одному.
  it('прогін завершився з проблемами — «Calculated with issues» у тоні попередження, пояснення веде до рядка й Status', async () => {
    show([dto()], Idle, vi.fn(), true);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    const chip = screen.getByTestId('calc-status-chip');
    expect(chip.textContent).toMatch(/^⚠ ⟦calcStatus\.upToDateIssues \(time=.+\)⟧$/);
    expect(chip.textContent).not.toContain('✓');
    expect(screen.getByTestId('calc-status').getAttribute('data-calc-issues')).toBe('true');
    expect(document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent).toContain('calcStatus.issuesHint');
    expect(screen.queryByTestId('calc-status-action')).toBeNull();
  });

  // F67: the reasons are on the Issues tab; the hint has the button that opens it, and only this hint has it.
  it('Calculated with issues: the hint opens the Issues tab', async () => {
    const opened: string[] = [];
    renderHook(() => useStatusRequests((tab) => opened.push(tab)));
    show([dto()], Idle, vi.fn(), true);
    await waitFor(() => expect(kind()).toBe('upToDate'));
    fireEvent.click(screen.getByTestId('calc-status-chip'));
    fireEvent.click(await screen.findByRole('button', { name: '⟦document.notices.showIssues⟧' }));

    expect(opened).toEqual(['issues']);
    await waitFor(() => expect(screen.queryByRole('button', { name: '⟦document.notices.showIssues⟧' })).toBeNull());
  });

  it('a click on a chip without a hint opens nothing later, when the issues come', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.stubGlobal('fetch', vi.fn(async () => json(dto())));
    const chip = (issues: boolean): JSX.Element => (
      <QueryClientProvider client={queryClient}>
        <MantineProvider theme={testTheme}>
          <input aria-label="cell" />
          <CalcStatusChip documentId={96} periodKey={202601} card={NoCard} local={Idle} recalculate={null} issues={issues} />
        </MantineProvider>
      </QueryClientProvider>
    );
    const view = render(chip(false));
    await waitFor(() => expect(kind()).toBe('upToDate'));
    fireEvent.click(screen.getByTestId('calc-status-chip'));
    screen.getByLabelText('cell').focus();

    view.rerender(chip(true));
    await waitFor(() => expect(screen.getByTestId('calc-status').getAttribute('data-calc-issues')).toBe('true'));
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(screen.queryByRole('button', { name: '⟦document.notices.showIssues⟧' })).toBeNull();
    expect(document.activeElement).toBe(screen.getByLabelText('cell'));
  });

  it('a state without issues offers no way to the Issues tab', async () => {
    show([dto({ lastFailure: null, resultsStale: true, staleMonths: [{ periodKey: 202601, since: null, recalculable: true, lockedReason: null }] })]);
    await waitFor(() => expect(kind()).toBe('stale'));
    fireEvent.click(screen.getByTestId('calc-status-chip'));
    await screen.findByText(/document\.staleResults\.hint/, { selector: 'p' });
    expect(screen.queryByRole('button', { name: '⟦document.notices.showIssues⟧' })).toBeNull();
  });

  // ✎ submitted-months AC-4: перелік проблем ще вантажиться — «✓ Calculated» було б неправдою (людина бачила його поруч із проблемами).
  it('перелік проблем ще в дорозі — чип «Calculated» не показується, поки відповідь не прийшла', async () => {
    const view = show([dto()], Idle, vi.fn(), false, true);
    await waitFor(() => expect(view.calls()).toBeGreaterThan(0));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.queryByTestId('calc-status-chip')).toBeNull();
    expect(document.body.textContent).not.toContain('calcStatus.upToDate');
  });

  it('проблеми розрахунку не перекривають «рахується» / «застаріло» — ті важливіші', async () => {
    show([dto({ resultsStale: true, staleMonths: [{ periodKey: 202601, since: null, recalculable: true, lockedReason: null }] })], Idle, vi.fn(), true);
    await waitFor(() => expect(kind()).toBe('stale'));
    expect(screen.getByTestId('calc-status').getAttribute('data-calc-issues')).toBeNull();
    expect(screen.getByTestId('calc-status-chip').textContent).toContain('calcStatus.stale');
  });
});

/**
 * integ-recalc-atomic-visibility step 5 (human decision 21.12): a month switches in one transaction, so while a run still
 * has the shown month ahead, the screen says that the previous calculated state is shown.
 */
describe('showsPreviousState', () => {
  it('the shown month is being recalculated, or is later in the same year of a multi-step run', () => {
    expect(showsPreviousState(dto({ activeJobs: [job({ currentPeriodKey: 202601, stepTotal: 1, stepDone: 0 })] }), 202601)).toBe(true);
    expect(showsPreviousState(dto({ periodKey: 202605, activeJobs: [job({ currentPeriodKey: 202603 })] }), 202605)).toBe(true);
  });

  it('not for a month already switched, another year, a one-step run of another month, a queued job that has not begun or no response', () => {
    expect(showsPreviousState(dto({ periodKey: 202602, activeJobs: [job({ currentPeriodKey: 202603 })] }), 202602)).toBe(false);
    expect(showsPreviousState(dto({ periodKey: 202702, activeJobs: [job({ currentPeriodKey: 202612 })] }), 202702)).toBe(false);
    expect(showsPreviousState(dto({ periodKey: 202605, activeJobs: [job({ currentPeriodKey: 202603, stepTotal: 1 })] }), 202605)).toBe(false);
    expect(showsPreviousState(dto({ activeJobs: [job({ state: 'Queued', stepDone: 0, currentPeriodKey: 202601 })] }), 202601)).toBe(false);
    expect(showsPreviousState(dto({ activeJobs: [job({ currentPeriodKey: null })] }), 202601)).toBe(false);
    expect(showsPreviousState(undefined, 202601)).toBe(false);
  });

  it('a year-layout document: any running month of its year', () => {
    expect(showsPreviousState(dto({ year: 2026, activeJobs: [job({ currentPeriodKey: 202611 })] }), 202601)).toBe(true);
    expect(showsPreviousState(dto({ year: 2026, activeJobs: [job({ currentPeriodKey: 202701 })] }), 202601)).toBe(false);
  });

  it('every kind of run, the automatic one after an edit too', () => {
    for (const kind of ['manual', 'auto', 'cascade', 'scheduled']) {
      expect(showsPreviousState(dto({ activeJobs: [job({ kind, currentPeriodKey: 202601, stepDone: null, stepTotal: null })] }), 202601), kind).toBe(true);
    }
  });

  it('a run that waits in the queue between two months has begun: the state stays', () => {
    const between = job({ state: 'Queued', stepDone: 1, currentPeriodKey: 202602 });
    expect(showsPreviousState(dto({ periodKey: 202605, activeJobs: [between] }), 202605)).toBe(true);
    expect(showsPreviousState(dto({ periodKey: 202601, activeJobs: [between] }), 202601)).toBe(false);
    expect(showsPreviousState(dto({ activeJobs: [job({ state: 'Queued', stepDone: null, currentPeriodKey: 202601 })] }), 202601)).toBe(false);
  });
});

describe('previousMonthsAfter, previousShown', () => {
  const after = (state: typeof NoPreviousMonths, jobs: CalcActiveJob[], receivedAt: number, year: number | null = 2026) =>
    previousMonthsAfter(state, 96, 202601, dto({ year, activeJobs: jobs }), receivedAt);
  const table = (readAt: number, documentId = 96) => ({ documentId, periodKey: 202601, readAt, problem: null });

  it('a month is passed when the run is no longer on it or before it; the same answer changes nothing', () => {
    const first = after(NoPreviousMonths, [job({ currentPeriodKey: 202611, stepDone: 10, stepTotal: 12 })], 100);
    expect(first.months).toEqual([{ periodKey: 202611, passedAt: null, jobId: 'j1' }, { periodKey: 202612, passedAt: null, jobId: 'j1' }]);
    expect(after(first, [job({ currentPeriodKey: 202611, stepDone: 10, stepTotal: 12 })], 200)).toBe(first);
    const last = after(first, [job({ currentPeriodKey: 202612, stepDone: 11, stepTotal: 12 })], 300);
    expect(last.months).toEqual([{ periodKey: 202611, passedAt: 300, jobId: null }, { periodKey: 202612, passedAt: null, jobId: 'j1' }]);
    const ended = after(last, [], 400);
    expect(after(ended, [], 500)).toBe(ended);
    expect(ended.months.map((month) => month.passedAt)).toEqual([300, 400]);

    // The next run begins the month again.
    expect(after(ended, [job({ currentPeriodKey: 202611, stepDone: 10, stepTotal: 12 })], 600).months.map((month) => month.passedAt)).toEqual([null, null]);
  });

  it('a begun job that names no month passes none; no answer changes nothing; another page starts anew', () => {
    const first = after(NoPreviousMonths, [job({ currentPeriodKey: 202612 })], 100);
    expect(after(first, [job({ currentPeriodKey: null })], 200)).toBe(first);
    expect(previousMonthsAfter(first, 96, 202601, undefined, 0)).toBe(first);
    expect(previousMonthsAfter(first, 97, 202601, undefined, 0).months).toEqual([]);
    expect(previousMonthsAfter(first, 97, 202601, dto(), 300).months).toEqual([]);
  });

  it('old while any visible table of the page was read before the month was passed: another sheet from the cache too', () => {
    const ended = after(after(NoPreviousMonths, [job({ currentPeriodKey: 202612 })], 100), [], 400);
    expect(previousShown(ended, [table(399)])).toEqual({ months: [202612], ahead: false, failed: false, problem: null });
    expect(previousShown(ended, [table(400)])).toBeNull();
    expect(previousShown(ended, [table(400), table(50)])?.months).toEqual([202612]);
    expect(previousShown(ended, [table(50, 97)])).toBeNull();
    expect(previousShown(ended, [])).toBeNull();
  });
});

describe('CalcStatusChip: previous results', () => {
  const chip = (): HTMLElement => screen.getByTestId('calc-status-chip');
  const description = (): string => document.getElementById(chip().getAttribute('aria-describedby') ?? '')?.textContent ?? '';

  it('the chip itself says it; the sentence and who started the run are in its description and popover; gone after the switch', async () => {
    show([
      dto({ activeJobs: [job({ currentPeriodKey: 202601, own: false, startedByDisplayName: 'Ivan P.' })] }),
      dto({ activeJobs: [job({ currentPeriodKey: 202602, stepDone: 4, own: false, startedByDisplayName: 'Ivan P.' })] }),
    ]);
    await waitFor(() => expect(chip().textContent).toContain('calcStatus.previousResults'));
    // The words that matter now come instead of the starter: the chip stays short.
    expect(chip().textContent).not.toContain('calcStatus.startedBy');
    expect(description()).toContain('calcStatus.previousStateShown');
    expect(description()).toContain('calcStatus.startedBy (name=Ivan P.)');
    fireEvent.click(chip());
    const popover = await screen.findByRole('dialog');
    expect(popover.textContent).toContain('calcStatus.previousStateShown');
    expect(popover.textContent).toContain('calcStatus.startedBy (name=Ivan P.)');

    await waitFor(() => expect(chip().textContent).not.toContain('calcStatus.previousResults'), { timeout: 4_000 });
    expect(kind()).toBe('running');
    expect(chip().textContent).toContain('calcStatus.startedBy (name=Ivan P.)');
    expect(chip().getAttribute('aria-describedby')).toBeNull();
  });

  it('it stays while the run waits in the queue between two months, next to the queue hint', async () => {
    show([dto({ activeJobs: [job({ state: 'Queued', queuePosition: 1, stepDone: 1, currentPeriodKey: 202601 })] })]);
    await waitFor(() => expect(kind()).toBe('queued'));
    expect(chip().textContent).toContain('calcStatus.previousResults');
    expect(description()).toContain('calcStatus.queuedNext');
    expect(description()).toContain('calcStatus.previousStateShown');
  });

  it('nothing goes to the row above the grid: it would move the grid', async () => {
    render(
      <MantineProvider theme={testTheme}>
        <Probe />
      </MantineProvider>,
    );
    show([dto({ activeJobs: [job({ currentPeriodKey: 202601 })] })]);
    await waitFor(() => expect(kind()).toBe('running'));
    expect(screen.getByTestId('probe').textContent).toBe('0');
  });
});

/** The row above the grid, as the document page mounts it: it would accept a notice. */
function Probe(): JSX.Element {
  useRegisterNoticeLine();
  return <span data-testid="probe">{useNotices().length}</span>;
}
