import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B145b: an "Access" dialog that has already closed does not send a request for user `0`.
 *
 * ⚠ The probe (a real dialog, the owner always keeps it in the tree — like `SecurityPage`): CLOSED, no fix.
 * After closing `user = null`, and the request path is read at the moment of the click (`user?.id ?? 0`) — i.e. an unguarded button
 * would send `PUT /users/0/roles` and `PUT /users/0/email`. It does not, because "Save" is disabled: the assigned roles request without
 * a user is not executed (`assigned.isPending`), and before that the button is held by `loading` (the re-read in `onSettled`).
 *
 * The test holds exactly this dependency. Mutation proof: remove `assigned.isPending ||` from the `disabled` of the "Save" button →
 * red (`expected <button …> to have property "disabled" with value true`): the button of the closed dialog is active, and its
 * click reads `user?.id ?? 0`, i.e. aims at `PUT /api/v1/users/0/roles`.
 */

const User = {
  id: 7,
  userName: 'ivanov',
  displayName: 'Ivanov',
  email: null,
  provider: 'Local',
  isActive: true,
  isBootstrapAdmin: false,
  isLockedOut: false,
  mustChangePassword: false,
  receivesAlerts: false,
  lastSignInAt: null,
} as unknown as UserView;

const Roles = [
  { id: 1, code: 'DataEntry', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: ['Document.View'] },
] as unknown as RoleView[];

const Original = ['PUT /api/v1/users/7/roles', 'PUT /api/v1/users/7/email'];

function Host(): JSX.Element {
  const [user, setUser] = useState<UserView | null>(User);

  return <UserAccessEditor user={user} roles={Roles} onClose={() => setUser(null)} />;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: Access, що закрився (ще в DOM), не шле запит на користувача 0', () => {
  it('рівно два запити на відкритого користувача; «Save» закритого діалогу вимкнена й нічого не шле', async () => {
    const server = holdWrites({
      read: (url) => (url.endsWith('/role-assignments') ? [] : url.endsWith('/roles') ? ['DataEntry'] : []),
      write: (_method, url) => (url.endsWith('/roles') ? { body: { roles: 1 } } : { status: 204 }),
    });
    renderKeepMounted(<Host />);

    const save = screen.getByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(Original.slice(0, 1));
    });
    server.release();
    await waitFor(() => {
      expect(server.sent).toEqual(Original);
    });
    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(save.getAttribute('data-loading')).toBeNull();
    });

    // The button of a closed dialog is still in the DOM — and disabled: there is no user anymore.
    expect(save.isConnected).toBe(true);
    expect(save).toHaveProperty('disabled', true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(Original);
  });
});
