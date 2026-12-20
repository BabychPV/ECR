import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * The user access dialog (with the effective-access breakdown, `FV-6.16`) is a LAZY chunk (`D-132`):
 * closing it returns focus to the "Access" button that opened it (WCAG 2.4.3).
 *
 * â›” Mantine remembers the opener only when `opened` CHANGES (`useFocusReturn` â†’ `useDidUpdate`),
 * while a lazy dialog on the FIRST open is mounted already open â€” and Escape left focus on `body`.
 * So both opens are checked: the first (mount) and the second (the same mounted dialog).
 *
 * â›” Mutation proof (local, 2026-10-02): without `accessFocus.remember()`/`restore()` in `SecurityPage`
 * the first open is red â€” focus after Escape is on `body`.
 */
const Strings: Record<string, string> = {
  'security.users': 'Users',
  'security.access': 'Access',
  'common.cancel': 'Cancel',
  'groupRoles.validFrom': 'Valid from',
};

const Users = {
  items: [
    {
      id: 1,
      userName: 'jdoe',
      displayName: 'Jane Doe',
      provider: 'Local',
      email: null,
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
      roleIds: [],
    },
  ],
  nextCursor: null,
  totalCount: 1,
};

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

beforeEach(() => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (/\/users(\?|$)/.test(url)) return json(Users);
      if (/\/api\/v1\/me(\?|$)/.test(url)) {
        return json({
          userId: 0,
          userName: 'admin',
          language: 'en',
          permissions: ['Security.ManageUsers', 'Security.ManageRoles'],
          isSimulation: false,
        });
      }

      return json([]);
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SecurityPage: лінивий діалог доступу повертає фокус відкривачу', () => {
  it('перше й друге відкриття — Escape повертає фокус на «Access»', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    // â›” job `shuffle` (run 42776777315, seed 23107): the vitest worker spun on this file for eight minutes and died
    // `Worker exited â€¦ exit code 1` with no failed test. The cause is not the product but `act()`: Enter here
    // was sent while the PAGE's lazy chunks were still arriving (the "Users" tab â€” `GroupAssignmentsPanel` with a lazy
    // `DateInput`, the "New role"/"New user" wrappers). Under load (CI; locally â€” 12 parallel runs,
    // 2â€“4 of 12 hung) React in the synchronous `flushActQueue` endlessly restarted renders of `Suspense` boundaries,
    // whose `import()` cannot finish until the loop yields control; the `act` queue grew by millions of
    // tasks until the heap was exhausted. So we load the page chunks BEFORE rendering, and below we wait until the deepest
    // of them (`DateInput` in the group panel) is already on screen. The access dialog itself is NOT preloaded: its first
    // open still mounts the lazy chunk already open â€” which is exactly what is checked here.
    await Promise.all([
      import('@/features/security/GroupAssignmentsPanel'),
      import('@/features/security/CreateRoleModal'),
      import('@/features/security/CreateUserModal'),
      import('@/shared/dates/DateInputWithStyles'),
    ]);

    const user = userEvent.setup();
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter initialEntries={['/admin/security?tab=users']}>
            <SecurityPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    const opener = await screen.findByRole('button', { name: /^Access · / });
    await screen.findByLabelText('Valid from');

    for (const attempt of ['перше', 'друге']) {
      opener.focus();
      await user.keyboard('{Enter}');

      const dialog = await screen.findByRole('dialog');
      await waitFor(() => expect(dialog.contains(document.activeElement), `${attempt}: фокус у діалозі`).toBe(true));

      await user.keyboard('{Escape}');

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await waitFor(() => expect(document.activeElement, `${attempt}: фокус на відкривачі`).toBe(opener));
    }
  }, 60_000);
});
