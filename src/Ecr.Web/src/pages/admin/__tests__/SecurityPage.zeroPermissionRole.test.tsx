import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * UI audit, lane 1: `lane1-zero-permission-role-no-warning.md` — a role with
 * no permission at all (neither ordinary nor dangerous) in the roles table looked
 * the same as a role narrowed deliberately: the row is empty, and nothing explains
 * the difference between «as designed» and «does nothing».
 *
 * The test proves the «no permissions» badge EXACTLY where `permissions` and
 * `dangerousPermissions` are both empty, and EXACTLY NOT where at least one of
 * the two is non-empty — otherwise «always show» or «always hide» would pass
 * just like the correct fix.
 */

const SeededStrings: Record<string, string> = {
  'security.role': 'Role',
  'security.login': 'Login',
  'security.name': 'Name',
  'security.kind': 'Kind',
  'security.userState': 'State',
  'security.access': 'Access',
  'security.alerts': 'Alerts',
  'security.builtIn': 'built-in',
  'security.inactive': 'inactive',
  'security.dangerous': '{count} dangerous permission(s)',
  'security.noPermissions': 'no permissions',
  'security.mustChangePassword': 'Must change password',
  'security.lockedOut': 'Locked out',
  'security.bootstrap': 'Bootstrap',
  'security.noUsers': 'No users',
  'security.noUsersHint': 'No users hint',
  'security.noRoles': 'No roles',
  'security.noRolesHint': 'No roles hint',
  'security.alertsNeedEmail': 'Needs an email address',
};

const RolesResponse = [
  {
    id: 1,
    code: 'EmptyRole',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: [],
  },
  {
    id: 2,
    code: 'GrantingRole',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: ['Document.View'],
  },
  {
    id: 3,
    code: 'DangerousOnlyRole',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: ['Security.ManageUsers'],
    permissions: [],
  },
];

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return new Response(
          JSON.stringify({ languageCode: 'en', revision: 1, strings: SeededStrings }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/roles')) {
        return new Response(JSON.stringify(RolesResponse), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/me')) {
        return new Response(
          JSON.stringify({
            userId: 0,
            userName: 'test',
            language: 'en',
            permissions: [],
            isSimulation: false,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

beforeEach(() => {
  stubFetch();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderRoles() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?tab=roles']}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}


/**
 * The role row in the list on the left (UI-37: the tab is a list of roles plus the permissions of the selected one, not
 * a table). ⚠ The name of the selected role also stands in the header on the right, so
 * a search by text is ambiguous — the row is taken by `data-role-item`.
 */
async function roleRow(code: string): Promise<HTMLElement> {
  return waitFor(() => {
    const row = document.querySelector<HTMLElement>(`[data-role-item="${code}"]`);
    expect(row).not.toBeNull();
    return row as HTMLElement;
  });
}

describe('SecurityPage: попередження про роль без жодного права (lane1)', () => {
  it('роль без permissions і dangerousPermissions отримує бейдж «no permissions»', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderRoles();

    const emptyCell = await roleRow('EmptyRole');
    const grantingCell = await roleRow('GrantingRole');
    const dangerousCell = await roleRow('DangerousOnlyRole');
    expect(emptyCell).not.toBeNull();
    expect(grantingCell).not.toBeNull();
    expect(dangerousCell).not.toBeNull();

    // ⛔ Mutation proof: the badge stands EXACTLY in the cell of the role with no
    // permission.
    expect(within(emptyCell as HTMLElement).getByText('no permissions')).not.toBeNull();

    // ⛔ And EXACTLY does NOT stand where there is an ordinary permission...
    expect(within(grantingCell as HTMLElement).queryByText('no permissions')).toBeNull();

    // ...or only a dangerous one — it also counts as «gives something» for the purpose of
    // this warning (the admin saw at least one effect of assigning the role).
    expect(within(dangerousCell as HTMLElement).queryByText('no permissions')).toBeNull();
  });
});
