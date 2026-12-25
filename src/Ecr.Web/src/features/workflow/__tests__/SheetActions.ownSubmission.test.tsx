import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * D-440 (BRIEF-1021 П.4): the four-eyes rule is cancelled - a submission author with
 * the `Approve` grant sees "Approve"/"Reject" on their own sheet (until then A2-08
 * hid them by the server marker `canRecall`). Without the `Approve` grant there are no buttons, as
 * before: access is distributed only by roles.
 *
 * ⛔ Mutation: return the hiding by `canRecall` into `canApprove`/`canReject` -
 * the first test turns red.
 */

const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;
const ProjectId = 7;

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: DocumentId,
  nameL10n: null,
  projectId: ProjectId,
  sheetCount: 1,
  sheetStates: { S1: 'Submitted' },
};

const Me = {
  denies: [],
  grants: { 'Project:7': 'Approve' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

let availabilityAsked = 0;

function show(canRecall: boolean, grant: 'Approve' | 'Write' = 'Approve'): void {
  availabilityAsked = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      // ✎ PB2-P2-2: Approve/Reject on a submitted sheet is decided by the server answer, not the `/me` grant; here the server
      // answers the way it would by this grant (Approve → approver, Write → no).
      if (url.includes('/approver-edit')) return json({ canApproverEdit: grant === 'Approve' });
      if (url.includes('/api/v1/me')) return json({ ...Me, grants: { 'Project:7': grant } });
      if (url.includes('/recall?')) {
        availabilityAsked += 1;
        return json({ canRecall });
      }
      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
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

// ⚠ There is no catalog: the button names are keys in markers (`⟦workflow.approve⟧`).
const ApproveButton = /workflow\.approve(Period \(|\W?$)/i;
const RejectButton = /workflow\.reject(Period \(|\W?$)/i;
const RecallButton = /workflow\.recall\W?$/i;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: автор подання погоджує сам (D-440)', () => {
  it('власне подання (canRecall) — Approve і Reject є поруч із Recall', async () => {
    show(true);

    expect(await screen.findByRole('button', { name: RecallButton })).toBeTruthy();
    expect(await screen.findByRole('button', { name: ApproveButton })).toBeTruthy();
    expect(screen.getByRole('button', { name: RejectButton })).toBeTruthy();
  });

  it('не автор (canRecall = false) — погоджувач бачить обидві кнопки', async () => {
    show(false);

    await waitFor(() => {
      expect(availabilityAsked).toBe(1);
    });
    expect(await screen.findByRole('button', { name: ApproveButton })).toBeTruthy();
    expect(screen.getByRole('button', { name: RejectButton })).toBeTruthy();
    expect(screen.queryByRole('button', { name: RecallButton })).toBeNull();
  });

  it('автор без гранта Approve (лише Write) — Approve/Reject немає, Recall є', async () => {
    show(true, 'Write');

    expect(await screen.findByRole('button', { name: RecallButton })).toBeTruthy();
    expect(screen.queryByRole('button', { name: ApproveButton })).toBeNull();
    expect(screen.queryByRole('button', { name: RejectButton })).toBeNull();
  });
});
