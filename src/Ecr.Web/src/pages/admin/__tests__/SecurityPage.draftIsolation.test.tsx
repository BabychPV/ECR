import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import type { ComponentProps, JSX } from 'react';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * A live defect (2026-09-24, measured on a stand): typing in the "New role" dialog â€”
 * median 97â€“120 ms per character (dev) versus 28â€“52 ms in the other dialogs. Cause:
 * the dialog draft (code, name, permissions) was `SecurityPage` state, and every
 * character re-rendered the roles Ã— 41 permissions matrix.
 *
 * â›” The spy is on Mantine's `Table`: on the "Roles" tab it is exactly the matrix (there are no tables in
 * dialogs), so the assertion is precisely that typing does not touch the
 * matrix.
 *
 * â›” Mutation proof: returning the draft to the page (the previous version of
 * `SecurityPage.tsx`, where `roleCode`/`roleName` are page `useState`) gives
 * a red test here â€” the matrix render counter grows with every character.
 */

const renders = vi.hoisted(() => ({ table: 0, roles: 0 }));

/*
 * âœŽ UI-37: the "Roles" tab is no longer a table â€” it is a list of roles and the permissions of the
 * selected one (`RoleBrowser`). The spy on it is the same assertion: typing in the
 * dialog does not re-render the tab content.
 */
vi.mock('@/features/security/RoleBrowser', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/security/RoleBrowser')>();
  const Real = actual.RoleBrowser;

  function SpyRoleBrowser(props: ComponentProps<typeof Real>): JSX.Element {
    renders.roles += 1;
    return <Real {...props} />;
  }

  return { ...actual, RoleBrowser: SpyRoleBrowser };
});

vi.mock('@mantine/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@mantine/core')>();
  const Real = actual.Table;

  function SpyTable(props: ComponentProps<typeof Real>): JSX.Element {
    renders.table += 1;
    return <Real {...props} />;
  }

  return { ...actual, Table: Object.assign(SpyTable, Real) };
});

const SeededStrings: Record<string, string> = {
  'security.roles': 'Roles',
  'security.users': 'Users',
  'security.role': 'Role',
  'security.createRole': 'New role',
  'security.createUser': 'New user',
  'security.roleCode': 'Code',
  'security.roleName': 'Name',
  'security.login': 'Login',
  'security.name': 'Display name',
  'common.save': 'Save',
  'common.cancel': 'Cancel',
};

const Permissions = [
  { code: 'Document.View', isDangerous: false },
  { code: 'Template.Edit', isDangerous: false },
];

const Roles = [
  { id: 1, code: 'Viewer', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: ['Document.View'] },
];

const Users = [
  {
    id: 5,
    userName: 'admin',
    displayName: 'Admin',
    provider: 'Local',
    isActive: true,
    receivesAlerts: false,
    email: 'a@example.test',
    mustChangePassword: false,
    isLockedOut: false,
    isBootstrapAdmin: false,
    lastSignInAt: null,
  },
];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

let fetchMock: ReturnType<typeof vi.fn>;

beforeEach(async () => {
  fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);

    if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
    if (url.includes('/me')) {
      return json({
        userId: 0,
        userName: 'test',
        language: 'en',
        permissions: ['Security.ManageRoles', 'Security.ManageUsers'],
        isSimulation: false,
      });
    }
    if (init?.method === 'POST') return json({ id: 99 });
    if (url.includes('/permissions')) return json(Permissions);
    if (url.includes('/languages')) return json([{ code: 'en', nameNative: 'English', ordinal: 1, isDefault: true }]);
    if (url.includes('/roles')) return json(Roles);

    if (url.includes('/users')) return json({ items: Users, nextCursor: null, totalCount: 1 });

    return json([]);
  });
  vi.stubGlobal('fetch', fetchMock);
  await loadCatalog('en', 'private');
  renders.table = 0;
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function show(tab: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/admin/security?tab=${tab}`]}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Types text character by character â€” each character as a separate event, like a person. */
function typeInto(input: HTMLElement, text: string): void {
  let value = '';
  for (const ch of text) {
    value += ch;
    fireEvent.change(input, { target: { value } });
  }
}

/**
 * Waits until the late loading (lazy panels, requests) stops rendering
 * tables: otherwise a render from an arriving response would be counted as typing.
 */
async function settle(): Promise<void> {
  let last = -1;
  while (last !== renders.table + renders.roles) {
    last = renders.table + renders.roles;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

function postBody(path: string): unknown {
  const call = fetchMock.mock.calls.find(
    ([input, init]) => String(input).endsWith(path) && (init as RequestInit | undefined)?.method === 'POST',
  );
  expect(call, `POST на ${path}`).toBeDefined();
  return JSON.parse(String((call?.[1] as RequestInit).body));
}

describe('SecurityPage — друк у діалогах не перерендерює матрицю ролей', () => {
  it('«New role»: набір коду й назви не рендерить матрицю, а збереження везе введене', async () => {
    show('roles');
    await screen.findByRole('heading', { name: 'Viewer' });

    fireEvent.click(screen.getByRole('button', { name: 'New role' }));
    const dialog = await screen.findByRole('dialog');
    const code = await within(dialog).findByRole('textbox', { name: /^Code/ });
    const name = await within(dialog).findByRole('textbox', { name: /Name · English/ });

    await settle();
    const before = renders.roles;
    // The spy really sits on the tab (otherwise "0 renders" would always be true).
    expect(before).toBeGreaterThan(0);
    typeInto(code, 'AUDITOR');
    typeInto(name, 'Auditor');
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Template\.Edit/ }));

    // The form really updates on every character â€” otherwise "zero renders of the
    // matrix" would also be true for a broken field.
    expect((code as HTMLInputElement).value).toBe('AUDITOR');
    expect((name as HTMLInputElement).value).toBe('Auditor');
    expect(renders.roles - before).toBe(0);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));

    await waitFor(() => {
      expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'POST')).toBe(true);
    });
    expect(postBody('/api/v1/roles')).toEqual({
      code: 'AUDITOR',
      nameL10n: { en: 'Auditor' },
      permissionCodes: ['Template.Edit'],
    });
  });

  it('«New user»: набір логіна не рендерить таблицю користувачів, а збереження везе введене', async () => {
    show('users');
    await screen.findByText('admin');

    fireEvent.click(await screen.findByRole('button', { name: 'New user' }));
    const dialog = await screen.findByRole('dialog');
    const login = await within(dialog).findByRole('textbox', { name: /^Login/ });
    const display = within(dialog).getByRole('textbox', { name: /^Display name/ });

    await settle();
    const before = renders.table;
    typeInto(login, 'jdoe');
    typeInto(display, 'John Doe');

    expect((login as HTMLInputElement).value).toBe('jdoe');
    expect(renders.table - before).toBe(0);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));

    await waitFor(() => {
      expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'POST')).toBe(true);
    });
    expect(postBody('/api/v1/users')).toMatchObject({ userName: 'jdoe', displayName: 'John Doe' });
  });
});
