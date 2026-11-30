import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * P-1129-ACCESS (AC-38) і P-1130-ADMIN-ALL (AC-44, AC-45): дії аркуша за рішеннями картки — власник повертає поданий аркуш без
 * `Document.Reopen`, адміністратор документів має всі дії без гранта й маршруту.
 *
 * ⛔ Мутації: прибрати гілку `myAccess === 'Owner'` у `canReopen` — червоніє «власник»; прибрати `administersAll` з `grant` —
 * червоніє «адміністратор»; прибрати умову `state === 'Submitted'` — червоніє «затверджений лише з правом».
 */
const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

let meAsked = 0;

function show(state: 'Draft' | 'Submitted' | 'Approved', card: Record<string, unknown>, grants: Record<string, string>): void {
  meAsked = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/submission-target')) {
        return json({ targetPeriodKey: PeriodKey, nextPeriodKey: null, periods: [{ periodKey: PeriodKey, submittable: true }] });
      }
      if (url.includes('/api/v1/me')) {
        meAsked += 1;
        return json({
          denies: [], grants, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Document.View'],
          simulatedForUserId: null, userId: 9, userName: 'owner',
        });
      }

      return json(null);
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', DocumentId, PeriodKey], {
    businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: DocumentId, nameL10n: null, projectId: 7, sheetCount: 1,
    sheetStates: { S1: state }, ...card,
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={DocumentId} sheetDefId={SheetDefId} sheetName="Emissions" periodKey={PeriodKey} state={state} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const Reopen = /workflow\.reopen\W?$/i;
const Submit = /workflow\.submit/i;
const Owner = { documentAccessMode: 'OwnerScoped', myAccess: 'Owner', canApproveSheets: true };

async function settled(): Promise<void> {
  await waitFor(() => expect(meAsked).toBeGreaterThan(0));
  await new Promise((resolve) => setTimeout(resolve, 300));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: режим власника й адміністратор', () => {
  it('власник повертає ПОДАНИЙ аркуш без Document.Reopen', async () => {
    show('Submitted', Owner, { 'Project:7': 'Submit' });
    expect(await screen.findByRole('button', { name: Reopen })).toBeTruthy();
  });

  it('затверджений — лише з правом; у Legacy — як було', async () => {
    show('Approved', Owner, { 'Project:7': 'Approve' });
    await settled();
    expect(screen.queryByRole('button', { name: Reopen })).toBeNull();
  });

  it('Legacy без права — кнопки немає', async () => {
    show('Submitted', { documentAccessMode: 'Legacy', myAccess: 'Role' }, { 'Project:7': 'Approve' });
    await settled();
    expect(screen.queryByRole('button', { name: Reopen })).toBeNull();
  });

  it('адміністратор документів подає й повертає без гранта й без Document.Reopen', async () => {
    show('Draft', { documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll', administersAll: true, canApproveSheets: true }, {});
    expect(await screen.findByRole('button', { name: Submit })).toBeTruthy();
  });

  it('адміністратор повертає затверджений, і звуження гранта на аркуш його не спиняє', async () => {
    show('Approved', { documentAccessMode: 'Legacy', myAccess: 'Role', administersAll: true }, { 'Project:7': 'Manage', 'Sheet:42': 'Read' });
    expect(await screen.findByRole('button', { name: Reopen })).toBeTruthy();
  });

  it('супервізор без гранта не подає', async () => {
    show('Draft', { documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll', administersAll: false, canApproveSheets: true }, {});
    await settled();
    expect(screen.queryByRole('button', { name: Submit })).toBeNull();
  });
});