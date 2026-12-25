import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * P-1129-ACCESS (AC-38), P-1201-OWNER-REOPEN and P-1130-ADMIN-ALL (AC-44, AC-45): sheet actions per the card's decisions: the owner
 * returns a submitted and approved sheet without `Document.Reopen`, the document administrator has all actions without a grant or route.
 *
 * ⛔ Mutations: remove the `myAccess === 'Owner'` branch in `canReopen` and "owner" goes red; remove `administersAll` from `grant` and
 * "administrator" goes red; restore the `state === 'Submitted'` condition and "approved" goes red; any `myAccess` and
 * "executor" and "supervisor" go red; without `OwnerScoped` "Legacy"; without the prohibitions in `mayWorkflow` "prohibition".
 */
const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

let meAsked = 0;

function show(state: 'Draft' | 'Submitted' | 'Approved', card: Record<string, unknown>, grants: Record<string, string>, denies: string[] = []): void {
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
          denies, grants, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Document.View'],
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

  // ✎ P-1201-OWNER-REOPEN (human 01.12): until then an approved owner could return only with the permission.
  it('власник повертає ЗАТВЕРДЖЕНИЙ аркуш без Document.Reopen', async () => {
    show('Approved', Owner, { 'Project:7': 'Submit' });
    expect(await screen.findByRole('button', { name: Reopen })).toBeTruthy();
  });

  it.each([
    ['виконавець', { documentAccessMode: 'OwnerScoped', myAccess: 'Participant', canApproveSheets: false }],
    ['виконавець з рівнем Approve', { documentAccessMode: 'OwnerScoped', myAccess: 'Participant', canApproveSheets: true }],
    ['супервізор без права', { documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll', canApproveSheets: true }],
    ['Legacy', { documentAccessMode: 'Legacy', myAccess: 'Owner' }],
  ])('затверджений: %s без Document.Reopen кнопки не має', async (_who, card) => {
    show('Approved', card, { 'Project:7': 'Approve' });
    await settled();
    expect(screen.queryByRole('button', { name: Reopen })).toBeNull();
  });

  it.each(['Project:7', 'Sheet:42'])('затверджений: явна заборона %s ховає кнопку від власника', async (scope) => {
    show('Approved', Owner, { 'Project:7': 'Submit' }, [scope]);
    await settled();
    expect(screen.queryByRole('button', { name: Reopen })).toBeNull();
  });

  it('чернетка власника кнопки не має', async () => {
    show('Draft', Owner, { 'Project:7': 'Submit' });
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

  // ✎ P-1201-DEPUTY. ⛔ Mutations: do not pass `actsAsDeputy` to `effectiveGrant` and "submits" goes red; remove `canReopenSheets`
  // from `canReopen` and "reopens" goes red; without the prohibition check, "prohibition".
  const Deputy = {
    documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll', actsAsDeputy: true, canApproveSheets: true, canReopenSheets: true,
  };

  it.each([
    ['без гранта', {}],
    ['з роллю Read на проєкт', { 'Project:7': 'Read' }],
  ])('заступник %s подає замість власника', async (_case, grants: Record<string, string>) => {
    show('Draft', Deputy, grants);
    expect(await screen.findByRole('button', { name: Submit })).toBeTruthy();
  });

  it('заступник погоджує подане і перевідкриває затверджене без глобального права', async () => {
    show('Submitted', Deputy, {});
    expect(await screen.findByRole('button', { name: /workflow\.approve(Period \(|\W?$)/i })).toBeTruthy();
  });

  it('заступник перевідкриває затверджений', async () => {
    show('Approved', Deputy, {});
    expect(await screen.findByRole('button', { name: Reopen })).toBeTruthy();
  });

  it.each(['Project:7', 'Sheet:42'])('заступник: заборона %s ховає подання', async (scope) => {
    show('Draft', Deputy, {}, [scope]);
    await settled();
    expect(screen.queryByRole('button', { name: Submit })).toBeNull();
  });

  it('заступник: дрібніший грант на аркуш звужує', async () => {
    show('Draft', Deputy, { 'Project:7': 'Read', 'Sheet:42': 'Read' });
    await settled();
    expect(screen.queryByRole('button', { name: Submit })).toBeNull();
  });

  it('супервізор без гранта не подає', async () => {
    show('Draft', { documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll', administersAll: false, canApproveSheets: true }, {});
    await settled();
    expect(screen.queryByRole('button', { name: Submit })).toBeNull();
  });
});