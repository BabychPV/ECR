import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { findingLinks } from '@/features/consistency/FindingLinks';
import { DocumentListSummaryStrip } from '@/features/documents/DocumentListSummaryStrip';
import { DocumentYearStrip } from '@/features/documents/DocumentYearStrip';
import { DocumentPeriodContext, periodNameOf, periodNameOfKinds } from '@/features/documents/documentPeriod';
import { YearMonthReopen } from '@/features/documents/periodReopen/YearMonthReopen';
import { retiredReadIssues } from '@/features/documents/retiredReads/retiredReadIssues';
import { collectionRunErrorText } from '@/features/integration/collectionRunMessage';
import { EntityCoverageEvents } from '@/features/piData/EntityCoverageEvents';
import { testTheme } from '@/test/render';

/** F314: the same key is a month, a quarter or a year; each screen says it by the kind of the project. */

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const Projects = {
  items: [
    { id: 1, code: 'M', periodKind: 'Monthly' },
    { id: 2, code: 'Q', periodKind: 'Quarterly' },
  ],
};

const Q2 = periodNameOf(202602, 'Quarterly');
const February = periodNameOf(202602, 'Monthly');

beforeEach(() => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('coverage-events')) {
        return json({
          items: [
            { id: 1, sourceEntityId: 4, sourceEntityCode: 'E', sourceEntityName: null, dataSourceCode: 'S', periodKey: 202602, periodKinds: ['Quarterly'], status: 'SkippedPeriodClosed', details: null, at: '2026-05-01T00:00:00Z' },
          ],
          nextCursor: null,
        });
      }
      if (url.includes('/projects')) return json(Projects);
      return json({ draft: 1, submitted: 0, approved: 0, rejected: 0, withIssues: 0 });
    }),
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function show(node: JSX.Element): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{node}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('a period is said by the kind of its project', () => {
  it('the names differ, and a key of several projects has each of them once', () => {
    expect(new Set([Q2, February, periodNameOf(202601, 'Yearly')]).size).toBe(3);
    expect(periodNameOfKinds(202602, ['Quarterly', 'Monthly', 'Quarterly'])).toBe(`${Q2} / ${February}`);
    expect(periodNameOfKinds(202605, ['Quarterly', 'Monthly'])).toBe(periodNameOf(202605, 'Monthly'));
    expect(periodNameOfKinds(202602, undefined)).toBe(February);
  });

  it.each([
    ['Monthly', 12],
    ['Quarterly', 4],
    ['Yearly', 1],
  ])('the strip of a %s project has %i cells over the twelve letters', (kind, count) => {
    show(<DocumentYearStrip documentId={5} businessKey="D" year={2026} periodStates={[]} calendar={undefined} periodKind={kind} />);

    const cells = screen.getAllByRole('link');
    expect(cells).toHaveLength(count);
    expect(cells[0]?.getAttribute('aria-label')).toContain(periodNameOf(202601, kind));
    const spans = cells.map((cell) => Number(/span (\d+)/.exec(cell.closest('li')?.style.gridColumn ?? '')?.[1] ?? 1));
    expect(spans.reduce((sum, span) => sum + span, 0)).toBe(12);
  });

  it('a project with periods of its own has a cell for each of them', () => {
    const states = [202603, 202601, 202501].map((periodKey) => ({ periodKey, state: 'Approved' as const }));
    show(<DocumentYearStrip documentId={5} businessKey="D" year={2026} periodStates={states} calendar={undefined} periodKind="Custom" />);

    expect(screen.getAllByRole('link').map((cell) => cell.dataset.month)).toEqual(['202601', '202603']);
  });

  it('the counters over all projects say both names, over one project its own', async () => {
    const filters = { state: null, setState: () => {} };
    show(<DocumentListSummaryStrip periodKey={202602} year={null} filters={filters} />);
    await waitFor(() => expect(document.querySelector('[data-summary-scope]')?.textContent).toContain(`${February} / ${Q2}`));
    cleanup();

    show(<DocumentListSummaryStrip periodKey={202602} year={null} filters={{ ...filters, projectId: 2 }} />);
    await waitFor(() => expect(document.querySelector('[data-summary-scope]')?.textContent).toContain(`period=${Q2}`));
  });

  it('the choice of a period to reopen says the quarter', async () => {
    show(
      <DocumentPeriodContext.Provider value={{ periodKey: 202602, kind: 'Quarterly', start: null, end: null }}>
        <YearMonthReopen documentId={5} months={[{ periodKey: 202602, state: 'Closed' }]} timeZoneId="UTC" />
      </DocumentPeriodContext.Provider>,
    );
    (await screen.findByRole('button')).click();

    await waitFor(() => expect(document.querySelector('[data-year-reopen-month="202602"]')?.textContent).toContain(Q2));
  });

  it('an item of the issues, a finding and an event of the source say the quarter', async () => {
    const reads = { items: [{ readerName: [{ values: { en: 'X' } }], fieldName: { values: { en: 'F' } }, registryName: { values: { en: 'R' } }, periodKeys: [202602], retiredAt: '2026-01-01' }], monthApproved: false, canBringBack: true };
    const issues = retiredReadIssues(reads as unknown as Parameters<typeof retiredReadIssues>[0], true, (key) => periodNameOf(key, 'Quarterly'));
    expect(issues.map((issue) => issue.where)).toEqual([Q2]);

    const finding = JSON.stringify({ k: 'consistency.x', p: { documentId: '5', period: '202602', periodKind: 'Quarterly' } });
    expect(findingLinks(finding)[0]?.label).toContain(Q2);

    expect(collectionRunErrorText('{"k":"a.b","p":{"from":"202602","count":"202602"}}', ['Quarterly'])).not.toContain('from=202602');

    show(<EntityCoverageEvents entityId={4} periodKey={202602} />);
    expect(await screen.findByText(Q2)).toBeTruthy();
  });
});
