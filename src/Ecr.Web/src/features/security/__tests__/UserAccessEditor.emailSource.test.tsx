import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * ✎ integ-ad-email (16.12): the user card says where the email comes from: from AD (synchronised) or entered manually
 * (a plain hint). Otherwise an admin who corrected an address from AD would not know that from now on AD no longer touches it.
 */

const base: UserView = {
  id: 11,
  userName: 'olena',
  displayName: 'Olena',
  email: 'olena@corp.example',
  provider: 'Windows',
  isActive: true,
  isBootstrapAdmin: false,
  isLockedOut: false,
  mustChangePassword: false,
  receivesAlerts: false,
  lastSignInAt: null,
};

function show(user: UserView): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <UserAccessEditor user={user} roles={[]} onClose={() => {}} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor — email source', () => {
  it('says the address came from Active Directory', () => {
    show({ ...base, emailFromDirectory: true });

    expect(screen.getByText('⟦security.emailFromDirectory⟧')).toBeTruthy();
    expect(screen.queryByText('⟦security.emailHint⟧')).toBeNull();
  });

  it.each([false, null])('keeps the usual hint for a manual address (%s)', (emailFromDirectory) => {
    show({ ...base, emailFromDirectory });

    expect(screen.getByText('⟦security.emailHint⟧')).toBeTruthy();
    expect(screen.queryByText('⟦security.emailFromDirectory⟧')).toBeNull();
  });
});
