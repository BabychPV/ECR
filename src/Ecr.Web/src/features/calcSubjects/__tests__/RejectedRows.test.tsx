import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { CalcSubjectPanel } from '@/features/calcSubjects/CalcSubjectPanel';
import { rejectionReason } from '@/features/calcSubjects/RejectedRowsDialog';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { JobTrackerProvider } from '@/features/calcSubjects/jobTracker';
import { formatPeriodKey } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ sync-months-outside-project (AC-2, AC-D): a month whose last run failed is never shown as a plain result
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
  const note = async (): Promise<string> => (await screen.findByTestId('flaring-last-failed-note')).textContent ?? '';
  const last = formatPeriodKey(209712);

  it('місяць, де всі рядки відхилено, — «No result» з кількістю, погодити нічого', async () => {
    serve([NoResult]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209712')).textContent).toBe('No result');
    expect((screen.getByTestId('flaring-approve-209712') as HTMLButtonElement).disabled).toBe(true);
    expect(await note()).toBe(
      `The calculation for ${last} gave no result. Source rows rejected: 2. The reasons are under «Rejected rows».`,
    );
  });

  it.each([
    ['sourceProjectMissing', 'No source project of documents is set for 2097. Set it in the calculation settings and recalculate.'],
    ['sourceProjectArchived', 'The source project of documents for 2097 is archived. Set another one in the calculation settings and recalculate.'],
    ['windowClosed', 'The project window closed during the calculation, so its results were not written. An administrator can extend the project window.'],
    [null, 'Recalculate the month; if it happens again, contact the administrator.'],
  ])('збій без відхилених рядків (%s) — справжня причина, а не «відхилено рядки»', async (cause, text) => {
    serve([{ ...NoResult, lastAttempt: { ...NoResult.lastAttempt, rowsRejected: 0, cause } }]);
    await show();

    expect(await note()).toBe(`The calculation for ${last} gave no result. ${text}`);
    expect(screen.queryByTestId('flaring-rejected-209712')).toBeNull();
  });

  it('a month calculated with a gas composition that is not 100 % is marked, the others are not', async () => {
    const composition = { periodKey: 209711, caseEntryId: 5, sum: '97', count: 1, streamName: 'Stream 4', caseName: 'Case A', validFrom: null };
    serve([{ ...Earlier, compositions: [composition] }, { ...NoResult, compositions: null }]);
    await show();

    expect((await screen.findByTestId('flaring-wrong-composition-209711')).textContent).toBe('Gas composition is not 100 %');
    expect(screen.queryByTestId('flaring-wrong-composition-209712')).toBeNull();
  });

  it('старіші числа після невдалого прогону позначено, з причиною', async () => {
    serve([{ ...Earlier, lastAttempt: { ...Earlier.lastAttempt, rowsRejected: 0, cause: 'sourceProjectArchived' } }]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209711')).textContent).toBe('Last run failed');
    expect(await note()).toBe(
      `The last calculation for ${formatPeriodKey(209711)} gave no result. The numbers shown come from an earlier calculation and may not include the latest data. `
      + 'The source project of documents for 2097 is archived. Set another one in the calculation settings and recalculate.',
    );
  });

  it('місяць поза проєктами без результату — сказано це, перерахунку не пропонують', async () => {
    serve([{ ...NoResult, outsideProjects: true, outdatedReason: null, lastAttempt: { ...NoResult.lastAttempt, rowsRejected: 0, cause: null } }]);
    await show();

    expect(await note()).toBe(`${last} belongs to no linked project, so it is not calculated. To calculate it, link a project whose dates cover it.`);
    expect(await note()).not.toContain('Recalculate');
    expect((screen.getByTestId('flaring-recalc-209712') as HTMLButtonElement).disabled).toBe(true);
  });

  it('старі числа місяця поза проєктами — «Out of date», ні погодити, ні перерахувати', async () => {
    serve([{ ...Earlier, outsideProjects: true, outdatedReason: 'OutsideProjects', lastAttempt: { ...Earlier.lastAttempt, runId: 41, failed: false, rowsRejected: 0 } }]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209711')).textContent).toBe('Out of date');
    expect(await note()).toContain('The numbers shown are out of date and are not recalculated.');
    expect((screen.getByTestId('flaring-approve-209711') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-recalc-209711') as HTMLButtonElement).disabled).toBe(true);
  });

  it('після невдалого прогону погодити не можна, перерахувати — можна; кнопка називає причину', async () => {
    serve([{ ...Earlier, outsideProjects: false, outdatedReason: 'LastRunFailed' }]);
    await show();

    const approve = await screen.findByTestId('flaring-approve-209711');
    expect((approve as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-recalc-209711') as HTMLButtonElement).disabled).toBe(false);
    fireEvent.mouseEnter(approve);
    expect(await screen.findByText('The last run failed, so the numbers are out of date. Recalculate the period first, then approve.')).toBeTruthy();
  });

  it('a change that waits for an open project window: the month is out of date and cannot be approved', async () => {
    serve([{ ...Earlier, outsideProjects: false, outdatedReason: 'ChangeNotCalculated', lastAttempt: { ...Earlier.lastAttempt, failed: false, rowsRejected: 0 } }]);
    await show();

    expect((await screen.findByTestId('flaring-last-failed-209711')).textContent).toBe('Out of date');
    expect(await note()).toContain('The system calculates the month by itself at the first synchronization with the window open.');
    expect((screen.getByTestId('flaring-approve-209711') as HTMLButtonElement).disabled).toBe(true);
  });

  it('погоджений місяць, чий прогін упав до погодження, — свій текст, без поради перерахувати', async () => {
    serve([{ ...Earlier, status: 'Approved', approvedAt: '2097-12-21T08:00:00Z', outsideProjects: false, outdatedReason: 'LastRunFailed' }]);
    await show();

    expect(await note()).toBe(
      `${formatPeriodKey(209711)} was approved with the numbers of an earlier calculation: the last calculation before the approval failed. To calculate it again, first return the month to work.`,
    );
  });

  it('рядок без правила методології — перекладена причина, а не англійський текст рушія', async () => {
    serve([]);
    await loadCatalog('en', 'private');
    const text = rejectionReason(
      { rowNumber: 1, rowKey: 'EV1', rule: 'no methodology rule of the stream matched the row', missingSourceCode: null, missingSourceName: null, ruleCode: 'noMethodologyRule' },
      209712,
    );
    expect(text).toBe('No methodology rule matches the row. Check the rules in the calculation settings.');
  });

  it('бракує джерела, але рядок міг відхилити інше правило — видно і джерело, і правило', async () => {
    serve([NoResult]);
    await show();

    fireEvent.click(await screen.findByTestId('flaring-rejected-209712'));
    const dialog = await screen.findByRole('dialog', { name: `Rejected rows for ${last}` });
    const row = (await within(dialog).findByText('EV1')).closest('tr');
    expect(row?.textContent).toContain(`No data in the source document «Test composition» for ${last}.`);
    expect(row?.textContent).toContain('Rejected by the calculation rules: no_composition');
    // Each reason says what to do next.
    expect(row?.textContent).toContain('Fill it in and recalculate the month.');
    expect(row?.textContent).toContain('Correct the row in the source or the rule, then recalculate.');
  });

  it('кожен відхилений рядок — з перекладеною причиною: джерело й місяць або правило', async () => {
    serve([NoResult]);
    await show();

    fireEvent.click(await screen.findByTestId('flaring-rejected-209712'));
    const dialog = await screen.findByRole('dialog', { name: `Rejected rows for ${formatPeriodKey(209712)}` });
    const row1 = (await within(dialog).findByText('EV1')).closest('tr');
    const row2 = within(dialog).getByText('EV2').closest('tr');

    expect(row1?.textContent).toContain(
      `No data in the source document «Test composition» for ${formatPeriodKey(209712)}.`,
    );
    expect(row2?.textContent).toContain('Rejected by the calculation rules: row.Volume < 0');
    expect(row2?.textContent).not.toContain('No data in the source document');
  });
});
