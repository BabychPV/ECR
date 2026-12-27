import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPeriodContext, periodNameOf } from '@/features/documents/documentPeriod';
import { FormulaErrorsBanner } from '@/features/documents/FormulaErrorsBanner';
import { DocumentLockBanner } from '@/features/documents/DocumentLockBanner';
import { calcErrorHint } from '@/features/grid/calcError';
import { lateColumnMark } from '@/features/grid/lateColumn';
import { SheetLog } from '@/features/documents/inspector/SheetLog';
import { LockedRows } from '@/features/documents/inspector/LockedRows';
import { ReopenedMonthsChip } from '@/features/documents/periodReopen/ReopenedMonthsChip';
import { SheetActions } from '@/features/workflow/SheetActions';
import { approvalReasonText, outOfDateLines, type OutOfDateFacts } from '@/features/workflow/outOfDate';
import { WorkflowHistory } from '@/features/workflow/WorkflowHistory';

/**
 * The key of a period is its number in the year: 202602 is February in a project of months and the second quarter in a project of quarters.
 * The document page knows which, so its buttons and sentences must not call the second quarter "February 2026".
 */

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const User = {
  denies: [],
  grants: { 'Project:7': 'Submit' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: 1,
  nameL10n: null,
  projectId: 7,
  sheetCount: 1,
  sheetStates: { S1: 'Draft' },
};

const Until = '2026-11-12T21:00:00Z';

/** Why the numbers were out of date at the approval: the changed period is named. */
const Reason = `outOfDate=${JSON.stringify({ k: 'changed', c: Until, n: 1, h: 0, s: [{ i: 1, s: 'S1', t: null, m: 202602, at: Until, by: 'A', w: 'UserEdit' }] })}`;

const Submitted = {
  at: '2026-07-02T10:00:00Z',
  byDisplayName: 'author',
  fromState: 'Draft',
  periodKey: 202602,
  reason: null,
  sheetCode: 'S1',
  sheetCopyId: null,
  stepOrdinal: null,
  toState: 'Submitted',
};

const LogEntry = {
  at: '2026-07-02T10:00:00Z',
  byDisplayName: 'author',
  kind: 'Workflow',
  periodKey: 202602,
  action: 'Submit',
  origin: 'UserEdit',
  rowKey: null,
  rowLabelL10n: null,
  columnDefId: null,
  columnCode: null,
  columnHeaderL10n: null,
  columnDataType: null,
  tableCode: null,
  tableNameL10n: null,
  oldValue: null,
  newValue: null,
  fromState: null,
  toState: null,
  reason: null,
};

const Places: Record<string, JSX.Element> = {
  'the button that reopens the period of a locked row': (
    <LockedRows
      documentId={1}
      tableDefId={300}
      rows={[
        {
          key: '1:R1:locked',
          tableInstanceId: 1,
          periodKey: 202602,
          rowKey: 'R1',
          rowName: null,
          months: [],
          periodKeys: [202602],
          columns: '',
          columnCode: 'C1',
        },
      ]}
      onSelect={() => undefined}
    />
  ),
  'the banner of a closed period': <DocumentLockBanner lock="periodClosed" periodKey={202602} />,
  'the chip of reopened periods': (
    <ReopenedMonthsChip
      periods={[
        { periodKey: 202601, openUntil: Until },
        { periodKey: 202602, openUntil: Until },
      ]}
      timeZoneId="UTC"
    />
  ),
  'the history of the year': <WorkflowHistory embedded documentId={1} periodKey={202601} year />,
  'the log of a sheet of the year': <SheetLog documentId={1} periodKey={202601} sheet={{ sheetDefId: 42, code: 'S1', name: 'Sheet' }} year />,
  'the errors of formulas': (
    <FormulaErrorsBanner
      userId={9}
      errors={[
        {
          tableCode: 'T',
          sheetCopyId: null,
          rowKey: 'R1',
          rowNumber: 1,
          columnCode: 'C',
          columnHeaderL10n: { values: {} },
          kind: 'Blocked',
          errorCode: '#APPROVED',
          formula: '[A]',
          inputs: null,
          source: { tableCode: 'T', rowKey: 'R1', columnCode: 'A', periodKey: 202602 },
          since: '2026-07-02T10:00:00Z',
          rowLabelL10n: null,
          dependentCount: 1,
        },
      ]}
      total={1}
      tables={[]}
      onOpenCell={() => undefined}
    />
  ),
  'the submit button': <SheetActions documentId={1} sheetDefId={42} periodKey={202602} state="Draft" />,
};

function show(place: JSX.Element, kind: string | null, reason: string | null = null): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) return json(User);
      if (url.includes('period-reopen')) return json({ periodKey: 202602, active: null, canOpen: true, denial: null, defaultOpenUntil: Until });
      if (url.includes('/workflow/history')) return json([{ ...Submitted, reason }]);
      if (url.includes('/activity')) return json({ items: [LogEntry], nextCursor: null });
      return json(null);
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202602], Summary);
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentPeriodContext.Provider value={kind === null ? null : { periodKey: 202602, kind, start: '2026-04-01', end: '2026-06-30' }}>
          {place}
        </DocumentPeriodContext.Provider>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('a period of the document page has its own name', () => {
  it.each(Object.keys(Places))('%s: the second quarter is not February', async (name) => {
    show(Places[name]!, 'Quarterly');

    await waitFor(() => expect(document.body.textContent).toContain('periods.quarterOf (quarter=2, year=2026)'));
    expect(document.body.textContent).not.toMatch(/periods\.month|February|Feb/);
  });

  it.each(Object.keys(Places))('%s: a month keeps its name', async (name) => {
    show(Places[name]!, null);

    await waitFor(() => expect(document.body.textContent).toMatch(/periods\.month|February|Feb/));
    expect(document.body.textContent).not.toContain('periods.quarterOf');
  });
});

describe('a sentence about a cell, a column or an approval names the period of the document', () => {
  const facts: OutOfDateFacts = {
    hash: 'h', state: 'changed', calculatedAt: Until, hiddenSheets: 0, behind: [], registries: [],
    changes: [{ sheetDefId: 1, sheetCode: 'S1', sheetName: { values: {} }, periodKey: 202601, changedAt: Until, changedBy: 'A', cause: 'UserEdit' }],
  };
  const reason = Reason.replace('202602', '202601');
  const source = { tableCode: 'T', rowKey: 'R1', columnCode: 'C', periodKey: 202601 };

  it.each([
    ['Monthly', 'January 2026'],
    ['Quarterly', 'periods.quarterOf (quarter=1, year=2026)'],
    ['Yearly', '2026'],
  ])('%s', (kind, name) => {
    const nameOf = (periodKey: number): string => periodNameOf(periodKey, kind);
    const sentences = [
      calcErrorHint({ kind: 'Blocked', errorCode: '#APPROVED', since: Until, source }, nameOf),
      lateColumnMark({ addedAfterApprovalOf: [202601], isLeftOut: true }, nameOf)?.hint ?? '',
      outOfDateLines(facts, nameOf).join(),
      approvalReasonText(reason, nameOf),
    ];

    for (const text of sentences) {
      expect(text).toContain(name);
      if (kind !== 'Monthly') expect(text).not.toContain('January');
    }
  });

  it('the history of approvals passes the kind on', async () => {
    show(<WorkflowHistory embedded documentId={1} periodKey={202602} />, 'Quarterly', Reason);

    await waitFor(() => expect(document.body.textContent).toContain('workflow.outOfDate.sheet '));
    expect(document.body.textContent).not.toContain('February');
  });
});
