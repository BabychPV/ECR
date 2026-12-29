import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { NothingChangedSinceSubmission } from '@/test/approveDialog';
import { calculationIssuesKey } from '@/features/calculationIssues/api';
import { SheetActions } from '../SheetActions';

/**
 * D-616: a source changed since the approval is no issue that is counted, but who submits or approves has to know it, so both dialogs say it in a
 * line of its own.
 * Mutation: without the line in `issueLines` - both are red.
 */
const Period = 202601;
/** The approval dialog is a piece of its own that is loaded on the click. */
const Slow = { timeout: 60_000 };

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function show(state: 'Draft' | 'Submitted', kind: string): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: { 'Project:7': state === 'Draft' ? 'Submit' : 'Approve' },
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Document.View'],
          simulatedForUserId: null,
          userId: 9,
          userName: 'approver',
        });
      }
      return json(null);
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, Period], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: { S1: state },
  });
  client.setQueryData(calculationIssuesKey(1, Period, null), {
    items: [],
    formulaErrors: null,
    formulaErrorTotal: null,
    sourceIssues: [{ kind, monthNumber: 1 }],
  });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={42} periodKey={Period} state={state} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('a source changed since the approval in the dialogs of a sheet', () => {
  it.each([
    ['Draft', /workflow\.submitPeriod/],
    ['Submitted', /workflow\.approve(Period \(|\W?$)/],
  ] as const)('%s: named with its period, not counted', async (state, button) => {
    show(state, 'SourceChangedAfterApproval');
    fireEvent.click(await screen.findByRole('button', { name: button }));

    const dialog = await screen.findByRole('dialog', undefined, Slow);
    expect(dialog.textContent).toMatch(/workflow\.confirmSourceChanged \(periods=[^)]*2026/);
    expect(dialog.textContent).not.toContain('workflow.confirmIssues');
  }, 90_000);

  it('another issue of the source is counted, as before', async () => {
    show('Draft', 'SourceMonthEmpty');
    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toMatch(/workflow\.confirmIssues \(count=1/);
    expect(dialog.textContent).not.toContain('workflow.confirmSourceChanged');
  });
});
