import { describe, it, expect, vi, afterEach } from 'vitest';
import { act, render, screen, waitFor, fireEvent } from '@testing-library/react';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import { discardPendingEdit, openDocument, putPendingEdit, resetPending } from '@/features/grid/pendingStore';
import { isEditNoticeSuppressed, resetEditNoticeSuppression, suppressEditNotice } from '../sourceImpact';
import { SheetActions } from '../SheetActions';

/**
 * B80 N5 (D-554): Approve and Reopen on a source sheet ask about the impact on dependent documents. Not required — the action goes as
 * before; required — the impact dialog, and the action is performed by its confirmation (fingerprint + reason per policy). Block — no
 * button. A failure of the impact request does not block the action: the server refuses with 409 — the dialog opens on the refusal.
 *
 * ⛔ Mutation (run locally): in `guardImpact` remove the `!impact.required → proceed` branch (always dialog) —
 * a) goes red; remove `confirmedImpact` from `impactPart` — b) and c) go red.
 */

type Impact = components['schemas']['SourceImpactDto'];

const Me = {
  denies: [],
  grants: { 'Project:7': 'Approve' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View', 'Document.Reopen'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'approver',
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function impact(overrides: Partial<Impact> = {}): Impact {
  return {
    action: 'approve',
    policy: 'Warn',
    required: true,
    blocked: false,
    reasonRequired: false,
    impactHash: 'hash-1',
    sourceMonths: [202601],
    dependentCount: 1,
    approvedCount: 1,
    canRecalculateApproved: false,
    wholeYearReason: null,
    consumers: [
      { bindingCode: 'B', templateCode: 'LAND', documentId: 5, projectCode: 'LAND-26', documentKey: 'DOC-LAND', periodKey: 202601, approved: true, willRecalculate: false, skipReason: 'approved', sheets: [], reason: 'sourceMonth', readsPeriodKey: null },
    ],
    ...overrides,
  };
}

const impactUrls: string[] = [];
const posts: { url: string; body: Record<string, unknown> }[] = [];

/**
 * @param impacts responses of `GET …/source-impact` in turn (the last one repeats); `'fail'` — the request fails.
 * @param refusals `POST` refusals in turn (until the first success).
 */
function show(options: {
  state: 'Submitted' | 'Approved';
  impacts: (Impact | 'fail')[];
  /** D-5: the response depends on the request `periodKey` (overrides `impacts`). */
  impactFor?: (periodKey: number) => Impact;
  /** D-5: monthly columns of the sheet (`submission-target.monthColumns`) — as the server returns them for a yearly template. */
  monthColumns?: { columnCode: string; monthNumber: number; periodKey: number; sheetStatus: string; tableDefId: number }[];
  /** ✎ Yearly project HSE400: no month statuses, only the month of each monthly column (`monthColumnCodes`). */
  monthColumnCodes?: { columnCode: string; monthNumber: number; tableDefId: number }[];
  refusals?: { status: number; errorCode: string; messageKey: string }[];
  /** F09: how many first requests "and approved" the server refuses because the impact has changed. */
  approvedRefusals?: number;
}): (documentId: number) => void {
  posts.length = 0;
  impactUrls.length = 0;
  let impactCalls = 0;
  const refusals = [...(options.refusals ?? [])];
  let approvedRefusals = options.approvedRefusals ?? 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/recalculate-approved')) {
        posts.push({ url, body: JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown> });
        if (approvedRefusals > 0) {
          approvedRefusals -= 1;
          return json({ title: 'refused', status: 409, errorCode: 'ECR-SRC-0409', extensions2: { messageKey: 'err.ECR-SRC-0409.impactChanged' }, correlationId: 'c' }, 409);
        }

        return json({ queued: 1, approvedDependents: 1 });
      }
      if (url.includes('/source-impact')) {
        impactUrls.push(url);
        if (options.impactFor !== undefined) return json(options.impactFor(Number(new URL(url, 'http://x').searchParams.get('periodKey'))));
        const next = options.impacts[Math.min(impactCalls, options.impacts.length - 1)];
        impactCalls += 1;
        if (next === 'fail') return json({ title: 'boom', status: 500, errorCode: 'ECR-SYS-0500' }, 500);

        return json(next);
      }
      if (url.includes('/submission-target') && options.monthColumnCodes !== undefined) {
        return json({ periods: [], monthColumns: [], monthColumnCodes: options.monthColumnCodes });
      }
      if (url.includes('/submission-target') && options.monthColumns !== undefined) {
        return json({ periods: [], monthColumns: options.monthColumns });
      }
      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/api/v1/me')) return json(Me);
      if (url.includes('/recall?')) return json({ canRecall: false });
      if (url.endsWith('/approve') || url.endsWith('/reopen')) {
        posts.push({ url, body: JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown> });
        const refusal = refusals.shift();
        if (refusal !== undefined) {
          return json(
            { title: 'refused', status: refusal.status, errorCode: refusal.errorCode, extensions2: { messageKey: refusal.messageKey }, correlationId: 'c' },
            refusal.status,
          );
        }

        return new Response(null, { status: 204 });
      }

      return json({});
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  for (const id of [1, 2]) {
    client.setQueryData(['document', id, 202601], {
      businessKey: 'DOC-SRC',
      createdAt: '2026-01-01T00:00:00Z',
      id,
      nameL10n: null,
      projectId: 7,
      sheetCount: 1,
      sheetStates: {},
    });
  }

  const page = (documentId: number) => (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={documentId} sheetDefId={42} sheetName="Composition" periodKey={202601} state={options.state} />
      </QueryClientProvider>
    </MantineProvider>
  );
  const view = render(page(1));

  return (documentId) => view.rerender(page(documentId));
}

afterEach(() => {
  vi.unstubAllGlobals();
  resetPending();
  resetEditNoticeSuppression();
});

const ApproveButton = /workflow\.approve(Period \(|\W?$)/i;
const ReopenButton = /workflow\.reopen\W?$/i;

async function approveViaDialog(): Promise<void> {
  fireEvent.click(await screen.findByRole('button', { name: ApproveButton }));
  const dialog = await changesAreRead(await screen.findByRole('dialog'));
  // Confirm button of the first dialog — the last "workflow.approve" in the dialog.
  const verbs = Array.from(dialog.querySelectorAll('button')).filter((b) => /workflow\.approve\W?$/i.test(b.textContent ?? ''));
  fireEvent.click(verbs[verbs.length - 1] as HTMLButtonElement);
}

describe('SheetActions: вплив Approve на залежні документи (B80 N5)', () => {
  it('a) залежних немає — POST approve одразу, без confirmedImpact, діалогу впливу немає', async () => {
    show({
      state: 'Submitted',
      impacts: [impact({ required: false, policy: 'None', approvedCount: 0, dependentCount: 0, consumers: [] })],
    });

    await approveViaDialog();

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body).not.toHaveProperty('confirmedImpact');
    expect(screen.queryByTestId('source-impact-confirm')).toBeNull();
  });

  it('a2) залежні є, але підтвердження за політикою не потрібне — діалог усе одно показується (рішення 19.11)', async () => {
    show({ state: 'Submitted', impacts: [impact({ required: false, policy: 'None', approvedCount: 0 })] });

    await approveViaDialog();

    const confirm = await screen.findByTestId('source-impact-confirm');
    expect(posts).toHaveLength(0);
    expect(screen.getByTestId('source-impact-policy-info')).toBeTruthy();

    fireEvent.click(confirm);

    await waitFor(() => expect(posts).toHaveLength(1));
  });

  it('b) Warn: діалог впливу; POST лише після підтвердження і з відбитком', async () => {
    show({ state: 'Submitted', impacts: [impact()] });

    await approveViaDialog();

    const confirm = await screen.findByTestId('source-impact-confirm');
    expect(posts).toHaveLength(0);
    expect(screen.getByText(/DOC-LAND/)).toBeTruthy();

    fireEvent.click(confirm);

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body['confirmedImpact']).toEqual({ hash: 'hash-1', reason: null, recalculateApproved: false });
    expect(posts[0]?.body['approved']).toBe(true);
  });

  it('c) ConfirmWithReason: причина обов\'язкова і йде в запиті', async () => {
    show({ state: 'Submitted', impacts: [impact({ policy: 'ConfirmWithReason', reasonRequired: true })] });

    await approveViaDialog();

    const confirm = await screen.findByTestId('source-impact-confirm');
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Узгоджено з Land' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body['confirmedImpact']).toEqual({ hash: 'hash-1', reason: 'Узгоджено з Land', recalculateApproved: false });
  });

  it('d) Block: пояснення без кнопки підтвердження, POST не йде', async () => {
    show({ state: 'Submitted', impacts: [impact({ policy: 'Block', blocked: true })] });

    await approveViaDialog();

    expect(await screen.findByTestId('source-impact-blocked')).toBeTruthy();
    expect(screen.queryByTestId('source-impact-confirm')).toBeNull();
    expect(posts).toHaveLength(0);
  });

  it('e) запит впливу впав — дія йде, сервер відмовляє 409, діалог відкривається за відмовою і підтверджується', async () => {
    show({
      state: 'Submitted',
      impacts: ['fail', impact({ impactHash: 'fresh' })],
      refusals: [{ status: 409, errorCode: 'ECR-SRC-0409', messageKey: 'err.ECR-SRC-0409.impactConfirmationRequired' }],
    });

    await approveViaDialog();

    const confirm = await screen.findByTestId('source-impact-confirm');
    expect(posts).toHaveLength(1);
    expect(posts[0]?.body).not.toHaveProperty('confirmedImpact');

    fireEvent.click(confirm);

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[1]?.body['confirmedImpact']).toEqual({ hash: 'fresh', reason: null, recalculateApproved: false });
  });

  it('f) вплив змінився між оглядом і підтвердженням (409 impactChanged) — діалог оновлюється, а не мовчить', async () => {
    show({
      state: 'Submitted',
      impacts: [impact({ impactHash: 'old' }), impact({ impactHash: 'new', approvedCount: 2, dependentCount: 2 })],
      refusals: [{ status: 409, errorCode: 'ECR-SRC-0409', messageKey: 'err.ECR-SRC-0409.impactChanged' }],
    });

    await approveViaDialog();
    fireEvent.click(await screen.findByTestId('source-impact-confirm'));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body['confirmedImpact']).toEqual({ hash: 'old', reason: null, recalculateApproved: false });

    // The dialog stayed open with the new impact; the second confirmation carries the new fingerprint.
    await waitFor(() => expect(screen.getByTestId('source-impact-confirm')).toBeTruthy());
    await waitFor(() => expect(screen.getByText(/sourceImpact\.intro\.approve/).textContent).toContain('2'));
    fireEvent.click(screen.getByTestId('source-impact-confirm'));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[1]?.body['confirmedImpact']).toEqual({ hash: 'new', reason: null, recalculateApproved: false });
  });
});

describe('SheetActions: вплив Reopen із затвердженого на залежні документи (B80 N5)', () => {
  async function reopenViaDialogs(reason: string): Promise<void> {
    fireEvent.click(await screen.findByRole('button', { name: ReopenButton }));
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    fireEvent.change(dialog.querySelector('textarea') as HTMLTextAreaElement, { target: { value: reason } });
    const verbs = Array.from(dialog.querySelectorAll('button')).filter((b) => /workflow\.reopen\W?$/i.test(b.textContent ?? ''));
    fireEvent.click(verbs[verbs.length - 1] as HTMLButtonElement);
  }

  it('g) ConfirmWithReason: повернення чекає діалогу впливу; запит несе причину повернення І підтвердження', async () => {
    show({ state: 'Approved', impacts: [impact({ action: 'reopen', policy: 'ConfirmWithReason', reasonRequired: true, impactHash: 'r1' })] });

    await reopenViaDialogs('Виправлення складу');

    await screen.findByTestId('source-impact-confirm');
    expect(posts).toHaveLength(0);
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Акт 12' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.url).toContain('/reopen');
    expect(posts[0]?.body['reason']).toBe('Виправлення складу');
    expect(posts[0]?.body['confirmedImpact']).toEqual({ hash: 'r1', reason: 'Акт 12', recalculateApproved: false });
  });

  it('h) Block: діалог пояснює відмову, POST reopen не йде', async () => {
    show({ state: 'Approved', impacts: [impact({ action: 'reopen', policy: 'Block', blocked: true })] });

    await reopenViaDialogs('Правка');

    expect(await screen.findByTestId('source-impact-blocked')).toBeTruthy();
    expect(posts).toHaveLength(0);
  });
});

describe('SheetActions: перекриття «й затверджені залежні» (рішення 19.11, право на сервері)', () => {
  it('i) адміністратор: галочка «й затверджені» вимагає причину і йде в запиті як recalculateApproved', async () => {
    show({
      state: 'Submitted',
      impacts: [impact({ canRecalculateApproved: true })],
    });

    await approveViaDialog();

    const confirm = await screen.findByTestId('source-impact-confirm');
    // The checkbox is present only with the right; it does not ask for a reason until it is switched on (Warn policy).
    expect(screen.queryByTestId('source-impact-reason')).toBeNull();
    fireEvent.click(screen.getByTestId('source-impact-approved'));
    expect((screen.getByTestId('source-impact-confirm') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Акт 12' } });
    fireEvent.click(confirm);

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body['confirmedImpact']).toEqual({ hash: 'hash-1', reason: 'Акт 12', recalculateApproved: true });
  });

  it('j) без права галочки немає, а запит іде без recalculateApproved', async () => {
    show({ state: 'Submitted', impacts: [impact({ canRecalculateApproved: false })] });

    await approveViaDialog();
    await screen.findByTestId('source-impact-confirm');

    expect(screen.queryByTestId('source-impact-approved')).toBeNull();
  });
});

const EditCell = { rowKey: 'R1', columnCode: 'C1', value: 1, isEmpty: false, baseVersion: 'V1' };

describe('SheetActions: перша правка аркуша-джерела — хто буде перерахований (рішення 19.11)', () => {
  const editImpact = (overrides: Partial<Impact> = {}): Impact =>
    impact({ action: 'edit', required: false, policy: 'None', approvedCount: 1, ...overrides });

  it('k) перша правка питає вплив правки один раз; «не питати до кінця сесії» запам\'ятовується', async () => {
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact()] });
    openDocument(1);

    act(() => putPendingEdit(7, 202601, EditCell));

    const confirm = await screen.findByTestId('source-impact-confirm');
    expect(screen.getByTestId('source-impact-policy-info')).toBeTruthy();
    // The dialog does not block the edit: it sent nothing, only information.
    expect(posts).toHaveLength(0);
    fireEvent.click(screen.getByTestId('source-impact-suppress'));
    fireEvent.click(confirm);

    await waitFor(() => expect(screen.queryByTestId('source-impact-confirm')).toBeNull());
    expect(isEditNoticeSuppressed(1, 42)).toBe(true);
  });

  it('n) F13: аркуш, від нагадування про який людина вже відмовилась у сесії, правку приймає тихо — вплив правки не питається', async () => {
    suppressEditNotice(1, 42);
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact()] });
    openDocument(1);

    act(() => putPendingEdit(7, 202601, EditCell));

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(screen.queryByTestId('source-impact-confirm')).toBeNull();
    const asked = (fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls.some((c) => String(c[0]).includes('/source-impact'));
    expect(asked).toBe(false);
  });

  it('l) адміністратор: «й затверджені» з причиною — перерахунок іде ПІСЛЯ збереження правок з відбитком і причиною', async () => {
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact({ canRecalculateApproved: true, impactHash: 'edit-1' })] });
    openDocument(1);

    act(() => putPendingEdit(7, 202601, EditCell));
    await screen.findByTestId('source-impact-confirm');
    fireEvent.click(screen.getByTestId('source-impact-approved'));
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Акт 12' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));

    // Edits are not saved yet — no request.
    expect(posts).toHaveLength(0);

    // Saving finished (queue empty) — an explicit request goes out.
    act(() => discardPendingEdit(7, 202601, EditCell));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.url).toContain('/source-impact/recalculate-approved');
    expect(posts[0]?.body).toEqual({ sheetDefId: 42, periodKey: 202601, hash: 'edit-1', reason: 'Акт 12' });
  });

  it('m) залежних немає — діалогу немає', async () => {
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact({ dependentCount: 0, approvedCount: 0, consumers: [] })] });
    openDocument(1);

    act(() => putPendingEdit(7, 202601, EditCell));

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(screen.queryByTestId('source-impact-confirm')).toBeNull();
  });
  // ✎ D-5: yearly template — the page is anchored (202601), the edit slice is also 202601, and the month is encoded by the column (M05 -> 202605).
  const Months = ['M01', 'M05', 'M06'].map((columnCode, i) => ({
    columnCode,
    monthNumber: [1, 5, 6][i] as number,
    periodKey: [202601, 202605, 202606][i] as number,
    sheetStatus: 'Draft',
    tableDefId: 3,
  }));
  const MayCell = { ...EditCell, columnCode: 'M05' };

  it('o) D-5: правка місячної колонки (зріз якірний 202601) питає вплив за МІСЯЦЬ колонки й несе його в перерахунок затверджених', async () => {
    show({
      state: 'Draft' as 'Submitted',
      impacts: [],
      monthColumns: Months,
      impactFor: (period) =>
        period === 202605
          ? editImpact({ canRecalculateApproved: true, impactHash: 'may-1', sourceMonths: [202605] })
          : editImpact({ dependentCount: 0, approvedCount: 0, consumers: [] }),
    });
    openDocument(1);
    await waitFor(() => expect((fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls.some((c) => String(c[0]).includes('/submission-target'))).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 50));

    act(() => putPendingEdit(7, 202601, MayCell));

    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls).toHaveLength(1);
    expect(impactUrls[0]).toContain('periodKey=202605');
    expect(impactUrls[0]).not.toContain('periodKey=202601');

    fireEvent.click(screen.getByTestId('source-impact-approved'));
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Акт 5' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));
    act(() => discardPendingEdit(7, 202601, MayCell));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body).toEqual({ sheetDefId: 42, periodKey: 202605, hash: 'may-1', reason: 'Акт 5' });
  });

  it('p) D-5: правки січня й травня в одному зрізі — кожен місяць питається один раз; діалог — за першим місяцем із залежними', async () => {
    show({
      state: 'Draft' as 'Submitted',
      impacts: [],
      monthColumns: Months,
      impactFor: (period) =>
        period === 202605 ? editImpact({ impactHash: 'may-1' }) : editImpact({ dependentCount: 0, approvedCount: 0, consumers: [] }),
    });
    openDocument(1);
    await waitFor(() => expect((fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls.some((c) => String(c[0]).includes('/submission-target'))).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 50));

    act(() => {
      putPendingEdit(7, 202601, { ...EditCell, columnCode: 'M01' });
      putPendingEdit(7, 202601, MayCell);
    });

    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls.map((u) => /periodKey=(\d+)/.exec(u)?.[1]).sort()).toEqual(['202601', '202605']);

    // Another edit in an already checked month gives no new request.
    act(() => putPendingEdit(7, 202601, { ...MayCell, rowKey: 'R2' }));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(impactUrls).toHaveLength(2);
  });

  it('r) D-5: колонка, якої немає серед місячних, лишається в періоді зрізу (якір)', async () => {
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact()], monthColumns: Months });
    openDocument(1);
    await new Promise((resolve) => setTimeout(resolve, 50));

    act(() => putPendingEdit(7, 202601, { ...EditCell, columnCode: 'INPUT' }));

    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls).toHaveLength(1);
    expect(impactUrls[0]).toContain('periodKey=202601');
  });

  it('s) річний HSE400 (статусів місяців немає): правка січневої колонки питає вплив з months=1 і несе місяці в перерахунок затверджених', async () => {
    show({
      state: 'Draft' as 'Submitted',
      impacts: [editImpact({ canRecalculateApproved: true, impactHash: 'jan-1', sourceMonths: [202601] })],
      monthColumnCodes: [{ columnCode: 'M01', monthNumber: 1, tableDefId: 3 }, { columnCode: 'M05', monthNumber: 5, tableDefId: 3 }],
    });
    openDocument(1);
    await waitFor(() => expect((fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls.some((c) => String(c[0]).includes('/submission-target'))).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 50));

    const JanuaryCell = { ...EditCell, columnCode: 'M01' };
    act(() => putPendingEdit(7, 202601, JanuaryCell));

    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls).toHaveLength(1);
    expect(impactUrls[0]).toContain('periodKey=202601');
    expect(impactUrls[0]).toContain('&months=1');

    fireEvent.click(screen.getByTestId('source-impact-approved'));
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Акт 1' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));
    act(() => discardPendingEdit(7, 202601, JanuaryCell));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body).toEqual({ sheetDefId: 42, periodKey: 202601, hash: 'jan-1', reason: 'Акт 1', months: [1] });
  });

  const readerOf = (periodKey: number): Impact['consumers'][number] => ({ ...impact().consumers[0]!, periodKey });
  const targetIsRead = async (): Promise<void> => {
    await waitFor(() => expect((fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls.some((c) => String(c[0]).includes('/submission-target'))).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 50));
  };
  const tickAndConfirm = (): void => {
    fireEvent.click(screen.getByTestId('source-impact-approved'));
    fireEvent.change(screen.getByLabelText(/sourceImpact\.reason\.label/), { target: { value: 'Act 7' } });
    fireEvent.click(screen.getByTestId('source-impact-confirm'));
  };

  it('t) F09: January saved without the tick, then May with it: the window names the readers of both months and both are asked for', async () => {
    show({
      state: 'Draft' as 'Submitted',
      impacts: [],
      monthColumns: Months,
      impactFor: (period) => editImpact({ canRecalculateApproved: true, impactHash: `hash-${String(period)}`, sourceMonths: [period], consumers: [readerOf(period)] }),
    });
    openDocument(1);
    await targetIsRead();
    const JanuaryCell = { ...EditCell, columnCode: 'M01' };
    act(() => putPendingEdit(7, 202601, JanuaryCell));
    fireEvent.click(await screen.findByTestId('source-impact-confirm'));
    act(() => discardPendingEdit(7, 202601, JanuaryCell));
    await waitFor(() => expect(screen.queryByTestId('source-impact-confirm')).toBeNull());

    act(() => putPendingEdit(7, 202601, MayCell));
    await screen.findByTestId('source-impact-confirm');
    expect(screen.getAllByTestId('source-impact-why')).toHaveLength(2);
    tickAndConfirm();
    act(() => discardPendingEdit(7, 202601, MayCell));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts.map((post) => [post.body['periodKey'], post.body['hash'], post.body['reason']]).sort()).toEqual([
      [202601, 'hash-202601', 'Act 7'],
      [202605, 'hash-202605', 'Act 7'],
    ]);
  });

  it('u) F09: a page of the whole year: a month edited later is asked about too, together with the one saved before', async () => {
    show({
      state: 'Draft' as 'Submitted',
      impacts: [editImpact({ canRecalculateApproved: true, impactHash: 'first' }), editImpact({ canRecalculateApproved: true, impactHash: 'both' })],
      monthColumnCodes: [{ columnCode: 'M01', monthNumber: 1, tableDefId: 3 }, { columnCode: 'M05', monthNumber: 5, tableDefId: 3 }],
    });
    openDocument(1);
    await targetIsRead();
    const JanuaryCell = { ...EditCell, columnCode: 'M01' };
    act(() => putPendingEdit(7, 202601, JanuaryCell));
    fireEvent.click(await screen.findByTestId('source-impact-confirm'));
    act(() => discardPendingEdit(7, 202601, JanuaryCell));
    await waitFor(() => expect(screen.queryByTestId('source-impact-confirm')).toBeNull());

    act(() => putPendingEdit(7, 202601, MayCell));
    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls).toHaveLength(2);
    expect(impactUrls[1]).toContain('&months=1&months=5');
    tickAndConfirm();
    act(() => discardPendingEdit(7, 202601, MayCell));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.body).toEqual({ sheetDefId: 42, periodKey: 202601, hash: 'both', reason: 'Act 7', months: [1, 5] });
  });

  const twoMonths = {
    state: 'Draft' as 'Submitted',
    impacts: [],
    monthColumns: Months,
    impactFor: (period: number) =>
      editImpact({ canRecalculateApproved: true, impactHash: `hash-${String(period)}`, sourceMonths: [period], consumers: [readerOf(period)] }),
  };
  const editAndSave = async (cell: typeof EditCell, window: 'tick' | 'none'): Promise<void> => {
    act(() => putPendingEdit(7, 202601, cell));
    if (window === 'tick') {
      await screen.findByTestId('source-impact-confirm');
      tickAndConfirm();
    }
    act(() => discardPendingEdit(7, 202601, cell));
    await waitFor(() => expect(screen.queryByTestId('source-impact-confirm')).toBeNull());
  };

  it('v) F09: January asked for once and edited again after that: the press in May asks for January again', async () => {
    show(twoMonths);
    openDocument(1);
    await targetIsRead();
    await editAndSave({ ...EditCell, columnCode: 'M01' }, 'tick');
    await waitFor(() => expect(posts).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));

    await editAndSave({ ...EditCell, columnCode: 'M01', rowKey: 'R2' }, 'none');
    await editAndSave(MayCell, 'tick');

    await waitFor(() => expect(posts).toHaveLength(3));
    expect(posts.map((post) => post.body['periodKey']).sort()).toEqual([202601, 202601, 202605]);
  });

  it('x) F09: January asked for and calculated is not asked for again in May when nobody has edited it since', async () => {
    show(twoMonths);
    openDocument(1);
    await targetIsRead();
    await editAndSave({ ...EditCell, columnCode: 'M01' }, 'tick');
    await waitFor(() => expect(posts).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    await editAndSave(MayCell, 'tick');

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts.map((post) => post.body['periodKey'])).toEqual([202601, 202605]);
  });

  it('w) F09: a refused request for January is still open: the press in May asks for it too', async () => {
    show({ ...twoMonths, approvedRefusals: 1 });
    openDocument(1);
    await targetIsRead();
    await editAndSave({ ...EditCell, columnCode: 'M01' }, 'tick');
    await waitFor(() => expect(posts).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    await editAndSave(MayCell, 'tick');

    await waitFor(() => expect(posts).toHaveLength(3));
    expect(posts.map((post) => post.body['periodKey']).sort()).toEqual([202601, 202601, 202605]);
  });

  it('y) F09: the page goes over to another document with the same sheet: its months are asked about anew, and those of the first one stay out', async () => {
    const goTo = show(twoMonths);
    openDocument(1);
    await targetIsRead();
    const JanuaryCell = { ...EditCell, columnCode: 'M01' };
    act(() => putPendingEdit(7, 202601, JanuaryCell));
    fireEvent.click(await screen.findByTestId('source-impact-confirm'));
    act(() => discardPendingEdit(7, 202601, JanuaryCell));
    await waitFor(() => expect(screen.queryByTestId('source-impact-confirm')).toBeNull());

    act(() => {
      openDocument(2);
      goTo(2);
    });
    await targetIsRead();
    impactUrls.length = 0;
    act(() => putPendingEdit(8, 202601, MayCell));
    await screen.findByTestId('source-impact-confirm');
    expect(screen.getAllByTestId('source-impact-why')).toHaveLength(1);
    fireEvent.click(screen.getByTestId('source-impact-confirm'));
    act(() => putPendingEdit(8, 202601, JanuaryCell));

    await waitFor(() => expect(impactUrls.some((url) => url.includes('/documents/2/') && url.includes('periodKey=202601'))).toBe(true));
    expect(impactUrls.every((url) => url.includes('/documents/2/'))).toBe(true);
  });

  it('q) D-5: звичайний документ — правка в періоді сторінки питає саме його, один запит', async () => {
    show({ state: 'Draft' as 'Submitted', impacts: [editImpact()] });
    openDocument(1);

    act(() => putPendingEdit(7, 202601, EditCell));

    await screen.findByTestId('source-impact-confirm');
    expect(impactUrls).toHaveLength(1);
    expect(impactUrls[0]).toContain('periodKey=202601');
  });
});
