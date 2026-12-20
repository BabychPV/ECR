import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, within } from '@testing-library/react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { UserView } from '@/api/types';
import { UserAdminActions } from '@/features/security/UserAdminActions';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149, group "reset after success → button disabled": "Reset password" and "Correct SID" on a user
 * row that have closed (still in the DOM) or are still waiting for the list refetch do not send the request a second time.
 *
 * Probe (real component, `keepMountedModalsTheme`, the write is held by the test, the refetch of `['users']` is a gate):
 * - Reset password — window 1: `loading={reset.isPending}` (disabled; the browser also does not do implicit form submission
 *   with a disabled button); window 2: `closeReset()` stands BEFORE `await refresh()` — the dialog is already closed, the password
 *   field is empty; window 3: `password.length === 0` → `disabled`, and the `onSubmit` handler sends nothing either.
 *   CLOSED, one `POST /users/42/reset-password`.
 * - Correct SID — window 1: the `usePendingLoading` spinner is still off, held back by `!fixSid.isPending` in the handler;
 *   windows 2–3: `closeSid()` before the wait, SID is empty → `disabled`. CLOSED, one `PUT /users/42/windows-sid`.
 */

function UsersList(): null {
  useQuery({ queryKey: ['users'], queryFn: () => apiFetch<unknown>('/api/v1/users') });
  return null;
}

function user(overrides: Partial<UserView>): UserView {
  return {
    id: 42,
    userName: 'jdoe',
    displayName: 'Jane Doe',
    provider: 'Local',
    email: null,
    isActive: true,
    isBootstrapAdmin: false,
    isLockedOut: false,
    mustChangePassword: false,
    receivesAlerts: false,
    lastSignInAt: null,
    ...overrides,
  };
}

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return {
      userId: 7,
      userName: 'admin',
      language: 'en',
      permissions: ['Security.ManageUsers'],
      isSimulation: false,
      denies: [],
      grants: {},
      mustChangePassword: false,
      simulatedForUserId: null,
    };
  }

  return [];
}

const isOpen = (): boolean => screen.queryByRole('dialog') !== null;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: UserAdminActions — один запит на відкриття діалогу', () => {
  it('Reset password: один POST …/reset-password у всіх трьох вікнах', async () => {
    const server = holdWrites({ read, write: () => ({ status: 204 }) });
    const gate = gateReads();
    renderKeepMounted(
      <>
        <UsersList />
        <UserAdminActions user={user({})} />
      </>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /security\.resetPasswordNamed/ }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('⟦security.newPassword⟧'), { target: { value: 'Probe-only-1' } });
    const submit = within(dialog).getByRole('button', { name: '⟦security.resetPassword⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => submit,
      isOpen,
      expected: ['POST /api/v1/users/42/reset-password'],
      awaitedRead: '/api/v1/users',
      openWhileAwaiting: false,
    });
  });

  it('Correct SID: один PUT …/windows-sid у всіх трьох вікнах', async () => {
    const server = holdWrites({ read, write: () => ({ status: 204 }) });
    const gate = gateReads();
    renderKeepMounted(
      <>
        <UsersList />
        <UserAdminActions user={user({ provider: 'Windows' })} />
      </>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /security\.correctSidNamed/ }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('⟦security.sidLabel⟧'), { target: { value: 'S-1-5-21-1-2-3-1001' } });
    const submit = within(dialog).getByRole('button', { name: '⟦security.correctSid⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => submit,
      isOpen,
      expected: ['PUT /api/v1/users/42/windows-sid'],
      awaitedRead: '/api/v1/users',
      openWhileAwaiting: false,
    });
    expect(server.bodies).toEqual([{ sid: 'S-1-5-21-1-2-3-1001' }]);
  });
});
