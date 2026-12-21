import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { CalcSubjectPanel } from '@/features/calcSubjects/CalcSubjectPanel';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { JobTrackerProvider } from '@/features/calcSubjects/jobTracker';
import { formatPeriodKey } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ fx-flert-sync-months-outside-project (AC-2, AC-D): a month whose last run failed is never shown as a plain result
 * («No result» without any, «Last run failed» over earlier numbers), and «Rejected rows» lists every row with a translated
 * reason — the missing source document (its name from data) and the month, or the rule. Texts come from the real en catalog.
 *
 * ⛔ Mutations (local): in `CalcSubjectPanel` drop the `lastAttempt.failed` badge — red «no result»; in `rejectionReason` return
 * `row.rule` for every row — red «source reason».
 */

configure({ asyncUtilTimeout: 30_000 });

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

const Subject = {
  id: 7, code: 'TEST_STREAM_A', name: 'Test stream A', methodologyId: 3, methodologyCode: 'TEST_METHOD', dataSourceCode: 'TEST_SRC',
  grain: 'Event', isActive: true,
} as CalcSubject;

const NoResult = {
  periodKey: 209712, status: 'Open', lastRunId: null, sourceRows: 0, resultRows: 0, calculatedAt: null, approvedAt: null,
  compositionChanged: false, lastAttempt: { runId: 52, failed: true, finishedAt: '2098-01-02T08:00:00Z', rowsRejected: 2 },
};
const Earlier = {
  periodKey: 209711, status: 'Open', lastRunId: 41, sourceRows: 3, resultRows: 3, calculatedAt: '2097-12-02T08:00:00Z',
  approvedAt: null, compositionChanged: false,
  lastAttempt: { runId: 50, failed: true, finishedAt: '2097-12-20T08:00:00Z', rowsRejected: 1 },
};

function serve(periods: readonly unknown[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';
      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (path.endsWith('/calc-subjects/7/periods')) return json(periods);
      if (path.endsWith('/periods/209712/rejections')) {
        return json({
          runId: 52, failed: true, total: 2,
          items: [
            { rowNumber: 1, rowKey: 'EV1', rule: 'no_composition', missingSourceCode: 'TEST_SRC_DOC', missingSourceName: { values: { en: 'Test composition' } } },
            { rowNumber: 2, rowKey: 'EV2', rule: 'row.Volume < 0', missingSourceCode: null, missingSourceName: null },
          ],
        });
      }
      if (path.includes('/results')) return json({ items: [], truncated: false });
      return json(null);
    }),
  );
}

async function show(): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <JobTrackerProvider>
            <CalcSubjectPanel subject={Subject} canRun canApprove reportDatasetsPath="/admin/report-datasets" />
          </JobTrackerProvider>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('відхилені рядки й місяць без результату', () => {
  it('місяць, де всі прогони відхилено, — «No result», погодити нічого', async () => {
    serve([NoResult]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209712')).textContent).toBe('No result');
    expect((screen.getByTestId('flaring-approve-209712') as HTMLButtonElement).disabled).toBe(true);
    expect((await screen.findByTestId('flaring-last-failed-note')).textContent).toBe(
      `The calculation for ${formatPeriodKey(209712)} gave no result: the methodology rejected every row. The reasons are under «Rejected rows».`,
    );
  });

  it('старіші числа після невдалого прогону позначено', async () => {
    serve([Earlier]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209711')).textContent).toBe('Last run failed');
    expect((await screen.findByTestId('flaring-last-failed-note')).textContent).toContain('come from an earlier calculation');
  });

  it('кожен відхилений рядок — з перекладеною причиною: джерело й місяць або правило', async () => {
    serve([NoResult]);
    await show();

    fireEvent.click(await screen.findByTestId('flaring-rejected-209712'));
    const dialog = await screen.findByRole('dialog', { name: `Rejected rows for ${formatPeriodKey(209712)}` });
    const row1 = (await within(dialog).findByText('EV1')).closest('tr');
    const row2 = within(dialog).getByText('EV2').closest('tr');

    expect(row1?.textContent).toContain(
      `No data in the source document «Test composition» for ${formatPeriodKey(209712)}: the row was not calculated.`,
    );
    expect(row1?.textContent).not.toContain('no_composition');
    expect(row2?.textContent).toContain('The row was rejected by a methodology rule: row.Volume < 0');
  });
});
