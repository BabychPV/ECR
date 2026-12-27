import { confirmSubmit } from '@/test/confirmSubmit';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * F243: a submission is refused (`409 err.ECR-CALC-0409.sheetsChangedMeanwhile`) because another sheet or month was approved or returned meanwhile.
 * The person sees the server's text, and the month states are read again at once, as after a refused approval or return.
 */

const Detail = 'Another sheet was approved meanwhile. Nothing was saved. Repeat the action.';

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

const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SheetActions: a submission refused because another sheet changed its state (F243)', () => {
  it('shows the text of the server and reads the month states again', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes('/api/v1/me')) return json(CurrentUser);
        if (url.includes('/api/v1/documents/1/submit') && init?.method === 'POST') {
          return json(
            {
              type: 'https://ecr.example.com/errors/ECR-CALC-0409',
              title: 'Conflict',
              status: 409,
              detail: Detail,
              instance: '/api/v1/documents/1/submit',
              errorCode: 'ECR-CALC-0409',
              correlationId: 'corr-meanwhile',
              messageKey: 'err.ECR-CALC-0409.sheetsChangedMeanwhile',
            },
            409,
            'application/problem+json',
          );
        }

        throw new Error(`Unexpected request: ${url}`);
      }),
    );
    const shown = vi.spyOn(notifications, 'show');
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], {
      businessKey: 'DOC-1',
      createdAt: '2026-01-01T00:00:00Z',
      id: 1,
      nameL10n: null,
      projectId: 7,
      sheetCount: 1,
      sheetStates: { S1: 'Draft' },
    });
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    const { container } = render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );
    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    await waitFor(() => expect(shown).toHaveBeenCalled());
    render(<MantineProvider>{shown.mock.calls.map((call) => call[0].message)}</MantineProvider>, { container });
    expect(container.textContent).toContain(Detail);
    expect(invalidate.mock.calls.map((call) => JSON.stringify(call[0]?.queryKey))).toContain(JSON.stringify(['submission-target', 1]));
  });
});
