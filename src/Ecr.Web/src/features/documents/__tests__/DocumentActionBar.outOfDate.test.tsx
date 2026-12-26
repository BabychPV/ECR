import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { NarrowScreenQuery } from '@/shared/narrowScreen';
import { showWarning } from '@/shared/ui/notify';
import { calcStatusKey } from '../calcStatus/useDocumentCalcStatus';
import { DocumentActionBar } from '../DocumentActionBar';

/**
 * H01: a sheet with a number older than what it is made of is refused by the server (`ECR-SUB-4221`). The server says so already in
 * `submission-target`, with the text of the refusal; the person hears it before the click.
 */
vi.mock('@/shared/ui/notify', async (original) => ({ ...(await original<typeof import('@/shared/ui/notify')>()), showWarning: vi.fn() }));

const Jan = 202601;
const Feb = 202602;
const Own = 'err.ECR-SUB-4221.staleMethodologyResults';
const OtherMonths = 'err.ECR-SUB-4221.staleSourceMonths';
const Text = 'It uses numbers of other months, and those are out of date.';

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let messageKey: string | null = null;
let targetReads = 0;
let recalculations = 0;

const calcStatus = (staleMonths: readonly number[], calculatedAt = '2026-01-05T00:00:00Z'): unknown => ({
  documentId: 1, periodKey: Jan, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null, activeJobs: [],
  calculatedAt, lastFailure: null, staleMonths: staleMonths.map((periodKey) => ({ periodKey, recalculable: true, lockedReason: null })),
});

function show(key: string | null, target = Jan): QueryClient {
  messageKey = key;
  targetReads = 0;
  recalculations = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [], grants: { 'Project:7': 'Submit' }, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: ['Document.View'], simulatedForUserId: null, userId: 9, userName: 'author',
        });
      }
      if (url.includes('/submission-target')) {
        targetReads += 1;
        const outOfDate = messageKey === null ? null : { message: Text, messageKey, ruleCode: 'SUBMIT', severity: 'Error', tableDefId: 0, rowKey: null, columnCode: null, blocksSave: false };
        return json({
          targetPeriodKey: target, nextPeriodKey: null, monthColumns: [],
          periods: [{ periodKey: target, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: null, neverCalculated: false, outOfDate }],
        });
      }
      if (init?.method === 'POST' && url.includes('/recalculate')) {
        recalculations += 1;
        return json({ jobId: 'job-1' }, 202);
      }

      return json(null);
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, Jan], {
    businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' },
  });
  client.setQueryData(calcStatusKey(1, Jan), calcStatus([202512]));
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentActionBar
          documentId={1} periodKey={Jan} sheetDefId={42} sheetCode="S1" sheetName="Water" state="Draft" lock={null} readOnly={false} language="en"
          canImport={false} canExport={false} validate={{ loading: false, run: () => undefined }} documentItems={[]} yearLayout={false}
          decideMonth={null} recalculatedAfterSubmission={false}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

async function blockedSubmit(): Promise<{ readonly submit: HTMLElement; readonly why: string }> {
  const submit = await screen.findByTestId('document-submit');
  await waitFor(() => expect(submit.getAttribute('data-blocked-by')).toBe('server'));
  expect(submit.getAttribute('aria-disabled')).toBe('true');

  return {
    submit,
    why: (submit.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '').join(' '),
  };
}

/** The click says the same as the hint of the button. */
async function clickSays(submit: HTMLElement, reason: string): Promise<void> {
  fireEvent.click(submit);
  await waitFor(() => expect(showWarning).toHaveBeenCalled());
  expect(vi.mocked(showWarning).mock.calls).toEqual([[reason]]);
}

const available = (): Promise<void> =>
  waitFor(() => expect(screen.getByTestId('document-submit').getAttribute('aria-disabled')).toBeNull());

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(showWarning).mockClear();
});

describe('Submit of a sheet with an old number', () => {
  it('says the text of the refusal before the click and offers no recalculation that would not help', async () => {
    show(OtherMonths);
    expect((await blockedSubmit()).why).toContain(Text);
    expect(screen.getByTestId('document-head-block-reason').textContent).toContain('calcResults.outOfDateTitle');
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
  });

  it('offers the recalculation when the results of the month itself are old', async () => {
    show(Own);
    await blockedSubmit();
    fireEvent.click(screen.getByTestId('document-head-recalculate-first'));
    await waitFor(() => expect(recalculations).toBe(1));
  });

  it('sends the person to the month of the button when that is another one, and never says to press the button that calculates the month on screen', async () => {
    show(Own, Feb);
    const { submit, why } = await blockedSubmit();
    const reason = '⟦workflow.submitResultsOld (period=February 2026)⟧ ⟦workflow.submitNeverCalculated.open (period=February 2026)⟧';
    expect(why).toContain(reason);
    expect(why).not.toContain(Text);
    await clickSays(submit, reason);
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
  });

  it('a narrow screen has no button to recalculate: the person is told to use a wider one', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query === NarrowScreenQuery, media: query, onchange: null, addEventListener: () => undefined, removeEventListener: () => undefined,
      addListener: () => undefined, removeListener: () => undefined, dispatchEvent: () => false,
    }));
    show(Own);
    const { submit, why } = await blockedSubmit();
    expect(why).toContain('workflow.submitNeverCalculated.narrow');
    expect(why).not.toContain(Text);
    await clickSays(submit, '⟦workflow.submitResultsOld (period=January 2026)⟧ ⟦workflow.submitNeverCalculated.narrow⟧');
  });

  it('is available again when the other month has been recalculated, without a reload', async () => {
    const client = show(OtherMonths);
    await blockedSubmit();
    const before = targetReads;
    messageKey = null;
    client.setQueryData(calcStatusKey(1, Jan), calcStatus([]));

    await available();
    expect(targetReads).toBe(before + 1);
  });

  it('a click asks the server again: still old - the reason is said, no dialog; repaired elsewhere - the button is available', async () => {
    show(OtherMonths);
    const { submit } = await blockedSubmit();
    fireEvent.click(submit);
    await waitFor(() => expect(showWarning).toHaveBeenCalledWith(Text));
    expect(screen.queryByRole('dialog')).toBeNull();

    messageKey = null;
    fireEvent.click(submit);
    await available();
    expect(showWarning).toHaveBeenCalledTimes(1);
  });

  it('nothing is old: the button is available', async () => {
    show(null);
    await screen.findByTestId('document-submit');
    await available();
  });
});
