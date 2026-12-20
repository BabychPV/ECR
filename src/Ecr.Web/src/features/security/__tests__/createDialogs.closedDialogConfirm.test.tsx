import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateRoleModal } from '@/features/security/CreateRoleModal';
import { CreateUserModal } from '@/features/security/CreateUserModal';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B145b: the "Create user" / "Create role" dialogs that have already closed do not create a second time.
 *
 * ⛔ The hole (probe on base d618ea1f6, real dialogs): after the server response the owner closes the dialog
 * (`opened = false`), but its own `Modal` stays in the DOM for ~200 ms (closing animation), the form has the same
 * entered values (a new form is mounted only by the next OPENING), and the "Save" button is active. The second
 * click of a double click sent a second `POST /api/v1/users` (`/roles`) with the same body - a duplicate creation.
 *
 * The protection is in the dialogs themselves (their own `Modal`; the root protection `shared/ui/ConfirmModal` does not reach here):
 * the button acts only in an OPEN dialog and not during a request.
 *
 * Mutation proofs (remove `!opened ||` from the "Save" button condition):
 * - `CreateUserModal.tsx` → red "Create user"
 *   (`expected [ 'POST /api/v1/users', …(1) ] to deeply equal [ 'POST /api/v1/users' ]`);
 * - `CreateRoleModal.tsx` → red "Create role"
 *   (`expected [ 'POST /api/v1/roles', …(1) ] to deeply equal [ 'POST /api/v1/roles' ]`).
 */

function UserHost(): JSX.Element {
  const [opened, setOpened] = useState(true);

  return (
    <CreateUserModal opened={opened} onClose={() => setOpened(false)} roles={[]} rolesError={null} onRetry={() => undefined} />
  );
}

function RoleHost(): JSX.Element {
  const [opened, setOpened] = useState(true);

  return (
    <CreateRoleModal
      opened={opened}
      onClose={() => setOpened(false)}
      permissions={[]}
      permissionCatalogError={null}
      onRetry={() => undefined}
    />
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: діалог створення, що закрився (ще в DOM), не створює вдруге', () => {
  it('Create user: один POST /users; клік по «Save» закритого діалогу нічого не шле', async () => {
    const server = holdWrites({ write: () => ({ body: { userId: 7 } }) });
    renderKeepMounted(<UserHost />);

    fireEvent.change(screen.getByLabelText('⟦security.login⟧'), { target: { value: 'ivanenko' } });
    const save = screen.getByRole('button', { name: '⟦common.save⟧' });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(['POST /api/v1/users']);
    });

        // The server created it, the list was re-read, the dialog closed, the busy state cleared.
    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(save).toHaveProperty('disabled', false);
    });

        // Click on the button of the dialog that closed: it is still in the DOM and not disabled.
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['POST /api/v1/users']);
  });

  it('Create role: один POST /roles; клік по «Save» закритого діалогу нічого не шле', async () => {
    const server = holdWrites({
      read: (url) =>
        url.endsWith('/api/v1/languages') ? [{ code: 'en', nameNative: 'English', isDefault: true, isActive: true }] : {},
      write: () => ({ body: { roleId: 9 } }),
    });
    renderKeepMounted(<RoleHost />);

    fireEvent.change(screen.getByLabelText('⟦security.roleCode⟧'), { target: { value: 'NightShift' } });
        // Role name is a localized field (one per language from the language registry).
    fireEvent.change(await screen.findByLabelText('⟦security.roleName⟧ · English'), { target: { value: 'Night shift' } });

    const save = screen.getByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(['POST /api/v1/roles']);
    });

    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(save).toHaveProperty('disabled', false);
    });

    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['POST /api/v1/roles']);
  });
});
