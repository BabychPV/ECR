import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserRoleAssignmentView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { humanizeRoleCode } from '@/features/security/roleLabel';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { testTheme } from '@/test/render';

/**
 * P-1201-OWNER-ROLE / P-1201-DEPUTY (AC-7, AC-8): the role validity period in the user form and the "whole project only" role scope.
 *
 * ⛔ MUTATIONS: `validityToSend` → `undefined` - "sends dates" and "change the period" turn red; `datesReversed` → `false` - "from later than to"
 * turns red; `roleIsWholeProjectOnly` → `false` - "sheets are not set" turns red; in `useUserRoleScopes` skip the
 * scope of the period row - "change the period" turns red (the scope would disappear).
 */
const user: UserView = {
  id: 7, userName: 'ivanov', displayName: 'Іванов', email: null, provider: 'Local', isActive: true, isBootstrapAdmin: false,
  isLockedOut: false, mustChangePassword: false, receivesAlerts: false, lastSignInAt: null,
};

const role = (id: number, code: string, permissions: string[]): RoleView => ({
  id, code, isActive: true, isBuiltIn: true, dangerousPermissions: [], permissions,
});

const roles = [
  role(1, 'DataEntry', ['Document.View']),
  role(2, 'DocumentDeputy', ['Document.View', 'Document.ViewAll', 'Document.ApproveAny', 'Document.ActAsDeputy']),
];

let puts: Record<string, unknown>[] = [];

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function show(assigned: string[], assignments: UserRoleAssignmentView[]): HTMLElement {
  puts = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (init?.method === 'PUT') {
        if (url.endsWith('/roles')) puts.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        return url.endsWith('/roles') ? json({ roles: 1 }) : new Response(null, { status: 204 });
      }
      if (url.includes('/role-assignments')) return json(assignments);
      if (url.includes('/security/projects')) return json([{ id: 5, code: 'P5', nameL10n: { values: { en: 'Land' } } }]);
      if (url.includes('/security/project-sheets')) return json([]);
      return json(assigned);
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <UserAccessEditor user={user} roles={roles} onClose={() => {}} />
      </QueryClientProvider>
    </MantineProvider>,
  ).baseElement;
}

const save = (): HTMLButtonElement => screen.getByRole('button', { name: '⟦common.save⟧' });
const from = (code: string): Promise<HTMLElement> => screen.findByLabelText(`⟦groupRoles.validFrom⟧ · ${humanizeRoleCode(code)}`, undefined, { timeout: 15_000 });
const to = (code: string): Promise<HTMLElement> => screen.findByLabelText(`⟦groupRoles.validTo⟧ · ${humanizeRoleCode(code)}`, undefined, { timeout: 15_000 });

function type(input: HTMLElement, value: string): void {
  fireEvent.change(input, { target: { value } });
  fireEvent.blur(input);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor: строк дії ролі', () => {
  it('шле дати обраної ролі; без дат поля validity немає', async () => {
    show(['DataEntry'], [{ roleCode: 'DataEntry', validFrom: null, validTo: null, scope: null }]);
    const start = await from('DataEntry');
    fireEvent.click(save());
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({ roleCodes: ['DataEntry'] });

    type(start, '2026-12-01');
    type(await to('DataEntry'), '2026-12-14');
    await waitFor(() => expect((start as HTMLInputElement).value).toBe('2026-12-01'));
    fireEvent.click(save());
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]).toEqual({
      roleCodes: ['DataEntry'],
      validity: { DataEntry: { validFrom: '2026-12-01', validTo: '2026-12-14' } },
    });
  });

  it('«з» пізніше за «по» — помилка біля поля, зберегти не можна', async () => {
    show(['DataEntry'], [{ roleCode: 'DataEntry', validFrom: null, validTo: null, scope: null }]);
    type(await from('DataEntry'), '2026-12-14');
    type(await to('DataEntry'), '2026-12-01');
    expect(await screen.findByText('⟦groupRoles.validityOrder⟧')).toBeTruthy();
    expect(save().disabled).toBe(true);
  });

  it('чинна строкова роль: «Change» повертає її у форму зі строком, а область лишається збереженою', async () => {
    const base = show([], [
      { roleCode: 'DocumentDeputy', validFrom: '2026-01-01', validTo: '2999-12-31', scope: { projects: [5] } },
    ]);
    fireEvent.click(await screen.findByRole('button', { name: /security\.changeRoleDatesNamed/ }));
    expect(((await from('DocumentDeputy')) as HTMLInputElement).value).toBe('2026-01-01');
    await waitFor(() => expect(screen.getByText('Land (P5)')).toBeTruthy());

    // P-1201-LIMITS: a deputy can choose sheets and months; the form explains what they will open.
    expect(screen.getByText('⟦security.scopeDocumentRoleHint⟧')).toBeTruthy();
    expect((screen.getByRole('textbox', { name: '⟦security.scopeSheets⟧ · Document deputy' }) as HTMLInputElement).disabled).toBe(false);
    const month = screen.getByRole('textbox', { name: '⟦security.scopePeriodFrom⟧ · Document deputy' }) as HTMLInputElement;
    expect(month.disabled).toBe(false);
    const violations = await findViolations(base.querySelector('.mantine-Modal-body') ?? base);
    expect(violations, describeViolations(violations)).toEqual([]);

    type(await to('DocumentDeputy'), '2026-12-31');
    type(month, '2026-11');
    type(screen.getByRole('textbox', { name: '⟦security.scopePeriodTo⟧ · Document deputy' }) as HTMLInputElement, '2026-11');
    fireEvent.click(save());
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({
      roleCodes: ['DocumentDeputy'],
      validity: { DocumentDeputy: { validFrom: '2026-01-01', validTo: '2026-12-31' } },
      scopes: { DocumentDeputy: { projects: [5], periods: { from: 202611, to: 202611 } } },
    });
  });

  it('роль лише «з» дати видно у формі, а не мовчки схована', async () => {
    show([], [{ roleCode: 'DataEntry', validFrom: '2999-01-01', validTo: null, scope: null }]);
    expect(await screen.findByText(/security\.roleValidFrom/)).toBeTruthy();
  });

  it('P-1201-LIMITS: строкова роль показує пояс, за яким діють дати', async () => {
    show([], [{ roleCode: 'DataEntry', validFrom: null, validTo: '2999-12-31', scope: { projects: [5] }, validityZones: ['Asia/Atyrau'] }]);
    expect((await screen.findByText(/security\.roleValidityZone/)).getAttribute('data-role-validity')).toBe('zone');
  });
});