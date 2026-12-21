import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 1: «Clearing all roles in the user "Access" modal removes
 * the only way to add a role back»
 * (`docs/build/audit-drafts/lane1-access-modal-roles-vanish.md`, severity
 * High).
 *
 * ⛔ The root cause — `AsyncBoundary`'s `isEmpty={() => selected.length === 0}`
 * checked the LIVE form state (the React state `selected`), not the server
 * response. As soon as the admin removed the last role chip in the `MultiSelect`,
 * `AsyncBoundary` instantly HID the `MultiSelect` itself and drew instead
 * a non-editable warning text — with no control to
 * add a role back. The only way out was "Cancel", which discarded ALL changes of the
 * session (including the email edit).
 *
 * ✎ Here `MultiSelect` used to be replaced by a "clear roles" button that directly
 * called `onChange([])` — supposedly because the real one "hangs under jsdom"
 * (`Q-299`). The cause of the hang was found and eliminated: mutual recursion
 * jsdom ↔ nwsapi on state pseudo-classes (comment in `src/test/setup.ts`).
 * A role is now removed by the same cross on the "pill" as with a mouse.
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
  { id: 1, code: 'DataEntry', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: [] },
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

/** Selected roles as `MultiSelect` shows them — as "pills" above the field. */
function selectedRoles(): string[] {
  return Array.from(document.querySelectorAll('.mantine-Pill-label')).map(
    (pill) => pill.textContent ?? '',
  );
}

/** The role removal crosses on the "pills" themselves. */
function roleRemoveButtons(): HTMLElement[] {
  return Array.from(document.querySelectorAll<HTMLElement>('.mantine-Pill-remove'));
}

describe('UserAccessEditor: очищення всіх ролей не ховає контроль вибору (lane1)', () => {
  it('зняття останньої ролі лишає MultiSelect на місці, поряд із попередженням', async () => {
    respond(['DataEntry']);
    show();

    // Wait for the assigned roles to load.
    await waitFor(() => {
      expect(selectedRoles()).toEqual(['Data entry']);
    });

    // The admin removes the last role — exactly the action from the audit repro, done with the same
    // cross on the "pill" as with a mouse in the browser.
    fireEvent.click(roleRemoveButtons()[0] as HTMLElement);

    // ⛔ Mutation proof (RED on unfixed code): before the fix this click
    // removed the `MultiSelect` from the DOM ENTIRELY (replaced by a non-editable
    // text) — this query would throw a "not found" exception.
    const rolesField = screen.getByLabelText(RolesLabel);
    expect(rolesField).toBeDefined();
    expect(selectedRoles()).toEqual([]);

    // The warning is shown ALONGSIDE the control, not INSTEAD of it.
    expect(screen.getByText('⟦security.noRolesTitle⟧')).toBeDefined();

    // The control stays interactive — a click opens the role list, i.e.
    // a role can REALLY be added back, not just "the field is still in the DOM".
    fireEvent.click(rolesField);
    expect(screen.getByRole('option', { name: 'Data entry' })).toBeDefined();
  });
});
