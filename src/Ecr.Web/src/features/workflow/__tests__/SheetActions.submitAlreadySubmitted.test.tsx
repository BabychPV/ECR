import { confirmSubmit } from '@/test/confirmSubmit';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ submitted-months AC-3: another window submitted this month earlier — the server answers `409 ECR-DOC-0409`
 * (`err.ECR-DOC-0409.submitWrongState`). The person sees the ordinary "month already submitted" (not "only a draft or
 * rejected sheet; current state — Submitted"), and the states are re-read without F5: the submission target, the summary and the slices.
 */

const WrongStateKey = 'err.ECR-DOC-0409.submitWrongState';
const ServerDetail = 'Only a draft or rejected sheet can be submitted; the sheet is Submitted.';

const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Submit' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: 1,
  nameL10n: null,
  projectId: 7,
  sheetCount: 1,
  sheetStates: { S1: 'Draft' },
};

const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

/** `403 submitDenied` with a state reason: this is how the server answers when someone else's submission is already committed (rights gate before the domain). */
const SubmitDeniedSubmitted = {
  type: 'https://ecr.example.com/errors/ECR-ACCS-0403',
  title: 'Access denied',
  status: 403,
  detail: 'Подання аркуша 42 відхилено: DocumentSubmitted.',
  instance: '/api/v1/documents/1/submit',
  errorCode: 'ECR-ACCS-0403',
  correlationId: 'corr-submit-denied',
  messageKey: 'err.ECR-ACCS-0403.submitDenied',
  reason: 'DocumentSubmitted',
};

function mockFetch(denied = false): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) return json(CurrentUser);
      if (url.includes('/api/v1/documents/1/submit') && init?.method === 'POST') {
        if (denied) return json(SubmitDeniedSubmitted, 403, 'application/problem+json');

        return json(
          {
            type: 'https://ecr.example.com/errors/ECR-DOC-0409',
            title: 'Conflict',
            status: 409,
            detail: ServerDetail,
            instance: '/api/v1/documents/1/submit',
            errorCode: 'ECR-DOC-0409',
            correlationId: 'corr-wrong-state',
            messageKey: WrongStateKey,
          },
          409,
          'application/problem+json',
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SheetActions: подання місяця, який уже подано в іншому вікні (submitted-months AC-3)', () => {
  it('тост каже «уже подано» простими словами, а submission-target і резюме перечитуються', async () => {
    const spy = vi.spyOn(notifications, 'show');
    mockFetch();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], Summary);
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    // The test `t()` shows the key; the English text of the key is checked by the second test (catalog).
    const expected = /workflow\.submitAlreadySubmitted/;
    await waitFor(() => {
      const messages = spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message));
      expect(messages.some((message) => expected.test(message))).toBe(true);
      expect(messages.join('\n')).not.toContain(ServerDetail);
    });

    // Without F5: the submission target (states of all months) and the document summary are invalidated.
    await waitFor(() => {
      const keys = invalidate.mock.calls.map((call) => JSON.stringify((call[0] as { queryKey?: unknown }).queryKey));
      expect(keys).toContain(JSON.stringify(['submission-target', 1]));
      expect(keys.some((key) => key.startsWith('["document",1'))).toBe(true);
    });
  });

  it('403 submitDenied з причиною DocumentSubmitted (чуже подання вже закомічене) — те саме слово, не відмова прав', async () => {
    const spy = vi.spyOn(notifications, 'show');
    mockFetch(true);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], Summary);

    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    await waitFor(() => {
      const messages = spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message));
      expect(messages.some((message) => /workflow\.submitAlreadySubmitted/.test(message))).toBe(true);
    });
  });

  it('текст є в каталозі en', () => {
    expect(readSeedEnCatalog()).toContain("N'workflow.submitAlreadySubmitted', N'en', N'This period is already submitted");
  });
});

