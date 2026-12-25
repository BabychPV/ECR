import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentsPage } from '@/pages/DocumentsPage';
import { testTheme } from '@/test/render';

/**
 * `BE-09`: смуга лічильників над переліком і два нові поля рядка.
 *
 * ⛔ Головне тут — різниця між «не перевіряли» (`null` → «—») і «перевірили,
 * чисто» (`0`): зелений нуль під неперевіреним документом — неправда `A7-28`.
 */
const base = { createdAt: '2026-01-01T00:00:00Z', projectId: 1, sheetCount: 1, sheetStates: {} };

const documents = [
  { ...base, id: 1, businessKey: 'NEVER-VALIDATED', errorCount: null, warningCount: null, modifiedAt: null, modifiedByDisplayName: null },
  { ...base, id: 2, businessKey: 'CLEAN', errorCount: 0, warningCount: 0, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
  { ...base, id: 3, businessKey: 'WITH-ISSUES', errorCount: 24, warningCount: 25, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
  { ...base, id: 4, businessKey: 'WARNINGS-ONLY', errorCount: 0, warningCount: 2, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
  { ...base, id: 6, businessKey: 'READS-SOURCE', errorCount: 24, warningCount: 24, issuesAtLeast: true, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
  { ...base, id: 7, businessKey: 'READS-SOURCE-CLEAN', errorCount: 0, warningCount: 0, issuesAtLeast: true, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
  { ...base, id: 5, businessKey: 'UNCHECKED', errorCount: null, warningCount: null, modifiedAt: '2026-01-20T09:00:00Z', modifiedByDisplayName: 'Olena Editor' },
];

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const requested: string[] = [];

function mockFetch(rejected = 0): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);

      if (url.includes('/api/v1/documents/summary')) {
        return json({ draft: 7, submitted: 3, approved: 12, rejected, withIssues: 4 });
      }

      if (url.includes('/api/v1/documents')) {
        return json({ items: documents, nextCursor: null, totalCount: documents.length });
      }

      if (url.includes('/api/v1/projects')) {
        return json({ items: [], nextCursor: null, totalCount: 0 });
      }

      return json(null);
    }),
  );
}

function show(path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={client}>
          <DocumentsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  requested.length = 0;
});

const SlowEnvTimeout = 400_000;

describe('DocumentsPage: зведення переліку (BE-09)', () => {
  it(
    'смуга показує числа сервера за рік з адреси; кнопки — лише лічильники стану',
    async () => {
      mockFetch();
      show('/?periodKey=202601');

      const strip = await screen.findByRole('group', { name: /documents\.summaryLabel|Documents by state/ }, { timeout: SlowEnvTimeout });
      const counter = (id: string): string =>
        strip.querySelector(`[data-summary-counter="${id}"]`)?.textContent ?? '';

      expect(counter('draft')).toContain('7');
      expect(counter('submitted')).toContain('3');
      expect(counter('approved')).toContain('12');
      expect(counter('withIssues')).toContain('4');
      // `BE-09b`: лічильники стану фільтрують (див. `DocumentListSummaryStrip.filter.test.tsx`);
      // «з проблемами» — не стан, фільтра за ним немає.
      expect(within(strip).queryAllByRole('button')).toHaveLength(3);
      const withIssues = strip.querySelector('[data-summary-counter="withIssues"]');
      expect(withIssues?.tagName).toBe('DIV');
      // F85: the counter takes the numbers of the rows as they are shown, and says so.
      const described = withIssues?.querySelector('[aria-describedby]')?.getAttribute('aria-describedby') ?? '';
      expect(document.getElementById(described)?.textContent).toContain('documents.summaryWithIssuesHint');
      // ✎ Projects/Documents 08.11: перелік лише за рік — стара адреса з periodKey дає зведення за її РІК (year=2026), без periodKey.
      const summaries = requested.filter((url) => url.includes('/documents/summary')).map((url) => new URL(url, 'http://x'));
      expect(summaries.some((u) => u.searchParams.get('year') === '2026')).toBe(true);
      expect(summaries.every((u) => !u.searchParams.has('periodKey'))).toBe(true);
    },
    SlowEnvTimeout,
  );

  it(
    'відхилені стоять одразу після поданих, у тоні відмови — лише коли вони є',
    async () => {
      mockFetch(2);
      show('/?periodKey=202601');

      const strip = await screen.findByRole('group', { name: /documents\.summaryLabel|Documents by state/ }, { timeout: SlowEnvTimeout });
      const order = [...strip.querySelectorAll('[data-summary-counter]')].map((node) => node.getAttribute('data-summary-counter'));
      const rejected = strip.querySelector('[data-summary-counter="rejected"]');

      expect(order).toEqual(['draft', 'submitted', 'rejected', 'approved', 'withIssues']);
      expect(rejected?.textContent).toContain('2');
      expect(rejected?.getAttribute('data-summary-tone')).toBe('danger');
    },
    SlowEnvTimeout,
  );

  it(
    'коли відхилених немає, лічильника немає зовсім — не «0»',
    async () => {
      mockFetch(0);
      show('/?periodKey=202601');

      const strip = await screen.findByRole('group', { name: /documents\.summaryLabel|Documents by state/ }, { timeout: SlowEnvTimeout });

      expect(strip.querySelectorAll('[data-summary-counter]')).toHaveLength(4);
      expect(strip.querySelector('[data-summary-counter="rejected"]')).toBeNull();
      expect(strip.querySelector('[data-summary-tone]')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'Period clarity: зведення ЗА РІК (year, без periodKey), смуга з числами сервера',
    async () => {
      mockFetch();
      show('/?year=2025');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });
      const strip = await screen.findByRole('group', { name: /documents\.summaryLabel/ }, { timeout: SlowEnvTimeout });

      // ⛔ Мутація «зведення лише за місяць» — запиту немає, смуги немає.
      const summaries = requested.filter((url) => url.includes('/documents/summary')).map((url) => new URL(url, 'http://x'));
      expect(summaries.some((u) => u.searchParams.get('year') === '2025' && !u.searchParams.has('periodKey'))).toBe(true);
      expect(strip.querySelector('[data-summary-counter="approved"]')?.textContent).toContain('12');
    },
    SlowEnvTimeout,
  );

  it(
    'неперевірений документ показує «—», а перевірений і чистий — «0»',
    async () => {
      mockFetch();
      show('/?periodKey=202601');

      const table = await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });
      const cells = table.querySelectorAll('td[data-column="issues"]');

      expect(cells[0]?.querySelector('[data-issues-unknown]')?.textContent).toBe('—');
      expect(cells[1]?.textContent).toBe('0');
      expect((await within(table).findAllByText('Olena Editor')).length).toBeGreaterThan(0);
    },
    SlowEnvTimeout,
  );

  /*
   * fx-doc-list-year-issue-counts: the row and the card show errors and warnings together, the number of the Issues panel ("Whole
   * document"); "—" says why there is no number: not checked yet, or a part of the document is not open to the reader.
   */
  it(
    'the row counts errors and warnings together, and «—» gives its reason',
    async () => {
      mockFetch();
      show('/?year=2026');

      const table = await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });
      const cells = [...table.querySelectorAll('td[data-column="issues"]')];
      const shown = (cell: Element): string | null | undefined =>
        (cell.querySelector('[data-issue-count], [data-issues-unknown]') ?? cell).textContent;
      expect(cells.map(shown)).toEqual(['—', '0', '49', '2', '48', '0', '—']);
      // F85: a number that is not exact says so in words; a "+" explained itself to nobody.
      expect(cells.map((cell) => cell.querySelector('[data-issues-inexact]')?.textContent ?? null)).toEqual(
        [null, null, null, null, '⟦documents.issuesNeedCheck⟧', '⟦documents.issuesNeedCheck⟧', null]);
      expect(table.textContent).not.toMatch(/\d\+/);
      expect(cells.map((cell) => cell.getAttribute('data-document-issues'))).toEqual(['none', '0', '49', '2', '48', '0', 'none']);

      const hintOf = (cell: Element | undefined): string => {
        const id = cell?.querySelector('[aria-describedby]')?.getAttribute('aria-describedby') ?? '';
        return document.getElementById(id)?.textContent ?? '';
      };
      expect(hintOf(cells[0])).toContain('documents.issuesHidden');
      expect(hintOf(cells[2])).toContain('documents.issuesHint');
      // The source or the results changed after the last check: the reason and what to do are in the hint.
      expect(hintOf(cells[4])).toContain('documents.issuesWithoutSource');
      expect(hintOf(cells[5])).toContain('documents.issuesWithoutSource');
      expect(hintOf(cells[2])).not.toContain('documents.issuesWithoutSource');
      expect(hintOf(cells[6])).toContain('documents.issuesNotChecked');
    },
    SlowEnvTimeout,
  );
});
