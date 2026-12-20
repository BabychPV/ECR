import { describe, it, expect, afterEach, beforeAll, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * Audit 2026-09-16, Â§10.8: ONE shared `useMutation` for the whole list
 * controlled the "loading" state for all rows at once.
 *
 * â›” `disabled={â€¦ || alerts.isPending}` sits on the toggle of EVERY row, while
 * `alerts` is one mutation for the whole page. Switching the alert recipient for
 * one user blocked the toggles of ALL the others: an admin configuring the
 * recipient list (`D-125` â€” this is DATA, and it is changed precisely as a list) had to
 * wait for each request without understanding why the fields went dim.
 *
 * âš  The request deliberately stays in flight: it is in this very window that you can see whose fields are
 * blocked.
 */
const Users = {
  items: [
    {
      id: 1,
      userName: 'first.user',
      displayName: 'First User',
      provider: 'Windows',
      email: 'first@example.com',
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
    {
      id: 2,
      userName: 'second.user',
      displayName: 'Second User',
      provider: 'Windows',
      email: 'second@example.com',
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
  ],
  nextCursor: null,
  totalCount: 2,
};

let settleAlerts: (() => void) | null = null;

function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function stubFetch(): void {
  settleAlerts = null;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'PUT' && url.includes('/alerts')) {
        return new Promise<Response>((resolve) => {
          settleAlerts = () => resolve(jsonResponse(null));
        });
      }

      if (url.includes('/roles')) return Promise.resolve(jsonResponse([]));
      if (url.includes('/users')) return Promise.resolve(jsonResponse(Users));

      if (url.includes('/me')) {
        return Promise.resolve(
          jsonResponse({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Security.ManageUsers'],
            simulatedForUserId: null,
            userId: 9,
            userName: 'tester',
          }),
        );
      }

      return Promise.resolve(jsonResponse([]));
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?tab=users']}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The alerts toggle in the named user's row. */
function alertsSwitchOf(userName: string): HTMLInputElement {
  return screen.getByLabelText(new RegExp(`security\\.alerts.*${userName}`)) as HTMLInputElement;
}

/**
 * âš  The users tab mounts a lazy `GroupAssignmentsPanel` alongside; its
 * cold `import()` (30â€“130 ms at rest, 300â€“540 ms under load)
 * otherwise ran inside the test timeout. The module is warmed up; this is not a workaround:
 * the panel is still mounted through the page's `lazy()`.
 */
beforeAll(async () => {
  await import('@/features/security/GroupAssignmentsPanel');
});

afterEach(() => {
  vi.unstubAllGlobals();
  settleAlerts = null;
});

describe('SecurityPage: перемикач алертів блокується рядком, а не сторінкою (§10.8)', () => {
  it('запит для одного користувача не блокує перемикач іншого', async () => {
    stubFetch();
    show();

    await screen.findByText('first.user');

    fireEvent.click(alertsSwitchOf('first.user'));

    // Its own toggle really waits for the response.
    await waitFor(() => expect(alertsSwitchOf('first.user').disabled).toBe(true));

    // â›” Mutation proof (RED before the fix): `alerts.isPending` is one value for the
    // whole page, so the second user's toggle also went dim, and the recipient
    // list could only be configured one at a time, with a pause for each.
    expect(alertsSwitchOf('second.user').disabled).toBe(false);

    settleAlerts?.();

    await waitFor(() => expect(alertsSwitchOf('first.user').disabled).toBe(false));
  });
});
