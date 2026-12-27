import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { showWarning } from '@/shared/ui/notify';
import { calcStatusKey } from '../calcStatus/useDocumentCalcStatus';
import { submissionTargetKey } from '@/features/workflow/api';
import { NarrowScreenQuery } from '@/shared/narrowScreen';
import { DocumentActionBar } from '../DocumentActionBar';
import type { DocumentLock } from '../documentLock';

/**
 * A sheet nobody has calculated for the month is refused by the server (`ECR-SUB-4221.neverCalculated`). The person hears it before the
 * click: the button is unavailable and says why, and the action that helps is beside it for those who may run it.
 */
vi.mock('@/shared/ui/notify', async (original) => ({ ...(await original<typeof import('@/shared/ui/notify')>()), showWarning: vi.fn() }));

const Jan = 202601;
const Feb = 202602;

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let never = true;
let targetReads = 0;
/** The answer about the submission waits for it, when set. */
let targetAnswer: Promise<void> | null = null;
let recalculations: string[] = [];

function calcStatus(calculatedAt: string | null, jobs: readonly string[] = []): unknown {
  return {
    documentId: 1, periodKey: Jan, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null, staleMonths: [],
    activeJobs: jobs.map((jobId) => ({ jobId, state: 'Running', kind: 'manual', own: true })), calculatedAt, lastFailure: null,
  };
}

interface Options {
  readonly permissions?: readonly string[];
  readonly target?: number;
  readonly lock?: DocumentLock;
  readonly yearLayout?: boolean;
}

function show(options: Options = {}): QueryClient {
  never = true;
  targetReads = 0;
  targetAnswer = null;
  recalculations = [];
  const target = options.target ?? Jan;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [], grants: { 'Project:7': 'Submit' }, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: options.permissions ?? ['Document.View'], simulatedForUserId: null, userId: 9, userName: 'author',
        });
      }
      if (url.includes('/submission-target')) {
        targetReads += 1;
        if (targetAnswer !== null) await targetAnswer;
        return json({
          targetPeriodKey: target, nextPeriodKey: null, monthColumns: [],
          periods: [{ periodKey: target, state: 'Open', sheetStatus: 'Draft', submittable: true, unapprovedSourcePeriodKey: null, neverCalculated: never }],
        });
      }
      if (init?.method === 'POST' && url.includes('/recalculate')) {
        recalculations.push(url);
        return json({ jobId: 'job-1' }, 202);
      }

      return json(null);
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, Jan], {
    businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' },
  });
  client.setQueryData(calcStatusKey(1, Jan), calcStatus(null));
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentActionBar
          documentId={1} periodKey={Jan} sheetDefId={42} sheetCode="S1" sheetName="Water" state="Draft" lock={options.lock ?? null} readOnly={false} language="en"
          canImport={false} canExport={false} validate={{ loading: false, run: () => undefined }} documentItems={[]} yearLayout={options.yearLayout ?? false}
          decideMonth={null} recalculatedAfterSubmission={false}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

async function blockedSubmit(): Promise<string> {
  const submit = await screen.findByTestId('document-submit');
  await waitFor(() => expect(submit.getAttribute('data-blocked-by')).toBe('server'));
  expect(submit.getAttribute('aria-disabled')).toBe('true');
  fireEvent.click(submit);
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(screen.queryByRole('dialog')).toBeNull();

  return (submit.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '').join(' ');
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(showWarning).mockClear();
});

describe('Submit of a sheet never calculated for the month', () => {
  it('says why and offers the recalculation beside the button', async () => {
    show();
    const why = await blockedSubmit();
    expect(why).toContain('workflow.submitNeverCalculated (period=January 2026)');
    expect(why).toContain('workflow.submitNeverCalculated.recalculate');
    const reason = '⟦workflow.submitNeverCalculated (period=January 2026)⟧ ⟦workflow.submitNeverCalculated.recalculate⟧';
    await waitFor(() => expect(vi.mocked(showWarning).mock.calls).toEqual([[reason]]));

    fireEvent.click(screen.getByTestId('document-head-recalculate-first'));
    await waitFor(() => expect(recalculations).toHaveLength(1));
  });

  it('J08: a double click says nothing from the old answer when the sheet is calculated by now', async () => {
    show();
    const submit = await screen.findByTestId('document-submit');
    await waitFor(() => expect(submit.getAttribute('data-blocked-by')).toBe('server'));
    never = false;
    let answer = (): void => undefined;
    targetAnswer = new Promise<void>((resolve) => {
      answer = resolve;
    });

    fireEvent.click(submit);
    fireEvent.click(submit);
    await new Promise((resolve) => setTimeout(resolve, 20));
    answer();

    await waitFor(() => expect(screen.getByTestId('document-submit').getAttribute('aria-disabled')).toBeNull());
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });

  it('is available again as soon as the calculation has ended, without a reload', async () => {
    const client = show();
    await blockedSubmit();
    const before = targetReads;
    never = false;
    client.setQueryData(calcStatusKey(1, Jan), calcStatus(null, ['job-1']));
    await waitFor(() => expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull());
    client.setQueryData(calcStatusKey(1, Jan), calcStatus('2026-01-05T00:00:00Z'));

    await waitFor(() => expect(screen.getByTestId('document-submit').getAttribute('aria-disabled')).toBeNull());
    expect(targetReads).toBe(before + 1);
  });

  it('the calculation of the whole document asks again for the other sheets too, whose answer was read a moment ago', async () => {
    const client = show();
    never = false;
    await screen.findByTestId('document-submit');
    const other = (neverCalculated: boolean): unknown => ({ targetPeriodKey: Jan, monthColumns: [], periods: [{ periodKey: Jan, neverCalculated }] });
    client.setQueryData(submissionTargetKey(1, 43, Jan, null), other(true));
    client.setQueryData(submissionTargetKey(1, 44, Jan, null), other(false));
    client.setQueryData(calcStatusKey(1, Jan), calcStatus('2026-01-05T00:00:00Z'));

    await waitFor(() => expect(client.getQueryState(submissionTargetKey(1, 43, Jan, null))?.isInvalidated).toBe(true));
    expect(client.getQueryState(submissionTargetKey(1, 44, Jan, null))?.isInvalidated).toBe(false);
  });

  it('tells a person without the right whom to ask and offers no action that would refuse them', async () => {
    show({ permissions: [] });
    expect(await blockedSubmit()).toContain('workflow.submitNeverCalculated.ask');
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
    expect(screen.getByTestId('document-head-block-reason').textContent).toContain('document.head.neverCalculated');
  });

  it('sends the person to the other month when the button submits that one', async () => {
    show({ target: Feb });
    expect(await blockedSubmit()).toContain('workflow.submitNeverCalculated.open (period=February 2026)');
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
  });

  it.each([
    ['periodClosed', false],
    ['periodNotOpen', false],
    ['periodClosed', true],
    ['periodNotOpen', true],
  ] as const)('the month on the page is %s, yearly: %s: the way is the month of the button, not another person', async (lock, yearLayout) => {
    show({ target: Feb, lock, yearLayout });
    const why = await blockedSubmit();
    expect(why).toContain('workflow.submitNeverCalculated.open (period=February 2026)');
    expect(why).not.toContain('workflow.submitNeverCalculated.ask');
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
  });

  it('on a narrow screen the way is a wider one, not another person', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query === NarrowScreenQuery, media: query, onchange: null, addEventListener: () => undefined, removeEventListener: () => undefined,
      addListener: () => undefined, removeListener: () => undefined, dispatchEvent: () => false,
    }));
    show();
    const why = await blockedSubmit();
    expect(why).toContain('workflow.submitNeverCalculated.narrow');
    expect(why).not.toContain('workflow.submitNeverCalculated.ask');
    expect(screen.queryByTestId('document-head-recalculate-first')).toBeNull();
  });

  it('without the right the way is another person, also in a closed month', async () => {
    show({ permissions: [], target: Feb, lock: 'periodClosed' });
    expect(await blockedSubmit()).toContain('workflow.submitNeverCalculated.ask');
  });
});
