import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { currentCellNavigation } from '@/features/grid/cellNavigation';
import { DocumentPage } from '@/pages/DocumentPage';

/**
 * Лінія B: застарілі числа методологій — бейдж у шапці й пункт «Recalculate calculations» у «More»;
 * завершений перерахунок перечитує числа, і бейдж зникає.
 *
 * ⚠ Панель чисел замінено заглушкою: перевіряється саме шапка, а запит чисел — той самий ключ, що в панелі.
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: (): JSX.Element => <div data-testid="grid-stub" />,
}));

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div data-testid="calc-stub" />,
}));

vi.mock('@mantine/notifications', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@mantine/notifications')>();

  return { ...actual, notifications: { ...actual.notifications, show: vi.fn(), hide: vi.fn() } };
});

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/** Рядок таблиці T0 без правила (`GET …/calculation-issues`). */
const unmatched = (rowKey: string, rowNumber: number): unknown => ({
  detectedAt: '2026-01-02T00:00:00Z',
  kind: 'NoMatchingRule',
  methodologyCode: 'M1',
  rowKey,
  rowNumber,
  sheetCopyId: null,
  tableCode: 'T0',
});

const result = (isStale: boolean): unknown => ({
  rowKey: 'R1',
  outputCode: 'OUT',
  value: 1,
  unitId: 1,
  isStale,
  changedRegistries: [],
});

/** `staleSequence` — відповіді `calculation-results` по черзі; остання повторюється. */
function mockFetch(
  permissions: string[],
  staleSequence: boolean[],
  recalcRefusal = false,
  runStatus: unknown = { runId: null, finishedAt: null, unmatchedRows: null },
  issues: unknown[] = [],
): { posts: () => number } {
  let summaryReads = 0;
  let posts = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return jsonResponse({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      // ✎ D14: стан прогону - рядки без правила (calculation-run); адреса не містить calculation-results.
      if (url.includes('/calculation-run')) return jsonResponse(runStatus);
      // ✎ UAT 08.11 b1: перелік рядків без правила - calculation-issues (усі рядки з кодом таблиці).
      if (url.includes('/calculation-issues')) return jsonResponse({ items: issues });

      // Числи методологій: власний запит ПАНЕЛІ (вона тут замінена заглушкою) — відкриття документа його не робить.
      if (url.includes('/calculation-results')) {
        return jsonResponse([result(false)]);
      }

      if (url.includes('/recalculate') && init?.method === 'POST') {
        posts += 1;
        if (recalcRefusal) {
          return jsonResponse(
            {
              status: 422,
              title: 'Recalculation is not allowed',
              errorCode: 'ECR-CALC-4221',
              // ✎ UAT 08.11: формулювання каталогу (`CATALOG-en-base.sql`), не старе «reopen the period first».
              detail:
                'Period 202401 has submitted sheets: recalculation would change numbers already sent for approval. Return the submitted sheets for edits first.',
              messageKey: 'err.ECR-CALC-4221.sheetsSubmitted',
              period: '202401',
            },
            422,
          );
        }
        return jsonResponse({ jobId: 'job-1', documentId: 1, periodKey: 202401 }, 202);
      }

      if (url.includes('/api/v1/jobs/')) return jsonResponse({ state: 'Succeeded' });

      if (url.includes('/validation')) {
        return jsonResponse({ title: 'Not found', status: 404, detail: 'x', errorCode: 'ECR-DOC-0404' }, 404);
      }

      if (url.includes('/tables/status')) return jsonResponse([]);

      if (url.includes('/tables')) {
        return jsonResponse([
          {
            allowsDynamicRows: false,
            maxDynamicRows: null,
            sheetCode: 'GEN',
            sheetDefId: 1,
            sheetNameL10n: { values: { en: 'GEN' } },
            sheetOrdinal: 0,
            tableCode: 'T0',
            tableDefId: 1,
            tableInstanceId: 1,
            tableNameL10n: { values: { en: 'Table 0' } },
            tableOrdinal: 0,
          },
        ]);
      }

      if (url.includes('/api/v1/documents/1')) {
        // ✎ ui-sheet-bottom: застарілість — з КАРТКИ документа (поле resultsStale), відповіді по черзі; остання повторюється.
        const stale = staleSequence[Math.min(summaryReads, staleSequence.length - 1)] ?? false;
        summaryReads += 1;
        return jsonResponse({
          businessKey: 'DOC-0001',
          createdAt: '2026-01-01T00:00:00Z',
          id: 1,
          nameL10n: { values: {} },
          projectId: 1,
          sheetCount: 1,
          sheetStates: { GEN: 'Draft' },
          resultsStale: stale,
        });
      }

      return jsonResponse(null);
    }),
  );

  return { posts: () => posts };
}

function show(
  permissions: string[],
  staleSequence: boolean[],
  recalcRefusal = false,
  runStatus?: unknown,
  issues?: unknown[],
): { posts: () => number } {
  const probe = mockFetch(permissions, staleSequence, recalcRefusal, runStatus, issues);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/documents/1?periodKey=202401']}>
        <QueryClientProvider client={client}>
          <Routes>
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );

  return probe;
}

const Slow = 60_000;
// ✎ DOCUX L4: «застаріло» — чип стану розрахунку в рядку стану (банера `document-stale-results` більше немає).
const staleChip = (): Element | null => document.querySelector('[data-calc-status="stale"]');
const findStale = (): Promise<void> => waitFor(() => expect(staleChip()).not.toBeNull(), { timeout: Slow });
const MoreButton = { name: '⟦document.moreActions⟧' };
const ValidateButton = { name: '⟦document.validate⟧' };

describe('DocumentPage: застарілі числа методологій', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it(
    'resultsStale=true у картці — банер, а пункт перерахунку в «More» називається «Recalculate calculations»',
    async () => {
      show(['Document.View', 'Calculation.View'], [true]);

      await findStale();

      // ✎ D-441 CLS: дії — після відповіді `submission-target` (до того скелет).
      fireEvent.click(await screen.findByRole('button', MoreButton, { timeout: Slow }));
      expect(await screen.findByRole('menuitem', { name: /⟦workflow\.recalculateCalculations⟧/ })).toBeDefined();
    },
    Slow,
  );

  it(
    'картка без застарілості — банера немає, пункт зі звичайною назвою; запиту calculation-results при відкритті немає',
    async () => {
      show(['Document.View', 'Calculation.View'], [false]);

      await screen.findByRole('button', ValidateButton, { timeout: Slow });
      // ⛔ Спершу дочекатися, що картку прочитано, інакше «банера немає» було б правдою від нічого.
      await waitFor(() => {
        expect(vi.mocked(fetch).mock.calls.some(([u]) => String(u).includes('/api/v1/documents/1?'))).toBe(true);
      });
      // ✎ ui-sheet-bottom: відкриття документа — 0 запитів calculation-results (на Land до 174 тис. рядків).
      expect(vi.mocked(fetch).mock.calls.some(([u]) => String(u).includes('/calculation-results'))).toBe(false);
      fireEvent.click(screen.getByRole('button', MoreButton));
      expect(await screen.findByRole('menuitem', { name: /⟦workflow\.recalculate⟧/ })).toBeDefined();
      expect(staleChip()).toBeNull();
      expect(screen.queryByRole('menuitem', { name: /recalculateCalculations/ })).toBeNull();
    },
    Slow,
  );

  it(
    'D14 b1/b2: рядок без правила - група таблиці з назвою; клік відкриває саме цей рядок у сітці',
    async () => {
      show(
        ['Document.View', 'Calculation.View'],
        [false],
        false,
        { runId: 7, finishedAt: '2026-01-02T00:00:00Z', unmatchedRows: null },
        [unmatched('R-REMOVED', 2)],
      );

      // ✎ D-584: проблема розрахунку — пункт Issues (ЩО · ДЕ · ЧОМУ · «Go to»), а не смуга над сіткою.
      const item = await openCalcItem();
      expect(item.getAttribute('data-severity')).toBe('Warning');
      expect(item.querySelector('[data-issue-problem]')?.textContent).toContain('inspector.issues.calc.unmatched.problem');
      expect(item.querySelector('[data-issue-why]')?.textContent).toContain('inspector.issues.calc.unmatched.why');
      expect(screen.queryByTestId('document-calc-strip')).toBeNull();

      fireEvent.click(item.querySelector<HTMLElement>('[data-issue-go]') as HTMLElement);
      await waitFor(() => {
        expect(currentCellNavigation()).toMatchObject({ tableInstanceId: 1, tableDefId: 1, rowKey: 'R-REMOVED', columnCode: null });
      });
    },
    Slow,
  );

  it(
    'D14: рядків без правила немає - позначки немає (перелік прочитано)',
    async () => {
      show(['Document.View', 'Calculation.View'], [false]);
      await screen.findByRole('button', ValidateButton, { timeout: Slow });
      await waitFor(() => {
        expect(vi.mocked(fetch).mock.calls.some(([u]) => String(u).includes('/calculation-issues'))).toBe(true);
      });
      expect(screen.queryByTestId('document-calc-issues')).toBeNull();
      expect(screen.queryByTestId('document-calc-strip')).toBeNull();
    },
    Slow,
  );

  it(
    'D14: без права Calculation.View запиту стану прогону немає, а перелік рядків (Document.View) є',
    async () => {
      show(['Document.View'], [false], false, { runId: 1, finishedAt: null, unmatchedRows: null }, [unmatched('R1', 1)]);

      const item = await openCalcItem();
      expect(vi.mocked(fetch).mock.calls.some(([u]) => String(u).includes('/calculation-run'))).toBe(false);
      // Технічні панелі (кроки, час прогону) — лише з правом Calculation.View: «Details» без них.
      expect(item.querySelector('[data-issue-details]')).toBeNull();
      expect(screen.queryByTestId('document-calc-issues-updated')).toBeNull();
    },
    Slow,
  );

  it(
    'без права Calculation.View — числа не читаються, банера немає',
    async () => {
      // Картка без застарілості (банер від resultsStale=true тут не причетний): перевіряється саме відсутність запиту чисел.
      show(['Document.View'], [false]);

      await screen.findByRole('button', ValidateButton, { timeout: Slow });
      expect(staleChip()).toBeNull();
      expect(vi.mocked(fetch).mock.calls.some(([u]) => String(u).includes('/calculation-results'))).toBe(false);
    },
    Slow,
  );

  it(
    'перерахунок завершено — картку перечитано, банер зникає',
    async () => {
      const probe = show(['Document.View', 'Calculation.View'], [true, false]);

      await findStale();
      // ✎ D-441 CLS: дії — після відповіді `submission-target` (до того скелет).
      fireEvent.click(await screen.findByRole('button', MoreButton, { timeout: Slow }));
      fireEvent.click(await screen.findByRole('menuitem', { name: /⟦workflow\.recalculateCalculations⟧/ }));

      await waitFor(() => {
        expect(probe.posts()).toBe(1);
        expect(staleChip()).toBeNull();
      }, { timeout: Slow });
    },
    Slow,
  );

  it(
    '422 ECR-CALC-4221 (є подані аркуші) — помилка з поясненням, а не «перераховано»; банер лишається',
    async () => {
      vi.mocked(notifications.show).mockClear();
      const probe = show(['Document.View', 'Calculation.View'], [true], true);

      await findStale();
      // ✎ D-441 CLS: дії — після відповіді `submission-target` (до того скелет).
      fireEvent.click(await screen.findByRole('button', MoreButton, { timeout: Slow }));
      fireEvent.click(await screen.findByRole('menuitem', { name: /⟦workflow\.recalculateCalculations⟧/ }));

      await waitFor(() => expect(probe.posts()).toBe(1), { timeout: Slow });
      await waitFor(
        () => expect(vi.mocked(notifications.show).mock.calls.some(([o]) => o.color === 'statusError')).toBe(true),
        { timeout: Slow },
      );

      const shown = vi.mocked(notifications.show).mock.calls.map(([o]) => o);
      // ⛔ Мутаційний доказ: покажи «Recalculated»/«queued» на відмову — тут червоне.
      expect(shown.some((o) => o.color === 'statusSuccess')).toBe(false);
      expect(JSON.stringify(shown.find((o) => o.color === 'statusError'))).toContain('Return the submitted sheets for edits first');
      expect(staleChip()).not.toBeNull();
    },
    Slow,
  );
});

/** ✎ D-584: кнопка Issues → пункт проблеми розрахунку (смуги над сіткою більше немає). */
async function openCalcItem(): Promise<HTMLElement> {
  const trigger = await waitFor(
    () => {
      const found = document.querySelector<HTMLElement>('[data-inspector-issues]');
      if (found === null || found.getAttribute('data-inspector-issues') === '0' || found.getAttribute('data-inspector-issues') === 'none') {
        throw new Error('кнопка Issues ще не рахує проблем розрахунку');
      }
      return found;
    },
    { timeout: Slow },
  );
  fireEvent.click(trigger);
  return waitFor(
    () => {
      const item = document.querySelector<HTMLElement>('[data-issue-kind="calc"]');
      if (item === null) throw new Error('пункту розрахунку немає');
      return item;
    },
    { timeout: Slow },
  );
}