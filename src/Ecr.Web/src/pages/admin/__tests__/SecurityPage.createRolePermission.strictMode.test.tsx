import { StrictMode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * A live defect found by a first-person UX pass (document creation,
 * `CreateDocumentModal.tsx`, the same class), now confirmed here too:
 * the permission checkbox in the create-role modal read `event.currentTarget.checked`
 * LAZILY, INSIDE the `setRolePermissions` updater function.
 *
 * â›” `event.currentTarget` is a field of a SYNTHETIC event, and React nulls it
 * right after the handler finishes. `main.tsx` renders the whole app
 * inside `<StrictMode>`, which deliberately calls the `setState` updater function
 * TWICE (to catch impure updaters) â€” and on the second call
 * `event.currentTarget` is already `null`: `TypeError: Cannot read properties of
 * null (reading 'checked')`, and with no `ErrorBoundary` on the route â€” the whole
 * app is replaced by React Router's bare "Unexpected Application Error!".
 *
 * âš  The permission checkbox is a PLAIN Mantine `Checkbox`, not a `Select`/`Combobox`: unlike
 * `CreateDocumentModal.tsx` (where the sheet checkbox hides behind
 * two `Select`s), it can be reached here by real interaction without the risk of the
 * hang documented near `SecurityPage.passwordToggle.test.tsx`
 * (that hang is specifically about clicking a `Select` dropdown OPTION,
 * which is absent here: the "New role" button opens the modal with a direct click).
 */
const SeededStrings: Record<string, string> = {
  'security.roles': 'Roles',
  'security.grants': 'Grants',
  'security.users': 'Users',
  'security.createRole': 'New role',
  'security.roleCode': 'Code',
  'security.roleName': 'Name',
  'security.permissions': 'Permissions',
};

const Permissions = [{ code: 'Template.Edit', group: 'Template', isDangerous: false }];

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
      if (url.includes('/me')) {
        return new Response(
          JSON.stringify({
            userId: 0,
            userName: 'test',
            language: 'en',
            permissions: ['Security.ManageRoles'],
            isSimulation: false,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/permissions')) {
        return new Response(JSON.stringify(Permissions), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      // `/roles`, `/languages` â€” bare arrays, NOT a paginated shape: this
      // card does not touch them, an empty list is perfectly fine.
      // `/languages` is read by `LocalizedInput` (the modal's "Name" field).
      if (url.includes('/roles') || url.includes('/languages')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      // `/users` â€” a paginated response (`UserPage`); this card does not
      // touch it either.
      return new Response(JSON.stringify({ items: [], nextCursor: null, totalCount: 0 }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

function show() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <StrictMode>
      <MantineProvider theme={withTestDefaults(theme)}>
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={['/admin/security?tab=roles']}>
            <SecurityPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>
    </StrictMode>,
  );
}

describe('SecurityPage: чекбокс права в модалці створення ролі під StrictMode', () => {
  it('позначення права не розбиває застосунок', async () => {
    stubFetch();

    // âš  The test mounts `SecurityPage` directly, WITHOUT `AppLayout` â€” it is
    // `AppLayout` that calls `loadCatalog(me.language, 'private')` in its
    // effect (`SecurityPage.usersHeader.test.tsx` â€” the same technique).
    // Without this call `loaded` stays empty and every `t()` returns
    // a marked key (`âŸ¦security.createRoleâŸ§`), regardless of the fix being
    // checked here.
    await loadCatalog('en', 'private');

    const user = userEvent.setup();
    show();

    const createButton = await screen.findByRole('button', { name: 'New role' });
    await user.click(createButton);

    const checkbox = await screen.findByRole('checkbox', { name: /Template\.Edit/ });

    // â›” RED before the fix: the second (StrictMode) call of the
    // `setRolePermissions` updater threw a `TypeError`, and the click would not complete normally.
    await user.click(checkbox);

    expect((checkbox as HTMLInputElement).checked).toBe(true);
  });
});
