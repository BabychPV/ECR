import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * UX audit of `SecurityPage`, finding 2/3: inactive roles and users
 * were signaled ONLY by `opacity={0.5}` on the row â€” no text, no
 * `aria-label`. Unnoticeable on a dim screen (low contrast exactly where
 * it should be most noticeable â€” "this is disabled"), and completely invisible to a screen reader:
 * `opacity` is not part of any element's accessible name.
 *
 * The test renders the real page (both tabs via the address â€” the same way
 * the component itself selects them, `useUrlState`) with a mocked catalog and
 * one ACTIVE and ONE INACTIVE row in each table â€” to prove
 * not only that "the badge is somewhere" but that it appears EXACTLY where isActive === false,
 * and is absent where isActive === true (otherwise "always show the badge"
 * would pass just like the correct fix).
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
    code: 'ActiveRole',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: [],
  },
  {
    id: 2,
    code: 'RetiredRole',
    isActive: false,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: [],
  },
];

const UsersResponse = {
  items: [
    {
      id: 1,
      userName: 'active.user',
      displayName: 'Active User',
      provider: 'Windows',
      email: 'active@example.com',
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
    {
      id: 2,
      userName: 'retired.user',
      displayName: 'Retired User',
      provider: 'Windows',
      email: null,
      isActive: false,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
  ],
  nextCursor: null,
  totalCount: 2,
};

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
      if (url.includes('/users')) {
        return new Response(JSON.stringify(UsersResponse), {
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

function renderTab(tab: 'roles' | 'users') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/admin/security?tab=${tab}`]}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}


/**
 * A role row in the left list (UI-37: the tab is a list of roles and the permissions of the selected one, not
 * a table). âš  The selected role's name also appears in the heading on the right, so
 * a text search is ambiguous â€” the row is taken by `data-role-item`.
 */
async function roleRow(code: string): Promise<HTMLElement> {
  return waitFor(() => {
    const row = document.querySelector<HTMLElement>(`[data-role-item="${code}"]`);
    expect(row).not.toBeNull();
    return row as HTMLElement;
  });
}

describe('SecurityPage: текстовий індикатор неактивності (знахідка 2/3)', () => {
  it('роль isActive=false отримує бейдж «inactive»; активна роль — ні', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderTab('roles');

    const retiredCell = await roleRow('RetiredRole');
    const activeCell = await roleRow('ActiveRole');
    expect(retiredCell).not.toBeNull();
    expect(activeCell).not.toBeNull();

    // â›” Mutation proof: the badge must be EXACTLY in the inactive role's cell.
    expect(within(retiredCell as HTMLElement).getByText('inactive')).not.toBeNull();
    // â›” And EXACTLY not in the active one's â€” otherwise "always show"
    // would pass this test too.
    expect(within(activeCell as HTMLElement).queryByText('inactive')).toBeNull();
  });

  it('користувач isActive=false отримує бейдж «inactive»; активний — ні', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderTab('users');

    const retiredCell = (await screen.findByText('retired.user')).closest('td');
    const activeCell = (await screen.findByText('active.user')).closest('td');
    expect(retiredCell).not.toBeNull();
    expect(activeCell).not.toBeNull();

    expect(within(retiredCell as HTMLElement).getByText('inactive')).not.toBeNull();
    expect(within(activeCell as HTMLElement).queryByText('inactive')).toBeNull();
  });
});
