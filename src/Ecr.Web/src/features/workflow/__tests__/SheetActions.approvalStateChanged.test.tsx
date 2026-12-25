import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';
import { acknowledgeApprovalRevision, forgetApprovalRevision, seenApprovalRevision } from '../approvalRevision';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ Audit BL-1: Approve/Reject carries the approval-state revision the approver SAW (`expectedStatusRevision`, written
 * by the live poll of the open sheet). The sheet moved since (recalled, changed, re-submitted) — the server refuses
 * `409 err.ECR-DOC-0409.approvalStateChanged`; the approver is told the data changed and the sheet is re-read, and only
 * then the new revision counts as seen.
 *
 * ⛔ Mutation (run locally): drop `...revisionPart(...)` from the `decide` body — a) goes red; drop the
 * `changedSinceOpened` branch in `onError` — b) goes red.
 */

const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;
const ChangedKey = 'err.ECR-DOC-0409.approvalStateChanged';

const Me = {
  denies: [],
  grants: { 'Project:7': 'Approve' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'approver',
};

const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

const posts: Record<string, unknown>[] = [];

function show(refuse: boolean): QueryClient {
  posts.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/source-impact')) {
        return json({ action: 'approve', policy: 'None', required: false, blocked: false, reasonRequired: false, impactHash: 'h', sourceMonths: [], dependentCount: 0, approvedCount: 0, canRecalculateApproved: false, wholeYearReason: null, consumers: [] });
      }
      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/api/v1/me')) return json(Me);
      if (url.includes('/recall?')) return json({ canRecall: false });
      if (url.endsWith('/approve') && init?.method === 'POST') {
        posts.push(JSON.parse(String(init.body ?? '{}')) as Record<string, unknown>);
        if (refuse) {
          return json(
            {
              type: 'https://ecr.example.com/errors/ECR-DOC-0409',
              title: 'Conflict',
              status: 409,
              detail: 'The sheet state changed.',
              instance: '/api/v1/documents/1/approve',
              errorCode: 'ECR-DOC-0409',
              correlationId: 'corr-changed',
              messageKey: ChangedKey,
              statusRevision: '00000000000007d2',
              sheetStatus: 'Submitted',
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

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', DocumentId, PeriodKey], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: DocumentId,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: { S1: 'Submitted' },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={DocumentId} sheetDefId={SheetDefId} sheetName="Emissions" periodKey={PeriodKey} state="Submitted" />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

async function approveViaDialog(): Promise<void> {
  fireEvent.click(await screen.findByRole('button', { name: /workflow\.approve(Period \(|\W?$)/i }));
  const dialog = await changesAreRead(await screen.findByRole('dialog'));
  const verbs = Array.from(dialog.querySelectorAll('button')).filter((b) => /workflow\.approve\W?$/i.test(b.textContent ?? ''));
  fireEvent.click(verbs[verbs.length - 1] as HTMLButtonElement);
}

afterEach(() => {
  forgetApprovalRevision(DocumentId, SheetDefId, PeriodKey, null);
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SheetActions: approval bound to the state the approver saw (audit BL-1)', () => {
  it('a) the seen revision goes with the decision; unknown — the field is not sent', async () => {
    acknowledgeApprovalRevision(DocumentId, SheetDefId, PeriodKey, null, '00000000000007d1');
    show(false);

    await approveViaDialog();

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.['expectedStatusRevision']).toBe('00000000000007d1');
    expect(posts[0]?.['approved']).toBe(true);
  });

  it('a2) no live poll for this sheet × period — no expectedStatusRevision (the server does not compare)', async () => {
    show(false);

    await approveViaDialog();

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]).not.toHaveProperty('expectedStatusRevision');
  });

  it('b) 409 approvalStateChanged — "data changed, review again", the sheet is re-read, the new revision becomes seen', async () => {
    const spy = vi.spyOn(notifications, 'show');
    acknowledgeApprovalRevision(DocumentId, SheetDefId, PeriodKey, null, '00000000000007d1');
    const client = show(true);
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    await approveViaDialog();

    await waitFor(() => {
      const messages = spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message));
      expect(messages.some((message) => /workflow\.approvalStateChanged/.test(message))).toBe(true);
      expect(messages.join('\n')).not.toContain('The sheet state changed.');
    });
    await waitFor(() => {
      const keys = invalidate.mock.calls.map((call) => JSON.stringify((call[0] as { queryKey?: unknown }).queryKey));
      expect(keys).toContain(JSON.stringify(['submission-target', DocumentId, SheetDefId]));
    });
    await waitFor(() => expect(seenApprovalRevision(DocumentId, SheetDefId, PeriodKey, null)).toBe('00000000000007d2'));
    expect(posts).toHaveLength(1);
  });

  /*
   * ✎ fx-livestatus-409 (e2e liveStatus:227): a REJECT refused with 409 approvalStateChanged must not vanish silently — the
   * message is shown, the state is re-read and the new revision becomes seen. Mutation: drop the `changedSinceOpened` branch → red.
   */
  it('b2) Reject refused with 409 approvalStateChanged — a warning is shown, the sheet is re-read', async () => {
    const spy = vi.spyOn(notifications, 'show');
    acknowledgeApprovalRevision(DocumentId, SheetDefId, PeriodKey, null, '00000000000007d1');
    const client = show(true);
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    fireEvent.click(await screen.findByRole('button', { name: /workflow\.reject(Period \(|\W?$)/i }));
    const dialog = await changesAreRead(await screen.findByRole('dialog'));
    fireEvent.change(dialog.querySelector('textarea') as HTMLTextAreaElement, { target: { value: 'wrong numbers' } });
    const verbs = Array.from(dialog.querySelectorAll('button')).filter((b) => /workflow\.reject\W?$/i.test(b.textContent ?? ''));
    fireEvent.click(verbs[verbs.length - 1] as HTMLButtonElement);

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]?.['approved']).toBe(false);
    expect(posts[0]?.['expectedStatusRevision']).toBe('00000000000007d1');
    await waitFor(() => {
      const messages = spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message));
      expect(messages.some((message) => /workflow\.approvalStateChanged/.test(message))).toBe(true);
    });
    await waitFor(() => {
      const keys = invalidate.mock.calls.map((call) => JSON.stringify((call[0] as { queryKey?: unknown }).queryKey));
      expect(keys).toContain(JSON.stringify(['submission-target', DocumentId, SheetDefId]));
    });
    await waitFor(() => expect(seenApprovalRevision(DocumentId, SheetDefId, PeriodKey, null)).toBe('00000000000007d2'));
  });

  it('the texts are in the en catalog', () => {
    const catalog = readSeedEnCatalog();
    expect(catalog).toContain("N'workflow.approvalStateChanged', N'en', N'");
    expect(catalog).toContain("N'err.ECR-DOC-0409.approvalStateChanged', N'en', N'");
  });
});
