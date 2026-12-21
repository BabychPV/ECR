import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 1: `lane1-zero-permission-role-no-warning.md` —
 * the assigned list of roles COULD be non-empty and at the same time grant
 * no right at all. `AsyncBoundary`'s "no roles" (`Q-254`) does not see this
 * at all: from the multiselect's point of view the role is ASSIGNED, the form looks ready
 * to save, and there is no hint as to why the account still
 * sees nothing.
 *
 * ✎ Here `MultiSelect` was replaced by a stub control with two buttons — supposedly
 * because the real one "hangs under jsdom". The cause of the hang was found and
 * eliminated: mutual recursion jsdom ↔ nwsapi on state pseudo-classes
 * (comment in `src/test/setup.ts`). The role is chosen in the real list.
 */

const user: UserView = {
  id: 7,
  userName: 'ivanov',
  displayName: 'Іванов',
  email: null,
  provider: 'Local',
  isActive: true,
  isBootstrapAdmin: false,
  isLockedOut: false,
  mustChangePassword: false,
  receivesAlerts: false,
  lastSignInAt: null,
};

const roles: RoleView[] = [
  { id: 1, code: 'EmptyRole', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: [] },
  {
    id: 2,
    code: 'GrantingRole',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: ['Document.View'],
  },
];

function respond(body: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <UserAccessEditor user={user} roles={roles} onClose={() => {}} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const RolesLabel = '⟦security.roles⟧';

/** The selected roles as `MultiSelect` shows them — as "pills" above the field. */
function selectedRoles(): string[] {
  return Array.from(document.querySelectorAll('.mantine-Pill-label')).map(
    (pill) => pill.textContent ?? '',
  );
}

/**
 * Chooses a role in the real list.
 *
 * ⚠ The field is taken BEFORE the list is opened: as soon as the list is open, the "roles" label
 * has two elements, and `getByLabelText` becomes ambiguous.
 */
async function pickRole(code: string): Promise<void> {
  const field = await screen.findByLabelText(RolesLabel);
  expect(selectedRoles()).toEqual([]);

  fireEvent.click(field);
  fireEvent.click(screen.getByRole('option', { name: code }));
}

describe('UserAccessEditor: попередження, коли обрані ролі нічого не дають (lane1)', () => {
  it('обрана роль без жодного права показує попередження «grants nothing»', async () => {
    respond([]);
    show();

    await pickRole('Empty role');

    // ⛔ Mutation proof: the warning appears EXACTLY when all the
    // selected roles are empty of rights.
    expect(await screen.findByText('⟦security.rolesGrantNothingTitle⟧')).toBeDefined();
  });

  it('обрана роль, що дає право, попередження НЕ показує', async () => {
    respond([]);
    show();

    await pickRole('Granting role');

    await waitFor(() => {
      expect(selectedRoles()).toEqual(['Granting role']);
    });

    // ⛔ And EXACTLY does not appear when the selected role gives something — otherwise
    // "show always" would pass the same as the correct fix.
    expect(screen.queryByText('⟦security.rolesGrantNothingTitle⟧')).toBeNull();
  });
});
