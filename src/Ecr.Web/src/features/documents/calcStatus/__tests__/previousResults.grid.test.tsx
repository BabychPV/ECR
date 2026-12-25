import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { DocumentGrid } from '@/features/grid/DocumentGrid';
import { loadedSliceOf } from '@/features/grid/paging/pagedRows';
import { resetPending } from '@/features/grid/pendingStore';
import { refreshSlices } from '@/features/grid/sliceCache';
import { resetSliceReadMarks } from '@/features/grid/sliceReadMarks';
import { compactSlice } from '@/features/grid/sliceFetch';
import { applyPatchLocally, followRecalculation } from '@/features/grid/useCellPatch';
import { testTheme } from '@/test/render';
import { useDocumentIssues } from '../../issues/useDocumentIssues';
import { CalcStatusChip } from '../CalcStatusChip';
import type { CalcActiveJob, DocumentCalcStatus } from '../calcStatusModel';
import { calcStatusKey } from '../useDocumentCalcStatus';

/**
 * integ-recalc-atomic-visibility, review of #1433: «previous results shown» stays until the rows ON THE SCREEN are the new ones. The chip,
 * the grid and the re-read at the end of a run are the real ones; only `fetch` and the RevoGrid component are replaced.
 */
vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: () => <div data-testid="revogrid-stub" /> }));

const March = 202603;
const Failure = { jobId: 'j1', failedAt: '2026-12-01T10:00:00Z', errorCode: 'ECR-SYS-0500', correlationId: 'c', kind: 'manual', own: true } as const;

function dto(jobs: CalcActiveJob[], over: Partial<DocumentCalcStatus> = {}): DocumentCalcStatus {
  return {
    documentId: 1, periodKey: March, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null,
    staleMonths: [], activeJobs: jobs, calculatedAt: '2026-12-01T10:00:00Z', lastFailure: null, ...over,
  };
}

/** A year run that calculates `month` now. */
const at = (month: number, over: Partial<CalcActiveJob> = {}): CalcActiveJob => ({
  jobId: 'j1', state: 'Running', kind: 'manual', percent: 30, queuePosition: null, estimatedStartAt: null, stepDone: (month % 100) - 1, stepTotal: 12,
  currentPeriodKey: month, queuedAt: null, startedAt: null, own: true, startedByDisplayName: null, ...over,
});

function slice(total: number, periodKey: number): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey, tableInstanceId: 1,
    columns: [{
      code: 'C1', dataType: 'Decimal', defaultValue: null, displayFormat: null, header: 'C1', id: 1, isReadOnly: false, isRequired: false,
      isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null,
    }],
    rows: [{ cells: { C1: total }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
  };
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

interface Server {
  status: DocumentCalcStatus;
  /** Slice reads so far. */
  slices: number;
  /** The next slice reads fail. */
  fail: boolean;
  /** What the long request of an edit's job brings. */
  settle: unknown;
  /** The next slice reads wait for this. */
  gate: Promise<void> | null;
}

function Page({ periodKey, year }: { readonly periodKey: number; readonly year: boolean }) {
  // The page follows the end of a run and re-reads the slices: no request is added for the chip.
  useDocumentIssues({ documentId: 1, periodKey, yearLayout: year, tables: [], messages: null, calc: [], activeCopyId: null });
  return (
    <>
      <CalcStatusChip
        documentId={1} periodKey={periodKey} card={{ resultsStale: null, resultsStaleSince: null }}
        local={{ running: false, queued: false, failed: null }} recalculate={null} quiet
      />
      <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={periodKey} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
    </>
  );
}

async function open(first: DocumentCalcStatus, periodKey = March) {
  const server: Server = { status: first, slices: 0, fail: false, settle: null, gate: null };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    if (url.includes('/calc-status')) return json(server.status);
    if (url.includes('/settle')) return json(server.settle);
    if (!url.includes('/tables/1')) return json([]);
    server.slices += 1;
    const total = server.slices;
    const failed = server.fail;
    await server.gate;
    return failed ? json({ status: 500, title: 'boom' }, 500) : json(slice(total, periodKey));
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <Page periodKey={periodKey} year={first.year !== null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  await waitFor(() => expect(client.getQueryData(calcStatusKey(1, periodKey))).toBeDefined());
  const opened = server.slices;

  return {
    client,
    server,
    /** Slice reads after the page was opened. */
    reads: () => server.slices - opened,
    /** The next answer of `calc-status`. */
    say: async (status: DocumentCalcStatus) => {
      await pause();
      server.status = status;
      await act(async () => {
        await client.refetchQueries({ queryKey: calcStatusKey(1, periodKey), exact: true });
      });
      await pause();
    },
    /** The person presses «Refresh». */
    refresh: async () => {
      await pause();
      await act(async () => {
        await refreshSlices(client, periodKey, [1]);
      });
      await pause();
    },
  };
}

/** Moments are compared in milliseconds: the next event is really later. */
const pause = async (): Promise<void> => {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 15));
  });
};

function gate(): { readonly wait: Promise<void>; readonly open: () => Promise<void> } {
  let release = (): void => undefined;
  const wait = new Promise<void>((resolve) => {
    release = resolve;
  });
  return {
    wait,
    open: async () => {
      release();
      await pause();
    },
  };
}

const words = (): boolean => screen.queryByTestId('calc-previous-results') !== null;
const description = (): string => {
  const chip = screen.getByTestId('calc-status-chip');
  return document.getElementById(chip.getAttribute('aria-describedby') ?? '')?.textContent ?? '';
};

beforeEach(() => {
  resetSliceReadMarks();
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('previous results shown: until the rows on the screen are read again', () => {
  it('March is open, the run goes on to April, ends, the table is read: the words go only now, with the one re-read there was before', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));

    await page.say(dto([at(202604)]));
    expect(words(), 'the run is in April, the rows of March are old').toBe(true);
    expect(description()).toContain('calcStatus.previousUntilRead');
    expect(page.reads()).toBe(0);

    const reading = gate();
    page.server.gate = reading.wait;
    await page.say(dto([]));
    await waitFor(() => expect(page.reads()).toBe(1));
    expect(words(), 'the run has ended, the rows are being read').toBe(true);
    expect(description()).toContain('calcStatus.previousReading');

    await reading.open();
    await waitFor(() => expect(words()).toBe(false));
    expect(page.reads()).toBe(1);
  });

  it('a re-read during the run counts if it began after the month was passed, and only then', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));

    // Began while March was still being calculated, answered after it was passed: it may have the old numbers.
    const early = gate();
    page.server.gate = early.wait;
    void act(() => void refreshSlices(page.client, March, [1]));
    await waitFor(() => expect(page.reads()).toBe(1));
    await page.say(dto([at(202604)]));
    await early.open();
    expect(words(), 'a read that began before the switch').toBe(true);

    page.server.gate = null;
    await page.refresh();
    await waitFor(() => expect(words()).toBe(false));
    expect(screen.getByTestId('calc-status').getAttribute('data-calc-status')).toBe('running');

    // An own edit changes the cached rows without reading them: they are not old again.
    act(() =>
      applyPatchLocally(
        page.client,
        { documentId: 1, tableInstanceId: 1, periodKey: March, rows: [] } as never,
        { rowVersions: {}, rejected: [], outOfWindow: [] } as never,
      ),
    );
    await pause();
    expect(words(), 'after an own edit').toBe(false);
  });

  it('the new rows wait for the open cell editor: the words stay and say it; gone when the editor closes', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));
    const editor = document.createElement('div');
    editor.className = 'edit-input-wrapper';
    screen.getByTestId('revogrid-stub').append(editor);

    await page.say(dto([]));
    await waitFor(() => expect(page.reads()).toBe(1));
    await pause();
    expect(words()).toBe(true);
    await waitFor(() => expect(description()).toContain('grid.recalculatedHeld'));

    act(() => editor.remove());
    await waitFor(() => expect(words()).toBe(false));
  });

  it('the re-read fails: the words stay and say what to do; gone after «Retry»', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));

    page.server.fail = true;
    await page.say(dto([]));
    await waitFor(() => expect(page.reads()).toBe(1));
    await waitFor(() => expect(description()).toContain('grid.recalculatedNotRead'));
    expect(words()).toBe(true);

    page.server.fail = false;
    fireEvent.click(screen.getAllByRole('button', { name: '⟦common.retry⟧' })[0] as HTMLElement);
    await waitFor(() => expect(words()).toBe(false));
  });

  it('the end of the run comes with the answer to an own edit and its rows: the words go without a read', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));
    page.client.setQueryData(['document-tables', 1, March], [{ tableInstanceId: 1, sheetDefId: 1 }]);
    page.server.status = dto([]);
    page.server.settle = {
      job: { jobId: 'edit-1', state: 'Succeeded', percent: 100, writtenCount: 1, writtenPeriods: [March] },
      calcStatus: dto([]),
      slices: [compactSlice(slice(8, March))],
    };
    await pause();

    act(() => followRecalculation(page.client, 'edit-1', 1, March, { settle: true }));
    await waitFor(() => expect(loadedSliceOf(page.client, { tableInstanceId: 1, periodKey: March })?.rows[0]?.cells['C1']).toBe(8));
    await waitFor(() => expect(words()).toBe(false));
    expect(page.reads()).toBe(0);
  });

  it('a failed or cancelled run does not leave the words for ever', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));

    const reading = gate();
    page.server.gate = reading.wait;
    await page.say(dto([], { resultsStale: true, lastFailure: Failure }));
    await waitFor(() => expect(page.reads()).toBe(1));
    expect(screen.getByTestId('calc-status').getAttribute('data-calc-status')).toBe('failed');
    expect(words()).toBe(true);
    expect(description(), 'the run failed: no new results are being read').toContain('calcStatus.previousAfterFailure');
    expect(description()).not.toContain('calcStatus.previousReading');

    await reading.open();
    await waitFor(() => expect(words()).toBe(false));
  });

  it('a failed run whose rows wait for the open cell editor does not say that the month is recalculated', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));
    const editor = document.createElement('div');
    editor.className = 'edit-input-wrapper';
    screen.getByTestId('revogrid-stub').append(editor);

    await page.say(dto([], { resultsStale: true, lastFailure: Failure }));
    await waitFor(() => expect(page.reads()).toBe(1));
    await pause();
    expect(words()).toBe(true);
    expect(description()).toContain('calcStatus.previousAfterFailure');
    expect(description()).not.toContain('grid.recalculatedHeld');
  });

  it('a run that passed the month and failed later: the new results of the month are being read; so after a cancelled run with an older failure', async () => {
    const page = await open(dto([at(March)]));
    await waitFor(() => expect(words()).toBe(true));
    await page.say(dto([at(202604)]));
    const reading = gate();
    page.server.gate = reading.wait;
    await page.say(dto([], { resultsStale: true, lastFailure: Failure }));
    expect(description()).toContain('calcStatus.previousReading');
    expect(description()).not.toContain('calcStatus.previousAfterFailure');
    await reading.open();
    await waitFor(() => expect(words()).toBe(false));

    await page.say(dto([at(March, { jobId: 'j2' })]));
    await waitFor(() => expect(words()).toBe(true));
    const again = gate();
    page.server.gate = again.wait;
    await page.say(dto([], { resultsStale: true, lastFailure: Failure }));
    expect(description(), 'the failure is of another run').not.toContain('calcStatus.previousAfterFailure');
    await again.open();
  });

  it('a page opened when the run has already passed the month has the new rows: no words', async () => {
    const page = await open(dto([at(202604)]));
    await waitFor(() => expect(screen.getByTestId('calc-status').getAttribute('data-calc-status')).toBe('running'));
    expect(words()).toBe(false);
    await page.say(dto([]));
    await waitFor(() => expect(page.reads()).toBe(1));
    expect(words()).toBe(false);
  });
});

describe('previous results shown: a year document', () => {
  const Anchor = 202601;
  const year = (jobs: CalcActiveJob[]): DocumentCalcStatus => dto(jobs, { periodKey: Anchor, year: 2026 });
  const months = (): string => /calcStatus\.previousMonths \(months=([^)]*)\)/.exec(description())?.[1] ?? '';

  it('names the months that are still old; a re-read takes away the finished ones; gone when none is left', async () => {
    const page = await open(year([at(202610)]), Anchor);
    await waitFor(() => expect(words()).toBe(true));
    // Opened in the middle of the run: the months before October were read already calculated.
    expect(months()).toBe('Oct, Nov, Dec');

    await page.say(year([at(202612)]));
    expect(months(), 'calculated, but the table was not read again').toBe('Oct, Nov, Dec');

    await page.refresh();
    await waitFor(() => expect(months()).toBe('Dec'));

    const reading = gate();
    page.server.gate = reading.wait;
    await page.say(year([]));
    expect(months()).toBe('Dec');
    await reading.open();
    await waitFor(() => expect(words()).toBe(false));
  });
});
