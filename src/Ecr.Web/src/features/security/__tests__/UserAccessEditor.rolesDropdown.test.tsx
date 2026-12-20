import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 1 (`lane1-roles-dropdown-traps-clicks.md`): none of
 * `Escape`, a click on the multiselect chevron, or a click elsewhere in the dialog
 * closed the open roles options list — it stayed ON TOP of Save/Cancel and
 * intercepted clicks meant for them (a click at the "Save" coordinates selected a
 * role instead of saving). The only working way to close the list while staying
 * in the dialog was `Tab` (blur).
 *
 * ✎ Here `MultiSelect` used to be replaced by a stub that drew its OWN
 * "dropdown" (`roles-dropdown-state`, its own `role="listbox"`), — supposedly
 * because the real one "hangs under jsdom". The cause of the hang was found and
 * eliminated: mutual recursion jsdom ↔ nwsapi on state pseudo-classes
 * (comment in `src/test/setup.ts`). Now the openness of the list is read from
 * the component ITSELF — by the presence of visible `role="option"` — so the test
 * finally verifies the behaviour it was written for, not an imitation.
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

function show(onClose: () => void): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <UserAccessEditor user={user} roles={roles} onClose={onClose} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const RolesLabel = '⟦security.roles⟧';

/**
 * Whether the roles list is open. Read from `MultiSelect` itself: while the list is
 * closed, Mantine hides the dropdown block, and there is no VISIBLE `role="option"` in
 * the tree (verified: `queryAllByRole('option', { hidden: true })`
 * is empty too).
 */
function rolesDropdownState(): 'open' | 'closed' {
  return screen.queryAllByRole('option').length > 0 ? 'open' : 'closed';
}

/**
 * Selected roles as `MultiSelect` itself shows them — as "pills" above the field.
 * This is the same assertion that `data-testid="roles-value"` of the stub used to read,
 * but from the real component tree.
 */
function selectedRoles(): string[] {
  return Array.from(document.querySelectorAll('.mantine-Pill-label')).map(
    (pill) => pill.textContent ?? '',
  );
}

/**
 * ⚠ Returns precisely the search field: as soon as the list is open, the "roles" label belongs to
 * TWO elements (the visible field and the hidden value field), and `getByLabelText`
 * after opening is already ambiguous.
 */
async function openRolesDropdown(): Promise<HTMLElement> {
  const field = await screen.findByLabelText(RolesLabel);
  expect(rolesDropdownState()).toBe('closed');

  fireEvent.click(field);
  expect(rolesDropdownState()).toBe('open');

  return field;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor: відкритий список ролей не блокує діалог (lane1)', () => {
  it('Escape закриває ЛИШЕ список ролей, не весь діалог', async () => {
    respond(['DataEntry']);
    const onClose = vi.fn();
    show(onClose);
    const rolesField = await openRolesDropdown();

    // ⛔ Mutation proof (RED before the fix): without `closeOnEscape={!rolesOpened}`
    // on `Modal` this same `Escape` would call `onClose` (the Modal's own
    // window-level capture-listener).
    fireEvent.keyDown(rolesField, { key: 'Escape' });

    expect(rolesDropdownState()).toBe('closed');
    expect(onClose).not.toHaveBeenCalled();
  });

  it('шеврон мультиселекту перемикає (toggle) список — відкриває і закриває', async () => {
    respond(['DataEntry']);
    show(() => {});
    await screen.findByLabelText(RolesLabel);
    expect(rolesDropdownState()).toBe('closed');

    const toggle = screen.getByTestId('roles-dropdown-toggle');

    // ⛔ Mutation proof: the stock `MultiSelect.onClick` for `searchable`
    // only calls `openDropdown()` — without its own toggle handler this
    // click would not change the state at all if it is already open.
    fireEvent.click(toggle);
    expect(rolesDropdownState()).toBe('open');

    fireEvent.click(toggle);
    expect(rolesDropdownState()).toBe('closed');
  });

  it('клік по реальній опції (role="option") всередині дропдауна проходить як звичайно', async () => {
    respond(['DataEntry']);
    show(() => {});
    await openRolesDropdown();

    // The `DataEntry` role is already assigned (server response above), so a click on
    // its option is a deselection.
    expect(selectedRoles()).toEqual(['Data entry']);

    fireEvent.click(screen.getByRole('option', { name: 'Data entry' }));

    // A click inside the dropdown block must NOT have been intercepted by the
    // capture handler — the multiselect's `onChange` fired as usual.
    expect(selectedRoles()).toEqual([]);
  });

  it('клік по Cancel, поки список відкритий, лише закриває список і НЕ скасовує діалог', async () => {
    respond(['DataEntry']);
    const onClose = vi.fn();
    show(onClose);
    await openRolesDropdown();

    // ⛔ The most important mutation proof: before the fix this click either cancelled
    // the WHOLE dialog (if it hit Cancel), or (in the real, non-stubbed
    // component) selected a role under the dropdown that stayed
    // on top of the button — never once doing "just close the list".
    fireEvent.click(screen.getByRole('button', { name: '⟦common.cancel⟧' }));

    expect(rolesDropdownState()).toBe('closed');
    expect(onClose).not.toHaveBeenCalled();

    // The second click, when the list is already closed, works as a regular button.
    fireEvent.click(screen.getByRole('button', { name: '⟦common.cancel⟧' }));
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});
