import { describe, it, expect, vi, beforeAll, afterAll } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { SheetActions } from '../SheetActions';

/**
 * A2-08: the approval refusal `403 ECR-ACCS-0403` is shown by the panel with the sheet
 * NAME, not the sentence the server composed from the id ("Sheet 42 …").
 *
 * ⚠ Checks the wiring `decide.onError` → `showSheetError`; the text itself -
 * `sheetDenial.test.ts`.
 */

const Strings = {
  'err.ECR-ACCS-0403.approveDenied': 'Sheet "{sheetDefId}" cannot be approved or rejected: {reason}.',
  'deny.InsufficientGrantLevel': 'Your access level is not sufficient.',
};

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: 1,
  nameL10n: null,
  projectId: 7,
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
  userName: 'approver',
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

beforeAll(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/ui-strings') || url.includes('/localization')) {
        return new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Strings }), {
          status: 200,
          headers: { 'Content-Type': 'application/json', ETag: '"public-en-1"' },
        });
      }
            // ✎ PB2-P2-2: the buttons are shown by the server response; the 403 below is a refusal that came after it (a race).
      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/api/v1/me')) return json(Me);
      if (url.includes('/recall?')) return json({ canRecall: false });
      if (url.includes('/approve') && init?.method === 'POST') {
        return json(
          {
            title: 'Forbidden',
            status: 403,
            detail: 'Sheet "42" cannot be approved or rejected: Your access level is not sufficient.',
            errorCode: 'ECR-ACCS-0403',
            correlationId: 'c-1',
            messageKey: 'err.ECR-ACCS-0403.approveDenied',
            sheetDefId: '42',
            reason: 'InsufficientGrantLevel',
            reasonKey: 'deny.InsufficientGrantLevel',
          },
          403,
        );
      }
      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
  await loadCatalog('en', 'public');

    // ⚠ Warm-up of the lazy dialog (like `SourceEventsTab.lazy.test.tsx`): the first import
    // of the chunk under the load of a full run would otherwise eat the findBy timeout.
  await import('@/shared/ui/ConfirmModal');
  await import('../sheetDenial');
});

afterAll(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('SheetActions: відмова погодження з назвою аркуша (A2-08)', () => {
  it('403 approveDenied — тост «Sheet "Emissions" …», а не «Sheet "42" …»', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], Summary);

    render(
      <MantineProvider>
        <Notifications />
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} sheetName="Emissions" periodKey={202601} state="Submitted" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /workflow\.approve(Period \(|\W?$)/i }));
    const dialog = await changesAreRead(await screen.findByRole('dialog', {}, { timeout: 10_000 }));
    const confirm = Array.from(dialog.querySelectorAll('button')).find((b) => /workflow\.approve/.test(b.textContent ?? ''));
    fireEvent.click(confirm as HTMLElement);

    expect(
      await screen.findByText(
        'Sheet "Emissions" cannot be approved or rejected: Your access level is not sufficient.',
        {},
        { timeout: 10_000 },
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/Sheet "?42/)).toBeNull();
  });
});
