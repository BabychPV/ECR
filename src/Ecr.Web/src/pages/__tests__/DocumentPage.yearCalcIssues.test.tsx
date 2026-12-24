import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPage } from '@/pages/DocumentPage';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { testTheme } from '@/test/render';

/**
 * ✎ W15z M4 (P-1122-4: «так познач щоб користувач бачив це»): документ «рік» (`YearWithMonthColumns`, Land doc 96)
 * відкривається на ЯКОРІ року (L7a), а проблеми розрахунку (F5-R «джерело змінилось після затвердження», StepError)
 * живуть у МІСЯЦІ прогону. Доти панель читала `calculation-issues` лише якоря — і причина жовтня не показувалась ніде на
 * сторінці документа, хоча перелік документів позначав «Source changed».
 *
 * Тепер «рік» читає проблеми всіх місяців року одним запитом (`year=true`, сервер L6) і показує панель на кожен місяць
 * із проблемами (заголовок називає місяць). Копія на місяць — як було: один період, без `year=true`.
 */

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div data-testid="calc-stub" />,
}));

vi.mock('@/features/import/ImportPanel', () => ({
  ImportPanel: (): JSX.Element => <button type="button">import-stub</button>,
}));

// ✎ Огляд M4 (4): перехід до місяця річного документа — запит переходу сітки (той самий шлях, що й зауваження).
const navigation = vi.hoisted(() => ({ requests: [] as unknown[] }));
vi.mock('@/features/grid/cellNavigation', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/grid/cellNavigation')>();
  return {
    ...original,
    requestCellNavigation: (target: unknown): void => {
      navigation.requests.push(target);
      original.requestCellNavigation(target as Parameters<typeof original.requestCellNavigation>[0]);
    },
  };
});

const SlowEnvTimeout = 400_000;
const Anchor = 209901;
const October = 209910;
// ✎ Огляд M4 (5): грудень ще не відкрито (Scheduled, D-575) — його проблем не показують.
const December = 209912;
const Calendar = [Anchor, 209909, October, December];

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function period(periodKey: number): Record<string, unknown> {
  return {
    id: periodKey, periodKey, state: periodKey === December ? 'Scheduled' : 'Open', isCurrent: false, year: Math.floor(periodKey / 100), sequence: periodKey % 100,
    startsAt: '2099-01-01T00:00:00Z', endsAt: '2099-12-31T00:00:00Z', periodEnd: '2099-12-31', graceEndsAt: null, reopenedUntil: null,
  };
}

const sourceChanged = (monthNumber: number | null) => ({
  kind: 'SourceChangedAfterApproval',
  monthNumber,
  sourcePeriodKey: October,
  sourceDocumentId: 7,
  sourceProjectCode: 'HSE',
  sourceDocumentKey: 'HSE400-2099',
  sourceApprovedAt: '2099-11-01T08:00:00Z',
  approvedAt: '2099-11-02T08:00:00Z',
  sourceChangedAt: null,
});

const stepError = (monthNumber: number | null) => ({
  tableCode: 'T0', sheetCopyId: null, rowNumber: 1, rowKey: 'R1', kind: 'StepError', methodologyCode: 'M1',
  detectedAt: '2099-11-03T08:00:00Z', monthNumber, stepCode: 'S1', errorCode: '#VALUE', affectedCount: 1, methodologyId: 1,
});

const requested: string[] = [];

interface Faults {
  /** ✎ Огляд M4 (1): календар проєкту не прийшов — якоря року не знати. */
  readonly calendarFails?: boolean;
  /** ✎ Огляд M4 (1): запит року (`year=true`) відмовив. */
  readonly yearFails?: boolean;
  /** ✎ Огляд b11 (G): `submission-target` відмовив — `focusMonth` прибирається з адреси. */
  readonly targetFails?: boolean;
  /**
   * ✎ Огляд b11 (G): записи «Помилок формул» року обрізано на вересні (стеля), а жовтень має власні помилки — їх
   * показує лише запит місяця.
   */
  readonly truncated?: boolean;
  /**
   * ✎ Репетиція W15z: річний проєкт HSE400 (PeriodKind.Yearly) — `monthColumns` ПОРОЖНІЙ (статуси лише для місячного
   * календаря), місяць колонки — у `monthColumnCodes`.
   */
  readonly yearlyProject?: boolean;
  /** The sheet has a copy (`sheetCopyId` 77, its own table instance). */
  readonly copy?: boolean;
}

const formulaError = (monthNumber: number) => ({
  tableCode: 'T0', sheetCopyId: null, rowKey: 'R1', rowOrdinal: 1, rowLabelL10n: null, columnCode: 'M01',
  columnHeaderL10n: null, kind: 'Error', errorCode: '#VALUE', formula: '[A] / [B]', inputs: [], source: null,
  since: '2099-11-03T08:00:00Z', dependentCount: 0, monthNumber,
});

function mockFetch(
  layout: string,
  { calendarFails = false, yearFails = false, targetFails = false, truncated = false, yearlyProject = false, copy = false }: Faults = {},
): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);

      if (url.includes('/api/v1/me')) {
        return jsonResponse({
          denies: [], grants: { 'Project:1': 'Manage' }, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: ['Document.View'], simulatedForUserId: null, userId: 1, userName: 'tester',
        });
      }
      if (url.includes('/api/v1/projects?')) return jsonResponse({ items: [], nextCursor: null, totalCount: 0 });
      if (url.includes('/api/v1/projects/1/periods')) {
        if (calendarFails) return jsonResponse({ title: 'boom', status: 500 }, 500);
        return jsonResponse({
          projectId: 1, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC', policy: {},
          // A yearly project has one period, the anchor: its months are columns, not periods.
          periods: (yearlyProject ? [Anchor] : Calendar).map(period),
        });
      }
      if (url.includes('/period-reopen')) {
        return jsonResponse({ active: null, canOpen: false, defaultOpenUntil: '2099-12-31T00:00:00Z', denial: null, periodKey: Anchor });
      }
      // ✎ M4: «рік» — проблеми ВСІХ місяців (`year=true`): жовтень має F5-R і StepError. Без прапора: якір чистий, а
      // місячна копія жовтня (control) — та сама причина одного періоду.
      if (url.includes('/calculation-issues')) {
        if (url.includes('year=true')) {
          if (yearFails) return jsonResponse({ title: 'boom', status: 500 }, 500);
          if (truncated) return jsonResponse({ items: [], formulaErrors: [formulaError(9)], formulaErrorTotal: 600 });
          return jsonResponse({ items: [stepError(10), stepError(12)], sourceIssues: [sourceChanged(10)] });
        }
        if (truncated) {
          return url.includes(`periodKey=${String(October)}`)
            ? jsonResponse({ items: [], formulaErrors: [formulaError(10)], formulaErrorTotal: 1 })
            : url.includes('periodKey=209909')
              ? jsonResponse({ items: [], formulaErrors: [formulaError(9)], formulaErrorTotal: 599 })
              : jsonResponse({ items: [] });
        }
        // Відмова року: якір теж має проблему (запасна панель одного періоду має що показати).
        return url.includes(`periodKey=${String(October)}`) || yearFails
          ? jsonResponse({ items: [stepError(null)], sourceIssues: [sourceChanged(10)] })
          : jsonResponse({ items: [] });
      }
      if (url.includes('/validation')) return jsonResponse({ documentId: 1, periodKey: Anchor, messages: [], validated: true });
      if (url.includes('/tables/status')) return jsonResponse([]);
      // Зріз таблиці (перехід до колонки місяця доходить до сітки): порожній, але справжньої форми.
      if (/\/tables\/\d+/.test(url)) {
        return jsonResponse({ tableInstanceId: 1, periodKey: Anchor, columns: [], rows: [], cellPermissions: {}, cellConfirmations: {} });
      }
      if (url.includes('/tables')) {
        return jsonResponse([
          {
            allowsDynamicRows: false, maxDynamicRows: null, sheetCode: 'GEN', sheetDefId: 1,
            sheetNameL10n: { values: { en: 'General' } }, sheetOrdinal: 0, tableCode: 'T0', tableDefId: 1,
            tableInstanceId: 1, tableNameL10n: { values: { en: 'Table 0' } }, tableOrdinal: 0,
          },
          ...(copy
            ? [{
                allowsDynamicRows: false, maxDynamicRows: null, sheetCode: 'GEN', sheetDefId: 1, sheetCopyId: 77, copyOrdinal: 2, isCopyable: true,
                sheetNameL10n: { values: { en: 'General' } }, sheetOrdinal: 0, tableCode: 'T0', tableDefId: 1,
                tableInstanceId: 2, tableNameL10n: { values: { en: 'Table 0' } }, tableOrdinal: 0,
              }]
            : []),
        ]);
      }
      if (url.includes('/recall')) return jsonResponse({ canRecall: false });
      if (url.includes('/approver-edit')) return jsonResponse({ canApproverEdit: false });
      if (url.includes('/submission-target')) {
        if (targetFails) return jsonResponse({ title: 'boom', status: 500 }, 500);
        if (yearlyProject) {
          return jsonResponse({
            targetPeriodKey: Anchor, nextPeriodKey: null,
            periods: [{ periodKey: Anchor, state: 'Open', sheetStatus: 'Draft', submittable: true }],
            monthColumns: [],
            monthColumnCodes: [1, 10].map((month) => ({ tableDefId: 1, columnCode: `M${String(month).padStart(2, '0')}`, monthNumber: month })),
          });
        }
        return jsonResponse({
          targetPeriodKey: Anchor, nextPeriodKey: null,
          periods: [{ periodKey: Anchor, state: 'Open', sheetStatus: 'Draft', submittable: true }],
          monthColumns: [1, 10].map((month) => ({
            tableDefId: 1, columnCode: `M${String(month).padStart(2, '0')}`, monthNumber: month, periodKey: 209900 + month,
            sheetStatus: 'Draft', canDecide: false, canRecall: false, canReturn: false,
          })),
        });
      }
      if (url.includes('/api/v1/documents/1')) {
        return jsonResponse({
          businessKey: 'DOC-0001', createdAt: '2099-01-01T00:00:00Z', id: 1, nameL10n: { values: {} }, projectId: 1,
          sheetCount: 1, sheetStates: { GEN: 'Approved' }, hasLateEdits: false, templateLayout: layout,
        });
      }

      return jsonResponse(null);
    }),
  );
}

function LocationProbe(): JSX.Element {
  return <div data-testid="search">{useLocation().search}</div>;
}

const search = (): string => screen.getByTestId('search').textContent ?? '';

function show(initial: string, layout: string, faults: Faults = {}): void {
  mockFetch(layout, faults);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[initial]}>
        <QueryClientProvider client={client}>
          <LocationProbe />
          <Routes>
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DocumentPage: проблеми розрахунку документа «рік» — по місяцях (W15z M4)', () => {
  it(
    'рік на якорі: панель жовтня з причиною F5-R (джерело й місяць) і StepError жовтня; запит year=true',
    async () => {
      show(`/documents/1?periodKey=${String(Anchor)}`, 'YearWithMonthColumns');

      // ✎ D-584: проблеми розрахунку — пункти Issues; місяць — у «де» й у `data-issue-periods`.
      const october = await waitFor(() => itemsFor(October), { timeout: SlowEnvTimeout });

      expect(october.map((item) => item.getAttribute('data-issue-cause'))).toEqual(['sourceChanged', 'stepError']);
      const cause = october[0]!;
      expect(cause.querySelector('[data-issue-where]')?.textContent).toContain('HSE · HSE400-2099');
      expect(cause.querySelector('[data-issue-where]')?.textContent).toContain(formatPeriodKey(October));
      expect(cause.querySelector('[data-issue-why]')?.textContent).toContain('inspector.issues.calc.sourceChanged.why');
      // Джерело видно читачеві — «Open HSE400» веде в нього.
      expect(cause.querySelector('[data-issue-go]')?.textContent).toContain('document.calcIssues.openHse400');
      expect(requested.some((url) => url.includes('/calculation-issues') && url.includes('year=true'))).toBe(true);
      // ✎ Огляд M4 (3): лише `Document.View` (як у сервера для calculation-issues) — рік читається; час прогону
      // (`calculation-run`, право `Calculation.View`) без права не запитується.
      expect(requested.some((url) => url.includes('/calculation-run'))).toBe(false);
      // Якір (січень) чистий — його пунктів немає.
      expect(document.querySelector(`[data-issue-periods~="${String(Anchor)}"][data-issue-cause]`)).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'рік: місяць Scheduled (грудень, не відкрито — D-575) панелі проблем не має, жовтень — має',
    async () => {
      show(`/documents/1?periodKey=${String(Anchor)}`, 'YearWithMonthColumns');

      await waitFor(() => itemsFor(October), { timeout: 60_000 });
      expect(document.querySelector(`[data-issue-periods~="${String(December)}"][data-issue-cause]`)).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'рік: посилання на місяць (?periodKey=жовтень) — якір для даних, перехід сітки до колонки жовтня',
    async () => {
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns');

      await waitFor(
        () => expect(navigation.requests).toContainEqual(expect.objectContaining({ tableDefId: 1, columnCode: 'M10' })),
        { timeout: 60_000 },
      );
      expect(requested).toContain(`/api/v1/documents/1/tables?periodKey=${String(Anchor)}`);
    },
    SlowEnvTimeout,
  );

  it(
    'рік: посилання на місяць — повідомлення, що відкрито рік і перейдено до цього місяця (не мовчазна підміна)',
    async () => {
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns');

      await waitFor(() => expect(document.querySelector('[data-year-link-notice]') !== null).toBe(true), { timeout: 60_000 });
      expect(document.querySelector('[data-year-link-notice]')?.textContent).toContain('document.yearLink.notice');
    },
    SlowEnvTimeout,
  );

  it(
    'another month chosen in the strip: the hint of the link goes, and so does its jump that is still waiting for the table',
    async () => {
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns');
      const { currentCellNavigation, requestCellNavigation } = await import('@/features/grid/cellNavigation');

      await waitFor(() => expect(document.querySelector('[data-year-link-notice]')).not.toBeNull(), { timeout: 60_000 });
      const january = await waitFor(() => {
        const found = document.querySelector<HTMLElement>(`[data-action-month="${String(Anchor)}"]`);
        expect(found).not.toBeNull();
        return found!;
      }, { timeout: 60_000 });
      requestCellNavigation({ tableDefId: 999, rowKey: 'R1', columnCode: 'M10' });
      act(() => january.click());

      await waitFor(() => expect(search()).toMatch(/focusMonth=1(&|$)/));
      expect(document.querySelector('[data-year-link-notice]')).toBeNull();
      await waitFor(() => expect(currentCellNavigation()).toBeNull());
    },
    SlowEnvTimeout,
  );

  it(
    'рік: звичайне відкриття якоря (?periodKey=січень, без focusMonth) — сітка НЕ стрибає (огляд b11 #3, п. 5)',
    async () => {
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(Anchor)}`, 'YearWithMonthColumns');

      await waitFor(() => itemsFor(October), { timeout: 60_000 });
      await new Promise((resolve) => setTimeout(resolve, 500));
      expect(navigation.requests).toEqual([]);
      // ✎ D-584: Issues відкрито тестом (`panel=issues`) — сам період і `focusMonth` адреса не змінює.
      expect(search()).toBe(`?periodKey=${String(Anchor)}&panel=issues`);
    },
    SlowEnvTimeout,
  );

  it(
    'рік: явний focusMonth=1 на якорі (посилання з панелі F5-R / «Open HSE400») — перехід до колонки січня (огляд b11, G), одноразово',
    async () => {
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(Anchor)}&focusMonth=1`, 'YearWithMonthColumns');

      await waitFor(
        () => expect(navigation.requests).toContainEqual(expect.objectContaining({ tableDefId: 1, columnCode: 'M01' })),
        { timeout: 60_000 },
      );
      // The chosen month stays in the address (reload, Back); the jump happens once.
      expect(search()).toBe(`?periodKey=${String(Anchor)}&focusMonth=1`);
      await new Promise((resolve) => setTimeout(resolve, 300));
      expect(navigation.requests.filter((r) => (r as { columnCode?: string }).columnCode === 'M01')).toHaveLength(1);
    },
    SlowEnvTimeout,
  );

  it(
    'рік, річний проєкт як HSE400 (monthColumns порожній): перехід до колонки жовтня з monthColumnCodes',
    async () => {
      // The month is no period of the project: the correction of a period outside the calendar must not drop it from the address.
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns', { yearlyProject: true });

      await waitFor(
        () => expect(navigation.requests).toContainEqual(expect.objectContaining({ tableDefId: 1, columnCode: 'M10' })),
        { timeout: 60_000 },
      );
    },
    SlowEnvTimeout,
  );

  it(
    'рік: submission-target відмовив — місяць лишається вибраним в адресі, сітка не переходить (і пізніше теж)',
    async () => {
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns', { targetFails: true });

      await waitFor(() => expect(requested.some((url) => url.includes('/submission-target'))).toBe(true), { timeout: 60_000 });
      await waitFor(() => expect(search()).toBe(`?periodKey=${String(Anchor)}&focusMonth=10`), { timeout: 60_000 });
      await new Promise((resolve) => setTimeout(resolve, 300));
      expect(navigation.requests).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'a link to a month the person does not have on the sheet: it is named, and no column of another month is opened',
    async () => {
      navigation.requests.length = 0;
      show('/documents/1?periodKey=209909', 'YearWithMonthColumns');

      const note = await waitFor(() => {
        const found = document.querySelector('[data-month-missing]');
        expect(found).not.toBeNull();
        return found!;
      }, { timeout: 60_000 });
      expect(note.textContent).toContain('document.yearLink.unavailable');
      expect(document.querySelector('[data-year-link-notice]')).toBeNull();
      expect(navigation.requests).toEqual([]);
      // Nobody has chosen another one for the person: the address still says what was asked for.
      expect(search()).toContain('focusMonth=9');
    },
    SlowEnvTimeout,
  );

  it(
    'two choices in the strip before the address has caught up: the last one wins',
    async () => {
      show(`/documents/1?periodKey=${String(Anchor)}&focusMonth=1`, 'YearWithMonthColumns');
      const month = (periodKey: number): HTMLElement => {
        const found = document.querySelector<HTMLElement>(`[data-action-month="${String(periodKey)}"]`);
        expect(found).not.toBeNull();
        return found!;
      };
      await waitFor(() => month(October), { timeout: 60_000 });

      act(() => {
        month(October).click();
        month(Anchor).click();
      });
      await new Promise((resolve) => setTimeout(resolve, 300));
      expect(search()).toMatch(/focusMonth=1(&|$)/);
      expect(month(Anchor).getAttribute('aria-pressed')).toBe('true');

      act(() => month(October).click());
      await waitFor(() => expect(search()).toContain('focusMonth=10'));
      expect(month(October).getAttribute('aria-pressed')).toBe('true');
    },
    SlowEnvTimeout,
  );

  it(
    'a link to a month of a sheet copy: the month and the column are those of the copy',
    async () => {
      navigation.requests.length = 0;
      show(`/documents/1?periodKey=${String(October)}&sheet=GEN~77`, 'YearWithMonthColumns', { copy: true });

      await waitFor(
        () => expect(navigation.requests).toContainEqual(expect.objectContaining({ tableInstanceId: 2, columnCode: 'M10' })),
        { timeout: 60_000 },
      );
      expect(requested.some((url) => url.includes('/submission-target') && url.includes('sheetCopyId=77'))).toBe(true);
      expect(search()).toBe(`?periodKey=${String(Anchor)}&sheet=GEN%7E77&focusMonth=10`);
      expect(navigation.requests.filter((r) => (r as { tableInstanceId?: number }).tableInstanceId === 1)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'рік: записи помилок формул року обрізано на вересні — жовтень (повністю відкинутий) усе одно має панель (G tail)',
    async () => {
      show(`/documents/1?periodKey=${String(Anchor)}`, 'YearWithMonthColumns', { truncated: true });

      await waitFor(() => itemsFor(October), { timeout: 60_000 });
      const september = itemsFor(209909);
      expect(september.some((item) => item.hasAttribute('data-issue-at-least'))).toBe(true);
    },
    SlowEnvTimeout,
  );

  it(
    'рік без календаря (якоря не знати): панель поточного періоду адреси, як до M4',
    async () => {
      show(`/documents/1?periodKey=${String(October)}`, 'YearWithMonthColumns', { calendarFails: true });

      const october = await waitFor(() => itemsFor(October), { timeout: 60_000 });
      expect(october.map((item) => item.getAttribute('data-issue-cause'))).toEqual(['sourceChanged', 'stepError']);
    },
    SlowEnvTimeout,
  );

  it(
    'рік, запит року відмовив: панель якоря (один період), а не порожнеча',
    async () => {
      show(`/documents/1?periodKey=${String(Anchor)}`, 'YearWithMonthColumns', { yearFails: true });

      await waitFor(() => expect(requested.some((url) => url.includes('year=true'))).toBe(true), { timeout: 60_000 });
      const anchor = await waitFor(() => itemsFor(Anchor), { timeout: 60_000 });
      expect(anchor.length).toBeGreaterThan(0);
    },
    SlowEnvTimeout,
  );

  it(
    'копія на місяць (control): одна панель свого періоду з тією самою причиною, без year=true',
    async () => {
      show(`/documents/1?periodKey=${String(October)}`, 'PerMonthCopies');

      // ✎ b14 doc-notices-compact: і копія на місяць — смуга (один місяць), панель — у її «Technical details».
      const items = await waitFor(() => itemsFor(null), { timeout: SlowEnvTimeout });
      expect(items.map((item) => item.getAttribute('data-issue-cause'))).toEqual(['sourceChanged', 'stepError']);
      expect(items[0]?.querySelector('[data-issue-where]')?.textContent).toContain(formatPeriodKey(October));
      expect(screen.queryByTestId('document-calc-strip')).toBeNull();
      expect(requested.some((url) => url.includes('/calculation-issues') && url.includes('year=true'))).toBe(false);
    },
    SlowEnvTimeout,
  );
});

/**
 * ✎ D-584: проблеми розрахунку — пункти вкладки Issues (смуги над сіткою немає). Відкрити Issues і «Whole document»
 * (викликається з waitFor), повернути пункти розрахунку місяця (`null` — усі); немає — кинути, щоб waitFor чекав.
 */
function itemsFor(period: number | null): HTMLElement[] {
  if (document.querySelector('aside[data-inspector="issues"]') === null) {
    const trigger = document.querySelector<HTMLElement>('[data-inspector-issues]');
    if (trigger !== null) fireEvent.click(trigger);
  }
  const whole = document.querySelector<HTMLInputElement>('[data-testid="issues-scope"] input[value="document"]');
  if (whole !== null && !whole.checked) fireEvent.click(whole);
  const items = Array.from(
    document.querySelectorAll<HTMLElement>(period === null ? '[data-issue-cause]' : `[data-issue-periods~="${String(period)}"][data-issue-cause]`),
  );
  if (items.length === 0) throw new Error(`пунктів розрахунку ${String(period)} немає`);
  return items;
}