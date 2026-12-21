import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * A request failure is not "no data" (the `data ?? []` class, example â€” #446).
 *
 * â›” A failure of `GET /permissions` drew the "roles Ã— permissions" matrix with no
 * permission columns at all: this read as "the roles have no permissions", and the new-role form
 * came out without checkboxes and allowed saving a role with no permissions. A failure of
 * `GET /roles` was visible only on the "Roles" tab.
 *
 * âš  The failures are real (`500` from `fetch`), not `mockRejectedValue`: the path is the same
 * as the one by which a failure arrives in the app.
 */
const Strings: Record<string, string> = {
  'security.createRole': 'New role',
  'security.createUser': 'New user',
  'common.save': 'Save',
};

const Roles = [
  { id: 1, code: 'Operators', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: ['Document.View'] },
];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const refusal = (detail: string): Response =>
  new Response(
    JSON.stringify({ type: 'about:blank', title: 'Internal Server Error', status: 500, detail, errorCode: 'ECR-SYS-0500', correlationId: 'cid-1' }),
    { status: 500, headers: { 'Content-Type': 'application/problem+json' } },
  );

function stubFetch(failing: 'permissions' | 'roles' | 'none'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (path.endsWith('/me')) {
        return json({ userId: 0, userName: 'test', language: 'en', isSimulation: false, permissions: ['Security.ManageRoles', 'Security.ManageUsers'] });
      }
      if (path.endsWith('/permissions')) {
        return failing === 'permissions' ? refusal('catalog') : json([{ code: 'Document.View', group: 'Document', isDangerous: false }]);
      }
      if (path.endsWith('/api/v1/roles')) return failing === 'roles' ? refusal('roles') : json(Roles);
      if (path.endsWith('/languages')) return json([{ code: 'en', nameNative: 'English', isDefault: true, isActive: true }]);
      if (path.endsWith('/users')) return json({ items: [], nextCursor: null, totalCount: 0 });
      return json([]);
    }),
  );
}

async function show(tab: string): Promise<void> {
  await loadCatalog('en', 'private');

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[`/admin/security?tab=${tab}`]}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

// âš  Not 400 s as in the neighbors: on a mutation every wait would hang up to the ceiling.
const Slow = 30_000;

describe('SecurityPage: відмова запиту не виглядає як порожні дані', () => {
  it('каталог прав не приїхав — причина з кодом, а НЕ матриця без колонок прав', async () => {
    stubFetch('permissions');
    await show('roles');

    const alert = await screen.findByRole('alert', {}, { timeout: Slow });
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');

    // â›” The roles arrived â€” and that is exactly why the old version drew a table with a single
    // column. Order matters: the assertion comes after the banner, i.e. when
    // the failure is already in state.
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByText('Operators')).toBeNull();
  }, Slow);

  it('дзеркало: обидва запити вдалі — матриця з колонкою права, банера немає', async () => {
    stubFetch('none');
    // âœŽ UI-37: the permissions table is the "Compare roles" view; by default the tab
    // shows one role as a list, and there is no table there.
    await show('roles&view=compare');

    const table = await screen.findByRole('table', {}, { timeout: Slow });
    expect(within(table).getByText('Document.View')).toBeTruthy();
    expect(screen.queryByRole('alert')).toBeNull();
  }, Slow);

  it('форма ролі без каталогу: причина у вікні, «Зберегти» вимкнено', async () => {
    stubFetch('permissions');
    await show('roles');

    await userEvent.click(await screen.findByRole('button', { name: 'New role' }, { timeout: Slow }));

    const dialog = await screen.findByRole('dialog', {}, { timeout: Slow });
    expect(within(dialog).getByRole('alert').textContent ?? '').toContain('ECR-SYS-0500');

    // âš  We fill in the required field, otherwise the button is disabled even without the fix.
    const boxes = await waitFor(() => {
      const found = within(dialog).getAllByRole('textbox');
      expect(found.length).toBe(2);
      return found;
    });
    await userEvent.type(boxes[0] as HTMLElement, 'NewRole');
    await userEvent.type(boxes[1] as HTMLElement, 'New role');

    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
  }, Slow);

  it('ролі не приїхали — на вкладці «Користувачі» це видно, а не лише на «Ролях»', async () => {
    stubFetch('roles');
    await show('users');

    const alert = await waitFor(() => screen.getByRole('alert'), { timeout: Slow });
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');
  }, Slow);
});
