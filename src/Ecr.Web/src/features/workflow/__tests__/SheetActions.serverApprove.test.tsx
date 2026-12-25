import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MeQueryKey } from '@/shared/session/useSession';
import { SheetActions } from '../SheetActions';

/**
 * PB2-P2-2 (D-444 items 2–3): "Approve"/"Reject" on a SUBMITTED sheet shows the server's answer
 * (`GET …/approver-edit` → `canApproverEdit`, the same rule as `POST …/approve`), not the grant from `/me`.
 *
 * Defect: a document participant WITHOUT a route with the Approve right (no Approve grant in `/me`) had no buttons, although
 * the server lets them through (approve → 204); an approver of ANOTHER route step (the Approve grant is present) saw the buttons and
 * got 403. While there is no answer — there are no buttons (fail closed); in simulation — there are none either.
 *
 * ⛔ Mutation (run locally): in `SheetActions.tsx` replace `approverCheck.data?.canApproverEdit === true` in
 * `mayDecide` with the old `mayWorkflow('approve')` — a) (no buttons) and b) (buttons present) turn red.
 */

const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;
const ProjectId = 7;

const ApproverEditKey = ['document', DocumentId, PeriodKey, 'approver-edit', SheetDefId];

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: DocumentId,
  nameL10n: null,
  projectId: ProjectId,
  sheetCount: 1,
  sheetStates: { S1: 'Submitted' },
};

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

let approverEditAsked = 0;
let client: QueryClient;

/**
 * @param server `true`/`false` — the `canApproverEdit` answer; `'pending'` — the answer never arrives.
 */
function show(options: {
  grants: Record<string, string>;
  server: boolean | 'pending';
  isSimulation?: boolean;
  permissions?: string[];
}): void {
  approverEditAsked = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      // ⚠ Earlier than the wider matches: `/approver-edit` goes under the document path.
      if (url.includes('/approver-edit')) {
        approverEditAsked += 1;
        if (options.server === 'pending') return new Promise<Response>(() => undefined);
        return json({ canApproverEdit: options.server });
      }
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: options.grants,
          isSimulation: options.isSimulation ?? false,
          language: 'en',
          mustChangePassword: false,
          permissions: options.permissions ?? ['Document.View'],
          simulatedForUserId: null,
          userId: 9,
          userName: 'participant',
        });
      }
      // Anchor: "Recall" depends on neither the grant nor the simulation — the component has rendered.
      if (url.includes('/recall?')) return json({ canRecall: true });
      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );

  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', DocumentId, PeriodKey], Summary);

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions
          documentId={DocumentId}
          sheetDefId={SheetDefId}
          sheetName="Emissions"
          periodKey={PeriodKey}
          state="Submitted"
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

// ⚠ There is no catalog: button names are keys in markers (`⟦workflow.approve⟧`).
const ApproveButton = /workflow\.approve(Period \(|\W?$)/i;
const RejectButton = /workflow\.reject(Period \(|\W?$)/i;
const RecallButton = /workflow\.recall\W?$/i;

/** The profile arrived, the server was asked (and, if not `pending`, answered), the panel was repainted. */
async function settled(expectAnswer: boolean): Promise<void> {
  expect(await screen.findByRole('button', { name: RecallButton })).toBeTruthy();
  await waitFor(() => {
    expect(client.getQueryState(MeQueryKey)?.status).toBe('success');
    expect(approverEditAsked).toBeGreaterThan(0);
    if (expectAnswer) expect(client.getQueryState(ApproverEditKey)?.status).toBe('success');
  });
  // One event loop turn — so that the render after the answer has time to happen.
  await new Promise((resolve) => setTimeout(resolve, 50));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: Approve/Reject на поданому аркуші — за відповіддю сервера (PB2-P2-2)', () => {
  it('a) учасник документа без маршруту, гранта Approve у /me немає, сервер: так — Approve і Reject є', async () => {
    show({ grants: { 'Project:7': 'Read' }, server: true });

    expect(await screen.findByRole('button', { name: ApproveButton })).toBeTruthy();
    expect(screen.getByRole('button', { name: RejectButton })).toBeTruthy();
  });

  it('b) грант Approve є, але сервер: ні (погоджувач іншого кроку) — ні Approve, ні Reject', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: false });
    await settled(true);

    expect(screen.queryByRole('button', { name: ApproveButton })).toBeNull();
    expect(screen.queryByRole('button', { name: RejectButton })).toBeNull();
  });

  it('c) відповідь сервера ще в дорозі — кнопок немає (відмова закрита)', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: 'pending' });
    await settled(false);

    expect(client.getQueryState(ApproverEditKey)?.status).toBe('pending');
    expect(screen.queryByRole('button', { name: ApproveButton })).toBeNull();
    expect(screen.queryByRole('button', { name: RejectButton })).toBeNull();
  });

  it('d) симуляція «очима користувача», сервер: так — кнопок немає', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: true, isSimulation: true });
    await settled(true);

    expect(screen.queryByRole('button', { name: ApproveButton })).toBeNull();
    expect(screen.queryByRole('button', { name: RejectButton })).toBeNull();
  });
});

/**
 * AU-13: "Return for edits" on a SUBMITTED sheet. The server (`CanReopenCoreAsync`, P2-4) requires the role of the current route
 * step, as for Approve (D-444 item 2), so visibility is the same `approver-edit` answer plus the `Document.Reopen` right.
 * ⛔ Mutation (run locally): restore `mayWorkflow('approve')` instead of `mayDecide` for Submitted — e) turns red.
 */
describe('SheetActions: Return for edits on a submitted sheet follows the approval step', () => {
  const ReopenButton = /workflow\.reopen\W?$/i;
  const permissions = ['Document.View', 'Document.Reopen'];

  it('e) Approver поза маршрутом: грант Approve і Document.Reopen є, сервер: ні — кнопки немає', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: false, permissions });
    await settled(true);

    expect(screen.queryByRole('button', { name: ReopenButton })).toBeNull();
  });

  it('f) погоджувач кроку з Document.Reopen, сервер: так — кнопка є', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: true, permissions });

    expect(await screen.findByRole('button', { name: ReopenButton })).toBeTruthy();
  });

  it('g) сервер: так, але без Document.Reopen — кнопки немає', async () => {
    show({ grants: { 'Project:7': 'Approve' }, server: true });
    await settled(true);

    expect(screen.queryByRole('button', { name: ReopenButton })).toBeNull();
  });
});
