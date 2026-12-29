import { useSyncExternalStore, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { DocumentGrid } from '@/features/grid/DocumentGrid';
import { resetPending } from '@/features/grid/pendingStore';
import { resetSliceReadMarks } from '@/features/grid/sliceReadMarks';
import { followRecalculation } from '@/features/grid/useCellPatch';
import { useSheetActions } from '@/features/workflow/SheetActions';
import { testTheme } from '@/test/render';
import { noteSavedCells, resetSavedCells } from '../../issues/savedEdits';
import { useDocumentIssues } from '../../issues/useDocumentIssues';
import { CalcStatusChip } from '../CalcStatusChip';
import type { CalcActiveJob, DocumentCalcStatus } from '../calcStatusModel';
import { calcStatusKey } from '../useDocumentCalcStatus';

/**
 * F80 (the owner's screen): the line above the table said «Recalculated 1:35 PM» while the header said «Recalculating…» and «Wait:
 * recalculating». The chip, the button and the grid are the real ones; `fetch`, RevoGrid and the save itself are replaced.
 */
vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: () => <div data-testid="revogrid-stub" /> }));

/** The job of the last edit made in the table. */
const edit = vi.hoisted(() => {
  const listeners = new Set<() => void>();
  let id: string | null = null;
  return {
    get: () => id,
    set: (next: string | null) => {
      id = next;
      for (const listener of listeners) listener();
    },
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
    listeners,
  };
});

vi.mock('@/features/grid/useCellPatch', async () => {
  const actual = await vi.importActual<typeof import('@/features/grid/useCellPatch')>('@/features/grid/useCellPatch');
  return {
    ...actual,
    useCellPatch: () => ({
      patch: vi.fn(), rowVersions: {}, isPending: false, conflicts: [], moreConflicts: 0, status: 'saved',
      recalculationJobId: useSyncExternalStore(edit.subscribe, edit.get),
    }),
  };
});

const March = 202603;
const Me = {
  denies: [], grants: { 'Project:7': 'Submit' }, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Document.View'],
  simulatedForUserId: null, userId: 9, userName: 'author',
};

/** The automatic job of the methodologies of one month: nobody's, as the server queues it. */
const auto = (month: number, state: 'Queued' | 'Running' = 'Running'): CalcActiveJob => ({
  jobId: `auto-${String(month)}`, state, kind: 'auto', percent: 0, queuePosition: state === 'Queued' ? 1 : null, estimatedStartAt: null,
  stepDone: null, stepTotal: null, currentPeriodKey: month, queuedAt: null, startedAt: null, own: false, startedByDisplayName: null,
});

const Idle: DocumentCalcStatus = {
  documentId: 1, periodKey: March, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null,
  staleMonths: [], activeJobs: [], calculatedAt: '2026-12-01T10:00:00Z', lastFailure: null,
};
const dto = (jobs: CalcActiveJob[], over: Partial<DocumentCalcStatus> = {}): DocumentCalcStatus => ({ ...Idle, activeJobs: jobs, ...over });

const slice: TableSliceDto = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: March, tableInstanceId: 1,
  columns: [{
    code: 'C1', dataType: 'Decimal', defaultValue: null, displayFormat: null, header: 'C1', id: 1, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null,
  }],
  rows: [{ cells: { C1: 1 }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const pause = async (ms = 20): Promise<void> => {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
};

const OwnJob = 'f177-own';

let nextDocument = 7_000;
let nextJob = 0;

/** The state of the chip and the button as `DocumentActionBar` gives them. */
function Head({ documentId }: { readonly documentId: number }): JSX.Element {
  const model = useSheetActions({ documentId, sheetDefId: 42, periodKey: March, state: 'Draft', lock: null });
  const own = model.recalculate;
  return (
    <>
      <CalcStatusChip
        documentId={documentId} periodKey={March} card={{ resultsStale: null, resultsStaleSince: null }}
        local={{ running: own?.running === true && !own.queued, queued: own?.queued === true, failed: own?.failed ?? null }} recalculate={null} quiet
      />
      <span data-testid="wait" data-reason={model.submit?.blockedReason ?? 'none'}>{model.submit?.waitText ?? 'none'}</span>
      <button type="button" data-testid="recalculate" onClick={own?.run}>-</button>
    </>
  );
}

function Page({ documentId }: { readonly documentId: number }): JSX.Element {
  useDocumentIssues({ documentId, periodKey: March, yearLayout: false, tables: [], messages: null, calc: [], activeCopyId: null });
  return (
    <>
      <Head documentId={documentId} />
      <DocumentGrid documentId={documentId} tableInstanceId={1} tableDefId={1} periodKey={March} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
    </>
  );
}

interface Server {
  status: DocumentCalcStatus;
  /** `GET calc-status` answers this instead of the state. */
  calcStatus: (() => Promise<Response>) | null;
  /** The formulas of an edit have ended; the state of `settle` is read then. */
  settle: (() => Promise<Response>) | null;
  job: Response | (() => Response);
  /** State of the recalculation started with the button. */
  own: 'Queued' | 'Running' | 'Succeeded';
  calls: string[];
}

async function open(first: DocumentCalcStatus = Idle) {
  const documentId = (nextDocument += 1);
  const server: Server = { status: first, calcStatus: null, settle: null, job: () => json({ state: 'Succeeded', writtenCount: 0 }), own: 'Running', calls: [] };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    server.calls.push(url);
    if (url.includes('/api/v1/me')) return json(Me);
    if (url.includes('/calc-status')) return server.calcStatus === null ? json(server.status) : server.calcStatus();
    if (url.endsWith('/recalculate')) return json({ jobId: OwnJob, skipped: [] }, 202);
    if (url.includes(`/api/v1/jobs/${OwnJob}`)) return json({ state: server.own, writtenCount: 0 });
    if (url.includes('/settle')) return server.settle === null ? json({ job: { state: 'Succeeded', writtenCount: 0 }, calcStatus: server.status }) : server.settle();
    if (url.includes('/api/v1/jobs/')) return typeof server.job === 'function' ? server.job() : server.job;
    if (url.includes('/tables/1')) return json(slice);
    if (url.includes('submission-target')) return json(null);
    return json([]);
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', documentId, March], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: documentId, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
  const view = render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <Page documentId={documentId} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  await waitFor(() => expect(client.getQueryData(calcStatusKey(documentId, March))).toBeDefined());

  return {
    documentId,
    client,
    server,
    view,
    /** The person saves a cell; `followed` - the follower waits on the server (`settle`), otherwise only the grid asks for the job. */
    save: async (followed = true): Promise<string> => {
      const jobId = `f80-${String((nextJob += 1))}`;
      act(() => {
        noteSavedCells(documentId, 1, March, [{ rowKey: 'r1', cells: [{ columnCode: 'C1' }] }]);
        if (followed) followRecalculation(client, jobId, documentId, March, { settle: true });
        edit.set(jobId);
      });
      await pause();
      return jobId;
    },
    /** The next answer of `calc-status`, as the chip gets it. */
    say: async (status: DocumentCalcStatus) => {
      server.status = status;
      await act(async () => {
        await client.refetchQueries({ queryKey: calcStatusKey(documentId, March), exact: true });
      });
      await pause();
    },
  };
}

const line = (): string | null => document.querySelector('[data-recalc-status]')?.getAttribute('data-recalc-status') ?? null;
const lineText = (): string => document.querySelector('[data-recalc-status]')?.textContent ?? '';
const waits = (): string => screen.getByTestId('wait').textContent ?? '';
const reason = (): string => screen.getByTestId('wait').getAttribute('data-reason') ?? '';

function gate<T>(): { readonly promise: Promise<T>; readonly open: (value: T) => void } {
  let release: (value: T) => void = () => undefined;
  const promise = new Promise<T>((resolve) => {
    release = resolve;
  });
  return { promise, open: (value) => release(value) };
}

/** Everything the line has said since. */
function listen(): { readonly said: string[]; readonly stop: () => void } {
  const said: string[] = [];
  const note = (): void => {
    const now = line();
    if (now !== null && said.at(-1) !== now) said.push(now);
  };
  note();
  const observer = new MutationObserver(note);
  observer.observe(document.body, { subtree: true, childList: true, attributes: true });
  return { said, stop: () => observer.disconnect() };
}

beforeEach(() => {
  edit.set(null);
  resetSliceReadMarks();
  resetSavedCells();
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('F80: the line above the table and the header say the same', () => {
  it("the owner's case: the formulas are ready, the methodologies still run - not «Recalculated»; it comes with the end of the last job, together with the button", async () => {
    const page = await open();
    const heard = listen();
    page.server.status = dto([auto(March), auto(202604, 'Queued')], { resultsStale: true });
    await page.save();

    await waitFor(() => expect(screen.getByTestId('calc-status').getAttribute('data-calc-status')).toBe('running'));
    expect(waits()).toContain('document.head.waitRecalculating');
    await waitFor(() => expect(line()).toBe('calculating'));
    expect(lineText()).toBe('⟦grid.formulasReady.calculating⟧');
    expect(reason(), 'the button gives the reason with the same sentence').toBe(`⟦document.notices.submitWaitsFor (what=${lineText()})⟧`);
    expect(heard.said, 'before the last job has ended').not.toContain('succeeded');

    await page.say(dto([], { calculatedAt: '2026-12-01T10:05:00Z' }));
    await waitFor(() => expect(line()).toBe('succeeded'));
    expect(waits()).toBe('none');
    expect(reason()).toBe('none');
    heard.stop();
  });

  it('F177: a recalculation started with the button - the line does not say «Recalculated» while the header says «Recalculating»', async () => {
    const page = await open();
    await page.save();
    await waitFor(() => expect(line()).toBe('succeeded'));
    const both: string[] = [];
    const note = (): void => {
      const header = document.querySelector('[data-calc-status]')?.getAttribute('data-calc-status') ?? 'none';
      if ((header === 'running' || header === 'queued') && line() === 'succeeded') both.push(header);
    };
    const observer = new MutationObserver(note);
    observer.observe(document.body, { subtree: true, childList: true, attributes: true });
    const header = (): string | null => screen.queryByTestId('calc-status')?.getAttribute('data-calc-status') ?? null;

    // The server has the job, and the last answer of `calc-status` does not know it yet.
    fireEvent.click(screen.getByTestId('recalculate'));
    await waitFor(() => expect(header()).toBe('running'), { timeout: 10_000 });
    expect(line(), 'the job has begun').toBe('calculating');

    // It has ended for `calc-status`, and the job itself is asked only after that.
    await page.say(dto([], { calculatedAt: '2026-12-01T10:05:00Z' }));
    expect(header()).toBe('running');
    expect(line(), 'the end is seen by one of the two').toBe('calculating');

    page.server.own = 'Succeeded';
    await page.say(dto([], { calculatedAt: '2026-12-01T10:05:00Z' }));
    await waitFor(() => expect(line()).toBe('succeeded'));
    expect(header()).not.toBe('running');
    expect(both, 'both at once').toEqual([]);
    observer.disconnect();
  });

  it('only the jobs of other months are left: the table and the button wait and name them', async () => {
    const page = await open();
    page.server.status = dto([auto(March), auto(202604, 'Queued')], { resultsStale: true });
    await page.save();
    await page.say(dto([auto(202604), auto(202605, 'Queued')]));

    await waitFor(() => expect(line()).toBe('otherMonths'));
    expect(lineText()).toBe('⟦grid.formulasReady.otherMonths⟧');
    expect(waits()).toBe('⟦document.head.waitOtherMonths⟧');
    expect(reason()).toBe(`⟦document.notices.submitWaitsFor (what=${lineText()})⟧`);

    await page.say(dto([]));
    await waitFor(() => expect(line()).toBe('succeeded'));
    expect(waits()).toBe('none');
  });

  it('a page of the whole year: the line speaks of every month, and the button says the same sentence', async () => {
    const page = await open(dto([], { year: 2026 }));
    page.server.status = dto([auto(202604), auto(202605, 'Queued')], { year: 2026, resultsStale: true });
    await page.save();

    await waitFor(() => expect(line()).toBe('calculating'));
    expect(reason()).toBe(`⟦document.notices.submitWaitsFor (what=${lineText()})⟧`);
    expect(waits()).not.toContain('waitOtherMonths');
  });

  it('an answer the server read earlier and that comes later changes nothing: neither the line nor the button', async () => {
    const page = await open();
    const settled = gate<Response>();
    page.server.settle = () => settled.promise;
    await page.save();
    await page.say(Object.assign(dto([], { calculatedAt: '2026-12-01T10:05:00Z' }), { readAt: '2026-12-01T10:05:01Z' }));
    const heard = listen();

    const older = Object.assign(dto([auto(March)], { resultsStale: true }), { readAt: '2026-12-01T10:05:00Z' });
    await act(async () => settled.open(json({ job: { state: 'Succeeded', writtenCount: 0 }, calcStatus: older })));

    await waitFor(() => expect(line()).toBe('succeeded'));
    expect(heard.said).not.toContain('calculating');
    expect(waits()).toBe('none');
    heard.stop();
  });

  it('the job of the methodologies failed: the end is not «Recalculated»', async () => {
    const page = await open();
    page.server.status = dto([auto(March)], { resultsStale: true });
    await page.save();
    const heard = listen();
    await page.say(dto([], {
      resultsStale: true,
      lastFailure: { jobId: 'auto-202603', failedAt: '2026-12-01T10:05:00Z', errorCode: 'ECR-SYS-0500', correlationId: 'c', kind: 'auto', own: false },
    }));

    await waitFor(() => expect(line()).toBe('failedAfter'));
    expect(lineText()).toBe('⟦grid.formulasReady.failed⟧');
    expect(heard.said).not.toContain('succeeded');
    heard.stop();
  });

  it('a month was not calculated and nothing runs any more (the header: out of date): not «Recalculated» either', async () => {
    const page = await open();
    page.server.status = dto([auto(March)], { resultsStale: true });
    await page.save();
    await page.say(dto([], { resultsStale: true }));

    await waitFor(() => expect(line()).toBe('stale'));
    expect(lineText()).toBe('⟦grid.formulasReady.stale⟧');
  });

  it('a document without methodologies: «Recalculated» right after the formulas, no request more', async () => {
    const page = await open(dto([], { calculatedAt: null }));
    page.server.calls.length = 0;
    await page.save();

    await waitFor(() => expect(line()).toBe('succeeded'));
    expect(page.server.calls.filter((url) => url.includes('/calc-status'))).toEqual([]);
  });

  it('several edits in a row: the end of the formulas of the second one does not hide the run of the first', async () => {
    const page = await open();
    page.server.status = dto([auto(March)], { resultsStale: true });
    await page.save();
    await waitFor(() => expect(line()).toBe('calculating'));
    const heard = listen();
    await page.save();
    await waitFor(() => expect(line()).toBe('calculating'));
    await page.say(dto([auto(March, 'Queued')], { resultsStale: true }));
    expect(line()).toBe('calculating');
    expect(heard.said).not.toContain('succeeded');
    heard.stop();

    await page.say(dto([]));
    await waitFor(() => expect(line()).toBe('succeeded'));
  });

  it('the answer to an older question comes after the end of the formulas: the job is not lost', async () => {
    const page = await open();
    const asked = gate<Response>();
    page.server.calcStatus = () => asked.promise;
    void act(() => void page.client.refetchQueries({ queryKey: calcStatusKey(page.documentId, March), exact: true }));
    page.server.status = dto([auto(March)], { resultsStale: true });
    await page.save();
    await waitFor(() => expect(line()).toBe('calculating'));
    const heard = listen();
    page.server.calcStatus = null;
    asked.open(json(Idle));
    await pause();

    expect(line()).toBe('calculating');
    expect(waits()).not.toBe('none');
    expect(heard.said).not.toContain('succeeded');
    heard.stop();
  });

  it('without `settle` the header is asked after the formulas: late - still «Recalculating», failed - says that it is not known', async () => {
    const page = await open();
    const heard = listen();
    const late = gate<Response>();
    page.server.calcStatus = () => late.promise;
    await page.save(false);
    await pause();
    expect(line()).toBe('running');

    page.server.calcStatus = () => Promise.resolve(json({ status: 500, title: 'boom' }, 500));
    late.open(json({ status: 500, title: 'boom' }, 500));
    await waitFor(() => expect(line()).toBe('unread'));
    expect(lineText()).toBe('⟦grid.formulasReady.unread⟧');
    expect(heard.said).not.toContain('succeeded');
    heard.stop();

    page.server.calcStatus = null;
    await page.say(dto([]));
    await waitFor(() => expect(line()).toBe('succeeded'));
  });

  it('no permission to see jobs: the line says nothing rather than «Recalculated»', async () => {
    const page = await open();
    const heard = listen();
    const denied = (): Response => json({ title: 'No', status: 403, errorCode: 'ECR-AUTH-0403', correlationId: 'c1' }, 403);
    page.server.settle = () => Promise.resolve(denied());
    page.server.job = denied;
    page.server.status = dto([auto(March)], { resultsStale: true });
    await page.save();
    await pause(100);

    expect(line()).toBeNull();
    expect(heard.said).not.toContain('succeeded');
    heard.stop();
  });

  it('opened while a job already runs: nothing about an edit, before the end and after it', async () => {
    const page = await open(dto([auto(March)], { resultsStale: true }));
    await waitFor(() => expect(waits()).toContain('document.head.waitRecalculating'));
    expect(line()).toBeNull();
    await page.say(dto([]));
    expect(line()).toBeNull();
    expect(waits()).toBe('none');
  });

  it('20 openings with a job running: nothing goes on asking after the page is closed', async () => {
    for (let i = 0; i < 20; i += 1) {
      const page = await open();
      page.server.status = dto([auto(March)], { resultsStale: true });
      await page.save();
      await waitFor(() => expect(line()).toBe('calculating'));
      page.view.unmount();
      expect(edit.listeners.size).toBe(0);
      expect(page.client.getQueryCache().getAll().filter((query) => query.getObserversCount() > 0), 'observers left').toEqual([]);
      if (i < 19) {
        edit.set(null);
        continue;
      }
      page.server.calls.length = 0;
      await pause(2_500);
      expect(page.server.calls).toEqual([]);
    }
  }, 30_000);
});
