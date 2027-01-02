import type { JSX } from 'react';
import { beforeAll, afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { useStatusStale } from '@/features/workflow/statusStale';
import { Catalog, catalogText } from '@/test/__tests__/a11yFixtures';
import { useSheetLiveRefresh } from '../SheetLiveRefresh';
import { seenApprovalRevision, forgetApprovalRevision } from '@/features/workflow/approvalRevision';
import { MemoryRouter } from 'react-router-dom';
import { NoticeLine } from '@/features/documents/notices/NoticeLine';
import { resetNotices } from '@/features/documents/notices/noticeStore';
import { ExecutorStrip } from '@/features/editAssignments/ExecutorStrip';
import { myAssignment } from '@/features/editAssignments/__tests__/fixture';
import { queryKeys } from '@/api/queryKeys';

// The poll and the banners are lazy modules: load them before the tests, so their first import does not race the fake timers.
beforeAll(async () => { await Promise.all([import('../SheetLivePart'), import('../SheetLiveBanners'), import('../statusTransition')]); });

/**
 * LIVE-STATUS: a transition of the sheet by someone else (new `statusRevision` in the change marker) re-reads the
 * state (summary, slices, submission target), holds the action bar disabled until the new state is in, and says
 * "Status changed by <user>: <state>" politely; an unchanged marker (`304` on `If-None-Match`) does nothing.
 * Texts are the REAL seed catalog.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => catalogText(key, params),
}));

const Period = 202610;

const Tables: DocumentTableDto[] = [
  {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 5,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: 'T1',
    tableDefId: 11,
    tableInstanceId: 11,
    tableNameL10n: { values: { en: 'T1' } },
    tableOrdinal: 1,
  },
];

interface Answer {
  readonly status?: number;
  readonly revision: string;
  readonly state: string;
  readonly statusChanged?: boolean;
  /** Another person's DATA change in the same marker response (table 11). */
  readonly dataChanged?: boolean;
}

let answers: Answer[] = [];
let sheetState = 'Draft';
let releaseSummary: (() => void) | null = null;
const changeRequests: Request[] = [];
let summaryReads = 0;

function json(body: unknown, init: ResponseInit = {}): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' }, ...init });
}

function install(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      if (url.pathname.endsWith('/changes')) {
        changeRequests.push(new Request(url, init));
        const answer = answers.shift() ?? { revision: 'r0', state: 'Draft' };
        if (answer.status === 304) return Promise.resolve(new Response(null, { status: 304 }));

        return Promise.resolve(
          json(
            {
              marker: `m-${answer.revision}`,
              changed: answer.dataChanged ?? false,
              lastChangedByUserId: answer.dataChanged === true ? 3 : null,
              lastChangedBy: answer.dataChanged === true ? 'Alice Author' : null,
              lastChangedAt: answer.dataChanged === true ? '2026-11-02T09:59:00Z' : null,
              changedTables: answer.dataChanged === true ? [{ tableCode: 'T1', tableInstanceId: 11 }] : [],
              sheetStatus: answer.state,
              statusRevision: answer.revision,
              statusChanged: answer.statusChanged ?? false,
            },
            { headers: { 'Content-Type': 'application/json', ETag: `"e-${answer.revision}"` } },
          ),
        );
      }
      if (url.pathname.endsWith('/workflow/history')) {
        return Promise.resolve(
          json([
            {
              action: 'Submit',
              approvedBySubmitter: false,
              at: '2026-11-02T10:00:00Z',
              byDisplayName: 'Alice Author',
              fromState: 'Draft',
              reason: null,
              sheetCode: 'S1',
              stepOrdinal: null,
              toState: 'Submitted',
            },
          ]),
        );
      }
      if (url.pathname === '/api/v1/documents/7') {
        summaryReads += 1;
        const body = { id: 7, projectId: 1, sheetStates: { S1: sheetState } };
        // The re-read after a transition waits for the test: actions must stay disabled until it lands.
        if (summaryReads === 1) return Promise.resolve(json(body));

        return new Promise<Response>((resolve) => {
          releaseSummary = () => resolve(json(body));
        });
      }

      return Promise.resolve(json({}));
    }),
  );
}

let client: QueryClient;

function Probe(): JSX.Element {
  const summary = useQuery({
    queryKey: ['document', 7, Period],
    queryFn: async () => (await fetch(`/api/v1/documents/7?periodKey=${String(Period)}`)).json() as Promise<unknown>,
  });
  const live = useSheetLiveRefresh({ documentId: 7, periodKey: Period, tables: Tables });
  const stale = useStatusStale(7, Period);

  return (
    <>
      {live.part}
      {live.banner}
      <span data-testid="summary-ready">{summary.data === undefined ? 'no' : 'yes'}</span>
      <button type="button" data-testid="approve" aria-disabled={stale || undefined}>
        Approve
      </button>
    </>
  );
}

function mount(withLine = false, handedOver = false): void {
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/documents/7']}>
          {withLine && <NoticeLine />}
          {handedOver && <ExecutorStrip documentId={7} periodKey={Period} />}
          <Probe />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function tick(ms: number): Promise<void> {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

const statusBanner = (): HTMLElement | null => document.querySelector('[data-testid="sheet-status-banner"]');
const approveDisabled = (): boolean => document.querySelector('[data-testid="approve"]')?.getAttribute('aria-disabled') === 'true';

// PERF-16: the poll beat carries a ±20 % spread; the middle of the range is exactly 30 s.
beforeEach(() => {
  vi.spyOn(Math, 'random').mockReturnValue(0.5);
  vi.useFakeTimers();
  answers = [];
  sheetState = 'Draft';
  releaseSummary = null;
  changeRequests.length = 0;
  summaryReads = 0;
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  install();
});

afterEach(() => {
  vi.restoreAllMocks();
  cleanup();
  resetNotices();
  client.clear();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('Live status (LIVE-STATUS)', () => {
  it('a new status revision re-reads the state, disables actions until it lands and shows a polite banner', async () => {
    answers = [{ revision: 'r1', state: 'Draft' }, { revision: 'r2', state: 'Submitted', statusChanged: true }];
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    mount();
    await tick(10);
    expect(document.querySelector('[data-testid="summary-ready"]')?.textContent).toBe('yes');
    expect(statusBanner()).toBeNull();
    expect(approveDisabled()).toBe(false);

    // Someone else submits; the next poll carries the new revision.
    sheetState = 'Submitted';
    await tick(30_100);

    const keys = (): string[] => invalidate.mock.calls.map(([filters]) => JSON.stringify(filters?.queryKey));
    expect(keys()).toContain(JSON.stringify(['document', 7, Period]));
    // The summary is being re-read: the action against the old state is not offered.
    expect(approveDisabled()).toBe(true);
    expect(statusBanner()).toBeNull();

    await act(async () => {
      releaseSummary?.();
      await vi.advanceTimersByTimeAsync(10);
    });

    expect(approveDisabled()).toBe(false);
    // The same keys as own workflow actions (`refreshSheetWorkflow`): submission target too.
    expect(keys()).toContain(JSON.stringify(['submission-target', 7]));
    const banner = statusBanner();
    expect(banner?.getAttribute('data-live-status')).toBe('Submitted');
    expect(banner?.textContent).toContain(
      (Catalog['liveStatus.changedBy'] ?? '')
        .replace('{user}', 'Alice Author')
        .replace('{status}', Catalog['status.sheet.Submitted'] ?? ''),
    );
    // Polite live region (the same host as "Updated by").
    const host = document.querySelector('[data-testid="sheet-live-host"]');
    expect(host?.getAttribute('aria-live')).toBe('polite');
    expect(host?.contains(banner ?? null)).toBe(true);
  });

  it('an unchanged marker (304 on If-None-Match) does nothing', async () => {
    answers = [{ revision: 'r1', state: 'Draft' }, { status: 304, revision: 'r1', state: 'Draft' }];
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    mount();
    await tick(10);
    await tick(30_100);

    expect(changeRequests).toHaveLength(2);
    expect(changeRequests[1]?.headers.get('If-None-Match')).toBe('"e-r1"');
    expect(new URL(changeRequests[1]?.url ?? '').searchParams.get('since')).toBe('m-r1');
    expect(invalidate).not.toHaveBeenCalled();
    expect(statusBanner()).toBeNull();
    expect(approveDisabled()).toBe(false);

    // The marker stays: the next poll asks with the same `since`.
    await tick(30_100);
    expect(new URL(changeRequests[2]?.url ?? '').searchParams.get('since')).toBe('m-r1');
  });

  /*
   * ✎ LIVE-STATUS-304 (e2e "a user who does not see the changed table": `200,200,304`): a run of `304`s is the normal
   * idle path — no error, no data banner, no status banner, the poll keeps going with the same `ETag` and still sees
   * the next real transition. Mutation: `isFinalChangesError` also stops on `304` (or `pollSheetChanges` via plain
   * `apiFetch`, no `If-None-Match`) → red.
   */
  it('a run of 304s keeps polling with the same ETag and still catches the next transition', async () => {
    answers = [
      { revision: 'r1', state: 'Draft' },
      { status: 304, revision: 'r1', state: 'Draft' },
      { status: 304, revision: 'r1', state: 'Draft' },
      { revision: 'r2', state: 'Submitted', statusChanged: true },
    ];
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    mount();
    await tick(10);
    await tick(30_100);
    await tick(30_100);

    expect(changeRequests).toHaveLength(3);
    expect(changeRequests.slice(1).map((request) => request.headers.get('If-None-Match'))).toEqual(['"e-r1"', '"e-r1"']);
    expect(invalidate).not.toHaveBeenCalled();
    expect(statusBanner()).toBeNull();
    expect(document.querySelector('[data-testid="sheet-live-banner"]')).toBeNull();

    sheetState = 'Submitted';
    await tick(30_100);
    expect(changeRequests).toHaveLength(4);
    expect(invalidate).toHaveBeenCalled();
    await act(async () => {
      releaseSummary?.();
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(statusBanner()?.getAttribute('data-live-status')).toBe('Submitted');
  });

  /*
   * ✎ e2e-stand RC b18 (liveStatus.spec): edit A, marked by the previous poll ("Updated by A", priority 5), and the state transition
   * after submission were published with the SAME priority — "Status changed by A: Submitted" hid behind "+1 more", B did not
   * see that the sheet now awaits their decision. Mutation: `priority={5}` in live-status — red.
   */
  it('on the page notice line a status transition wins over an earlier «Updated by» of the same user', async () => {
    answers = [
      { revision: 'r1', state: 'Draft' },
      { revision: 'r1', state: 'Draft', dataChanged: true },
      { revision: 'r2', state: 'Submitted', statusChanged: true },
    ];
    mount(true);
    await tick(10);
    await tick(30_100);
    expect(document.querySelector('[data-notice-shown^="live-change:"]')).not.toBeNull();

    sheetState = 'Submitted';
    await tick(30_100);
    await act(async () => {
      releaseSummary?.();
      await vi.advanceTimersByTimeAsync(10);
    });

    const line = document.querySelector('[data-testid="document-notice-line"]');
    expect(line?.getAttribute('data-notice-top')).toMatch(/^live-status:/);
    const shown = line?.querySelector('[data-testid="notice-live-status"]');
    expect(shown?.getAttribute('data-live-status')).toBe('Submitted');
    expect(document.querySelector('[data-testid="document-notice-more"]')).not.toBeNull();
  });

  /*
   * F444: the person a month was handed over to has that reminder in the line from the opening of the page. "Updated by A" came
   * later with the same priority and stayed behind "+1 more". Mutation: `priority={5}` in ExecutorStrip - red.
   */
  it('on the page notice line another person\'s change is shown before the reminder of a month handed over', async () => {
    client.setQueryData(queryKeys.editAssignments.mine(), { assignedToMe: [myAssignment({ assignmentId: 11, documentId: 7 })], awaitingMyValidation: [], sentByMe: [] });
    answers = [
      { revision: 'r1', state: 'Draft' },
      { revision: 'r1', state: 'Draft', dataChanged: true },
    ];
    mount(true, true);
    await tick(10);
    expect(document.querySelector('[data-testid="notice-executor"]')).not.toBeNull();

    await tick(30_100);

    const line = document.querySelector('[data-testid="document-notice-line"]');
    expect(line?.getAttribute('data-notice-top')).toMatch(/^live-change:/);
    expect(line?.querySelector('[data-testid="notice-live-change"]')).not.toBeNull();
    expect(document.querySelector('[data-testid="document-notice-more"]')).not.toBeNull();
  });

  /*
   * ✎ fx-livestatus-409: BL-1 guard. A transition that arrives together with foreign data is NOT what the approver saw —
   * the revision stays unacknowledged until the sheet is refreshed (then it is). Mutation: acknowledge on `statusChanged`
   * while `behind` → red.
   */
  it('BL-1: a transition that comes with foreign data is not acknowledged until the sheet is refreshed', async () => {
    answers = [{ revision: 'r1', state: 'Draft' }, { revision: 'r2', state: 'Submitted', statusChanged: true, dataChanged: true }];
    mount();
    await tick(10);
    expect(seenApprovalRevision(7, 5, Period, null)).toBe('r1');

    sheetState = 'Submitted';
    await tick(30_100);

    expect(seenApprovalRevision(7, 5, Period, null)).toBe('r1');
    forgetApprovalRevision(7, 5, Period, null);
  });

  /*
   * ✎ fx-livestatus-409: Submitted and then Rejected within one beat — the re-read for the first already brought
   * "Rejected" into the summary, so `shown === state` and the second notice was lost. Mutation: `before = shown` → red.
   */
  it('a fast follow-up transition (the summary already shows it) still gets its own notice', async () => {
    answers = [
      { revision: 'r1', state: 'Draft' },
      { revision: 'r2', state: 'Submitted', statusChanged: true },
      { revision: 'r3', state: 'Rejected', statusChanged: true },
    ];
    mount();
    await tick(10);

    sheetState = 'Rejected';
    await tick(30_100);
    await act(async () => {
      releaseSummary?.();
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(statusBanner()?.getAttribute('data-live-status')).toBe('Submitted');

    await tick(30_100);
    await act(async () => {
      releaseSummary?.();
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(statusBanner()?.getAttribute('data-live-status')).toBe('Rejected');
  });
});
