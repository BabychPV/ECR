import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider, Menu } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentActionBar } from '../DocumentActionBar';

/**
 * P-1201-SUBMIT-LOCK (людина 01.12; скасовує D-445): на поданому аркуші пункту «Import…» немає нікому, зокрема погоджувачеві
 * поточного кроку, — Approve/Reject лишаються. Мутація: `showImport = canImport` без `!readOnly` — червоніє.
 */

const Feb = 202602;

const user = (grant: 'Approve' | 'Write') => ({
  denies: [],
  grants: { 'Project:7': grant },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View', 'Document.Import'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'approver',
});

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function mockFetch(grant: 'Approve' | 'Write'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      // ✎ PB2-P2-2: хто погоджує поданий аркуш, вирішує відповідь сервера; тут — як за грантом (Approve → так).
      if (url.includes('/approver-edit')) return json({ canApproverEdit: grant === 'Approve' });
      if (url.includes('/api/v1/me')) return json(user(grant));
      if (url.includes('/submission-target')) {
        return json({
          targetPeriodKey: null,
          nextPeriodKey: null,
          periods: [{ periodKey: Feb, state: 'Open', sheetStatus: 'Submitted', submittable: false }],
          monthColumns: [],
        });
      }
      if (url.includes('/recall')) return json({ canRecall: false });
      if (url.includes('/workflow/history')) return json([]);

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, Feb], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: { S1: 'Submitted' },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentActionBar
          documentId={1}
          periodKey={Feb}
          sheetDefId={42}
          sheetCode="S1"
          sheetName="Water"
          state="Submitted"
          lock={null}
          readOnly
          language="en"
          canImport
          canExport={false}
          validate={{ loading: false, run: () => undefined }}
          // Сталий пункт, щоб «More» малювалась і без імпорту (меню без пунктів не малюється).
          documentItems={[<Menu.Item key="probe">probe</Menu.Item>]}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Відкриває «More», коли рядок дій уже остаточний (профіль і ціль подання доїхали). */
async function openMore(): Promise<void> {
  const more = await screen.findByTestId('document-more');
  await waitFor(() => expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes('/api/v1/me'))).toBe(true));
  await waitFor(() => expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes('/approver-edit'))).toBe(true));
  await userEvent.setup().click(more);
  await screen.findByRole('menuitem', { name: 'probe' });
}

const importItem = (): HTMLElement | null => screen.queryByRole('menuitem', { name: /import\.pick/ });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DocumentActionBar: на поданому аркуші імпорту немає (P-1201-SUBMIT-LOCK)', () => {
  it('погоджувач поточного кроку — Approve/Reject є, «Import…» немає', async () => {
    mockFetch('Approve');
    show();

    await screen.findByRole('button', { name: '⟦workflow.approvePeriod (period=February 2026)⟧' });
    await openMore();

    expect(importItem()).toBeNull();
  });

  it('без права погоджувати (Write) — пункту немає', async () => {
    mockFetch('Write');
    show();
    await openMore();

    expect(importItem()).toBeNull();
  });
});
