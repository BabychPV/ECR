import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { RoleView } from '@/api/types';
import { RoleBrowser } from '@/features/security/RoleBrowser';
import { keepMountedModalsTheme } from '@/test/keepMountedModals';

/**
 * B145: a role deletion dialog that has already closed does not delete A SECOND time, let alone a DIFFERENT role.
 *
 * ⛔ The hole (probe on base b746a5add, the real `RoleBrowser` + role list from the server): in the header the selected
 * role `Twin` (id 3) → More → Delete → confirmation: `DELETE /roles/3`. After the response the list
 * is re-read: role 3 is no longer in it, and the panel shows the FIRST role, `NightShift` (id 2): `RoleActions`
 * is not remounted, it just receives a different `role`. Then `close()`, and the dialog's own `Modal`
 * stays in the DOM for ~200 ms with a "Delete" button that read `role.id` at the moment of the click: the second click
 * of a double click sent `DELETE /roles/2`: deletion of another role that nobody confirmed.
 *
 * The protection is in `RoleActions` itself (its own `Modal`; the root protection `shared/ui/ConfirmModal` does not
 * reach here): the button acts only in an open dialog and not during a request, and the target (`id`, `code`) is fixed at the
 * moment of opening.
 *
 * Mutation proofs (`RoleActions.tsx`):
 * - remove `action !== 'delete'` from the "Delete" button condition → the first test goes red
 *   (`expected [ 'DELETE /api/v1/roles/3', …(1) ] to deeply equal [ 'DELETE /api/v1/roles/3' ]`; on the base
 *   the second one was `DELETE /api/v1/roles/2`, with the fixed target a repeated `DELETE /api/v1/roles/3`);
 * - send `role.id` instead of the fixed `target.id` → the second test goes red
 *   (`expected [ 'DELETE /api/v1/roles/2' ] to deeply equal [ 'DELETE /api/v1/roles/3' ]`).
 *
 * ⚠ No time dependence: `Modal` is real, the `keepMountedModalsTheme` theme leaves a closed dialog in the DOM
 * forever; server responses are released by the test.
 */

const NightShift: RoleView = {
  id: 2,
  code: 'NightShift',
  isActive: true,
  isBuiltIn: false,
  permissions: ['Document.View'],
  dangerousPermissions: [],
};

const Twin: RoleView = {
  id: 3,
  code: 'Twin',
  isActive: true,
  isBuiltIn: false,
  permissions: ['Document.View'],
  dangerousPermissions: [],
};

/** What `GET /roles` currently returns. */
let roles: RoleView[] = [];
/** Write requests that reached the "server". */
const sent: string[] = [];
/** Releases the response to the last `DELETE`; `null` means there was no request yet. */
let respond: (() => void) | null = null;

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');

      if (method === 'DELETE') {
        sent.push(`DELETE ${url}`);
        await new Promise<void>((resolve) => {
          respond = resolve;
        });
        // The server deleted it: the role is no longer in the list.
        roles = roles.filter((role) => !url.endsWith(`/roles/${String(role.id)}`));

        return new Response(null, { status: 204 });
      }

      if (url.endsWith('/api/v1/roles')) return json(roles);

      return json({});
    }),
  );
}

/** Like `SecurityPage`: the role list is the `['roles']` query that `RoleActions` invalidates after an action. */
function Host(): JSX.Element | null {
  const list = useQuery({ queryKey: ['roles'], queryFn: () => apiFetch<RoleView[]>('/api/v1/roles') });

  return list.data === undefined ? null : <RoleBrowser roles={list.data} permissions={[]} canManage />;
}

function show(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={keepMountedModalsTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?role=Twin']}>
          <Host />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

/** Opens the delete dialog of the selected role and returns its "Delete" button. */
async function openDelete(): Promise<{ dialog: HTMLElement; confirm: HTMLButtonElement }> {
  fireEvent.click(await screen.findByTestId('role-more'));
  fireEvent.click(await screen.findByRole('menuitem', { name: '⟦common.delete⟧' }));

  const dialog = await screen.findByRole('dialog');
  const confirm = within(dialog).getByRole('button', { name: '⟦common.delete⟧' }) as HTMLButtonElement;

  return { dialog, confirm };
}

const shownRole = (): string | null => screen.getByTestId('role-detail').getAttribute('aria-label');

afterEach(() => {
  roles = [];
  sent.length = 0;
  respond = null;
  vi.unstubAllGlobals();
});

describe('B145: видалення ролі — діалог, що закрився', () => {
  it('клік по «Delete» діалогу після видалення не шле другого DELETE (панель уже показує іншу роль)', async () => {
    roles = [NightShift, Twin];
    mockServer();
    show();

    await waitFor(() => {
      expect(shownRole()).toBe('Twin');
    });
    const { dialog, confirm } = await openDelete();
    expect(dialog.textContent).toContain('Twin');

    fireEvent.click(confirm);
    await waitFor(() => {
      expect(sent).toEqual(['DELETE /api/v1/roles/3']);
    });

    // The server deleted it, the list was re-read: the panel shows another role, the dialog is closed, the busy flag is cleared.
    respond?.();
    await waitFor(() => {
      expect(shownRole()).toBe('Night shift');
      expect(confirm).toHaveProperty('disabled', false);
      expect(screen.queryByRole('dialog')).toBeNull();
    });

    // Click on the button of the closed dialog: it is still in the DOM and not disabled.
    expect(confirm.isConnected).toBe(true);
    fireEvent.click(confirm);

    // An unprotected mutation starts immediately: a few event-loop ticks and the second DELETE would already be in the log.
    await new Promise<void>((resolve) => setImmediate(resolve));
    await new Promise<void>((resolve) => setImmediate(resolve));
    expect(sent).toEqual(['DELETE /api/v1/roles/3']);
    // And indeed nothing was deleted beyond what was confirmed.
    expect(roles).toEqual([NightShift]);
  });

  it('ціль зафіксована при відкритті: панель перемкнулася під відкритим діалогом — видаляється підтверджена роль', async () => {
    roles = [NightShift, Twin];
    mockServer();
    const client = show();

    await waitFor(() => {
      expect(shownRole()).toBe('Twin');
    });
    const { dialog, confirm } = await openDelete();
    expect(dialog.textContent).toContain('Twin');

    // While the dialog is open, the list was re-read without the selected role (another administrator removed it).
    roles = [NightShift];
    await client.invalidateQueries({ queryKey: ['roles'] });
    await waitFor(() => {
      expect(shownRole()).toBe('Night shift');
    });

    // The dialog still asks about the role it was opened for, and deletes exactly that one.
    expect(dialog.textContent).toContain('Twin');
    expect(dialog.textContent).not.toContain('Night shift');
    fireEvent.click(confirm);
    await waitFor(() => {
      expect(sent).toHaveLength(1);
    });
    expect(sent).toEqual(['DELETE /api/v1/roles/3']);
    respond?.();
  });
});
