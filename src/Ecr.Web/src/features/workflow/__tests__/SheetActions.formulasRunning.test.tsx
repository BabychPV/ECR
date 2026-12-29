import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { followRecalculation } from '@/features/grid/useCellPatch';
import { SheetActions } from '../SheetActions';

/**
 * F80: the last number, then "Submit". For the seconds in which the formulas of the edit run, `calc-status` knows no job yet, and the server
 * refuses the submission. The page follows this job itself, so the button says it before the click, and no request is made for it.
 */
const CurrentUser = {
  denies: [], grants: { 'Project:7': 'Submit' }, isSimulation: false, language: 'en', mustChangePassword: false,
  permissions: ['Document.View'], simulatedForUserId: null, userId: 9, userName: 'author',
};
const Period = 202601;
const quiet = { activeJobs: [], staleMonths: [], calculatedAt: '2026-01-01T00:00:00Z', resultsStale: false, lastFailure: null, year: null };

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let answer: (response: Response) => void = () => undefined;
let nextDocument = 300;
let documentId = 0;

/** Another document than in the test before: the page follows one job of a document at a time. */
function show(): QueryClient {
  documentId = nextDocument += 2;
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    if (url.includes('/api/v1/me')) return json(CurrentUser);
    if (url.includes('/settle')) return new Promise<Response>((resolve) => { answer = resolve; });
    return json(null);
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', documentId, Period], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: documentId, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
  client.setQueryData(calcStatusKey(documentId, Period), quiet);
  render(
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <SheetActions documentId={documentId} sheetDefId={42} periodKey={Period} state="Draft" />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );

  return client;
}

const submit = (): Promise<HTMLElement> => screen.findByRole('button', { name: /workflow\.submitPeriod/ });
const isHeld = async (): Promise<boolean> => (await submit()).getAttribute('aria-disabled') === 'true';
const requests = (): number => vi.mocked(fetch).mock.calls.filter(([url]) => !String(url).includes('/settle')).length;

beforeEach(() => {
  answer = () => undefined;
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions while only the formulas of the edit run', () => {
  it('the button waits and says why, without a request; when the formulas end, it comes back', async () => {
    const client = show();
    expect(await isHeld()).toBe(false);
    const before = requests();

    act(() => followRecalculation(client, 'formulas#1', documentId, Period, { settle: true }));

    await waitFor(async () => expect(await isHeld()).toBe(true));
    fireEvent.focus(await submit());
    await waitFor(() => expect(document.body.textContent).toContain('⟦document.notices.submitWaitsFor (what=⟦grid.recalculating⟧)⟧'));
    expect(requests()).toBe(before);

    await act(async () => answer(json({ job: { jobId: 'formulas#1', state: 'Succeeded', writtenCount: 0 }, calcStatus: quiet })));
    await waitFor(async () => expect(await isHeld()).toBe(false));
  });

  it.each([
    ['the job has failed', () => json({ job: { jobId: 'f', state: 'Failed', writtenCount: null }, calcStatus: quiet })],
    ['its state could not be read', () => json({ status: 503, title: 'busy' }, 503)],
  ])('%s: the button comes back', async (_, response) => {
    const client = show();
    act(() => followRecalculation(client, 'formulas#2', documentId, Period, { settle: true }));
    await waitFor(async () => expect(await isHeld()).toBe(true));

    await act(async () => answer(response()));
    await waitFor(async () => expect(await isHeld()).toBe(false));
  });

  it('the methodologies follow the formulas: the button does not come back in between', async () => {
    const client = show();
    act(() => followRecalculation(client, 'formulas#3', documentId, Period, { settle: true }));
    await waitFor(async () => expect(await isHeld()).toBe(true));
    const seen: (string | null)[] = [];
    const button = await submit();
    const observer = new MutationObserver(() => seen.push(button.getAttribute('aria-disabled')));
    observer.observe(button, { attributes: true });

    const run = { jobId: 'm', kind: 'auto', own: false, state: 'Queued', queuePosition: null, stepDone: null, stepTotal: null, currentPeriodKey: Period };
    await act(async () => answer(json({ job: { jobId: 'formulas#3', state: 'Succeeded', writtenCount: 0 }, calcStatus: { ...quiet, activeJobs: [run] } })));
    await waitFor(() => expect(client.isFetching()).toBe(0));
    observer.disconnect();

    expect(await isHeld()).toBe(true);
    expect(seen.filter((value) => value !== 'true')).toEqual([]);
  });

  it('a job of another document does not hold it', async () => {
    const client = show();
    act(() => followRecalculation(client, 'formulas#4', documentId + 1, Period, { settle: true }));
    await act(async () => { await Promise.resolve(); });

    expect(await isHeld()).toBe(false);
    await act(async () => answer(json({ job: { jobId: 'formulas#4', state: 'Succeeded', writtenCount: 0 }, calcStatus: quiet })));
  });
});
