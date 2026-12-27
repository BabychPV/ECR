import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { SheetActions } from '../SheetActions';
import { sourceRefreshText } from '../sourceRefresh';
import { createQueryClient } from '@/app/queryClient';

/**
 * fx-submitted-sheet-source-data: the person who approves sees what changed since the submission, and the decision carries the token
 * of the list on the screen. Numbers that came in between refuse it: the dialog stays, says how many, and shows the new list.
 *
 * ⛔ Mutations (run locally): drop `seenChanges` from the body of `decide` — a) is red; drop the `changedSinceSeen` branch of
 * `onError` — b) is red; drop `confirmDisabled` in `ApproveModal` — c) is red.
 */
const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

const cell = (newValue: string) => ({
  kind: 'CellEdit', at: '2026-01-06T08:00:00Z', byDisplayName: 'system', origin: 'Integration', periodKey: 202601, rowKey: 'R1',
  rowLabelL10n: { values: { en: 'Unit 4' } }, columnDefId: 5, columnCode: 'FLOW', columnHeaderL10n: null, columnDataType: 'Decimal',
  tableCode: 'T1', tableNameL10n: null, oldValue: '4', newValue, action: null, fromState: null, toState: null, reason: null,
  columnScale: null, rowOrdinal: 1, source: 'METER-A',
});

const posts: Record<string, unknown>[] = [];

function show(options: { client?: QueryClient; refuseFirst?: boolean | 'outOfDate'; outOfDate?: (version: number) => unknown; list?: () => Response | Promise<Response> } = {}): void {
  posts.length = 0;
  let version = 1;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/changes-since-submission')) {
        return options.list?.() ?? json({
          ...NothingChangedSinceSubmission, token: `t-${String(version)}`, items: [cell(version === 1 ? '8' : '9')],
          totals: { cells: 1, moreCells: true, resultChanges: 6, rowsWaitToAdd: 2, rowsWaitToRemove: 1 },
          outOfDate: options.outOfDate?.(version) ?? null,
        });
      }
      if (url.includes('/source-impact')) return json({ policy: 'None', required: false, blocked: false, dependentCount: 0, consumers: [] });
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/recall?')) return json({ canRecall: false });
      if (url.includes('/api/v1/me')) {
        return json({ denies: [], grants: { 'Project:7': 'Approve' }, language: 'en', permissions: ['Document.View'], userId: 9, userName: 'a' });
      }
      if (url.endsWith('/approve') && init?.method === 'POST') {
        posts.push(JSON.parse(String(init.body ?? '{}')) as Record<string, unknown>);
        if (options.refuseFirst !== undefined && options.refuseFirst !== false && posts.length === 1) {
          version = 2;
          return json(
            {
              type: 'about:blank', title: 'Conflict', status: 409, detail: '', instance: '', errorCode: 'ECR-DOC-0409', correlationId: 'c',
              ...(options.refuseFirst === 'outOfDate'
                ? { messageKey: 'err.ECR-DOC-0409.approvalOutOfDateChanged', count: '1' }
                : { messageKey: 'err.ECR-DOC-0409.changedSinceSeen', count: '3', seenChanges: 't-2' }),
            },
            409,
            'application/problem+json',
          );
        }

        return new Response(null, { status: 204 });
      }

      return json({});
    }),
  );
  const client = options.client ?? new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202601], {
    businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Submitted' },
  });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={42} sheetName="Emissions" periodKey={202601} state="Submitted" />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function openDialog(): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: /workflow\.approve(Period \(|\W?$)/i }));
  return screen.findByRole('dialog');
}

const verb = (dialog: HTMLElement): HTMLButtonElement => dialog.querySelector('[data-testid="confirm-verb"]') as HTMLButtonElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ApproveModal: the decision belongs to the numbers the person saw', () => {
  it('F183L1: says that some changes may be missing, also when it lists none', async () => {
    show({ list: () => json({ ...NothingChangedSinceSubmission, mayMissEntries: true }) });
    const dialog = await changesAreRead(await openDialog());

    expect(dialog.querySelector('[data-approve-may-miss]')?.textContent).toContain('inspector.sheetHistoryMayMiss');
  });

  it('a) shows the cells with the source, the changed results and the rows that wait; the approval carries the token of the list', async () => {
    show();
    const dialog = await changesAreRead(await openDialog());

    const lines = [...dialog.querySelectorAll('[role="listitem"]')].map((line) => line.textContent ?? '');
    expect(lines).toHaveLength(1);
    expect(lines[0]).toContain('METER-A');
    expect(lines[0]).toContain('8');
    expect(dialog.querySelector('[data-approve-totals]')?.textContent).toContain('changesSinceSubmissionAtLeast');
    expect(dialog.querySelector('[data-approve-results]')).not.toBeNull();
    expect(dialog.querySelector('[data-approve-waiting-rows]')).not.toBeNull();

    fireEvent.click(verb(dialog));
    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]).toMatchObject({ approved: true, seenChanges: 't-1' });
  });

  it('b) numbers came meanwhile: refused, the dialog stays with the count and the new list, the next approval carries its token', async () => {
    show({ refuseFirst: true });
    const dialog = await changesAreRead(await openDialog());
    fireEvent.click(verb(dialog));

    await waitFor(() => expect(dialog.querySelector('[data-approve-newer]')).not.toBeNull());
    await waitFor(() => expect(dialog.querySelector('[data-inspector-new]')?.textContent).toBe('9'));
    await waitFor(() => expect(verb(dialog).disabled).toBe(false));
    fireEvent.click(verb(dialog));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[1]).toMatchObject({ seenChanges: 't-2' });
  });

  it('c) nothing to approve until the list is on the screen; a list that failed offers to load it again', async () => {
    let fail: (answer: Response) => void = () => undefined;
    show({ list: () => new Promise<Response>((resolve) => { fail = resolve; }) });
    const dialog = await openDialog();
    await waitFor(() => expect(dialog.querySelector('[data-approve-changes]')).not.toBeNull());
    expect(verb(dialog).disabled).toBe(true);

    fail(json({ status: 500, title: 'x', type: 'about:blank', detail: '', instance: '', errorCode: 'ECR-SYS-0500', correlationId: 'c' }, 500, 'application/problem+json'));
    await waitFor(() => expect(dialog.querySelector('[role="alert"]')).not.toBeNull());
    expect(verb(dialog).disabled).toBe(true);
    expect(posts).toHaveLength(0);
  });

  const problem = (status: number, errorCode: string): Response =>
    json({ status, title: 'x', type: 'about:blank', detail: '', instance: '', errorCode, correlationId: 'c' }, status, 'application/problem+json');

  it('h) F108: the first refusal of the server is said at once, with the client of the application; "Try again" says that it reads', async () => {
    let asked = 0;
    let answer: (response: Response) => void = () => undefined;
    show({
      client: createQueryClient(),
      list: () => {
        asked += 1;
        return asked === 1 ? problem(503, 'ECR-SYS-0503') : new Promise<Response>((resolve) => { answer = resolve; });
      },
    });
    const dialog = await openDialog();
    await waitFor(() => expect(dialog.querySelector('[role="alert"]')).not.toBeNull(), { timeout: 800 });

    fireEvent.click(await screen.findByRole('button', { name: /common\.retry/ }));
    await waitFor(() => expect(dialog.querySelector('[role="status"]')?.textContent).toContain('workflow.changesSinceSubmission.reading'));
    expect(asked).toBe(2);
    expect(verb(dialog).disabled).toBe(true);

    answer(json({ ...NothingChangedSinceSubmission, token: 't-9' }));
    await waitFor(() => expect(verb(dialog).disabled).toBe(false));
  });

  it('i) F108: without the right to see the list the window says so and whom to ask, and offers no repetition that would not help', async () => {
    show({ list: () => problem(404, 'ECR-DOC-0404') });
    const dialog = await openDialog();
    await waitFor(() => expect(dialog.textContent).toContain('workflow.changesSinceSubmission.noRight'));
    expect(screen.queryByRole('button', { name: /common\.retry/ })).toBeNull();
    expect(verb(dialog).disabled).toBe(true);
  });

  const outOfDate = (hash: string) => ({
    hash, state: 'changed', calculatedAt: '2026-01-05T07:00:00Z', behind: [], registries: [], hiddenSheets: 2,
    changes: [{
      sheetDefId: 7, sheetCode: 'S7', sheetName: { values: { en: 'Flows' } }, periodKey: 202601, changedAt: '2026-01-06T08:00:00Z',
      changedBy: 'Person', cause: 'UserEdit',
    }],
  });

  it('e) out-of-date numbers: what changed, how many hidden sheets, another verb; the approval carries the mark of what was shown', async () => {
    show({ outOfDate: () => outOfDate('m-1') });
    const dialog = await changesAreRead(await openDialog());

    const warning = dialog.querySelector('[data-approve-out-of-date]');
    expect(warning?.textContent).toContain('Flows');
    expect(warning?.textContent).toContain('Person');
    expect(warning?.querySelector('[data-approve-out-of-date-hidden]')).not.toBeNull();
    expect(verb(dialog).textContent).toContain('workflow.outOfDate.approve');

    fireEvent.click(verb(dialog));
    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]).toMatchObject({ approved: true, confirmedOutOfDate: 'm-1' });
  });

  it('f) it is different by now: refused, the dialog stays with the new facts, the next approval confirms those', async () => {
    show({ refuseFirst: 'outOfDate', outOfDate: (version) => outOfDate(`m-${String(version)}`) });
    const dialog = await changesAreRead(await openDialog());
    fireEvent.click(verb(dialog));

    await waitFor(() => expect(dialog.querySelector('[data-approve-read-again]')).not.toBeNull());
    expect(dialog.querySelector('[data-approve-newer]')).toBeNull();
    await waitFor(() => expect(dialog.querySelector('[data-inspector-new]')?.textContent).toBe('9'));
    await waitFor(() => expect(verb(dialog).disabled).toBe(false));
    fireEvent.click(verb(dialog));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[1]).toMatchObject({ confirmedOutOfDate: 'm-2' });
  });

  it('g) numbers that are up to date: the usual verb and nothing to confirm', async () => {
    show();
    const dialog = await changesAreRead(await openDialog());
    expect(dialog.querySelector('[data-approve-out-of-date]')).toBeNull();
    expect(verb(dialog).textContent).toContain('workflow.approve');
    fireEvent.click(verb(dialog));
    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]).not.toHaveProperty('confirmedOutOfDate');
  });

  it('d) the history row names what came; an unknown word is shown as it is', () => {
    expect(sourceRefreshText('cells=12')).toContain('workflow.sourceRefreshed.cells');
    expect(sourceRefreshText('results=3')).toContain('workflow.sourceRefreshed.results');
    expect(sourceRefreshText('rowsWaitToAdd=1')).toContain('workflow.sourceRefreshed.rowsWaitToAdd');
    expect(sourceRefreshText('rowsWaitToRemove=1')).toContain('workflow.sourceRefreshed.rowsWaitToRemove');
    expect(sourceRefreshText('permitCells=2')).toContain('workflow.sourceRefreshed.permitCells');
    expect(sourceRefreshText('later=5')).toBe('later=5');
  });
});
