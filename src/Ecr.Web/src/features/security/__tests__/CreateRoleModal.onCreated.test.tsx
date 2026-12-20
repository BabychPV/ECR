import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateRoleModal } from '@/features/security/CreateRoleModal';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * fx-admin-polish AC-5 (LOW): after creation the role is SELECTED — the dialog reports the code to the page (`onCreated`), and the page sets
 * `?role=`. Without this the created role got lost among others, and the list stayed on the first one.
 *
 * ⛔ Mutation: remove `onCreated?.(roleCode.trim())` from `onSuccess` — red; pass the code without `trim()` — red.
 * Also: the badge of a dangerous right is "Dangerous", not "1 dangerous permission(s)" in caps (B-?/LOW).
 */
const permissions = [{ code: 'Security.ManageRoles', group: 'Security', isDangerous: true }];

function Host({ onCreated }: { onCreated: (code: string) => void }): JSX.Element {
  const [opened, setOpened] = useState(true);

  return (
    <CreateRoleModal
      opened={opened}
      onClose={() => setOpened(false)}
      permissions={permissions}
      permissionCatalogError={null}
      onRetry={() => undefined}
      onCreated={onCreated}
    />
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CreateRoleModal: нова роль обирається після створення', () => {
  it('onCreated отримує код без пробілів по краях; небезпечне право позначене словом', async () => {
    const created = vi.fn();
    const server = holdWrites({
      read: (url) =>
        url.endsWith('/api/v1/languages') ? [{ code: 'en', nameNative: 'English', isDefault: true, isActive: true }] : {},
      write: () => ({ body: { roleId: 9 } }),
    });
    renderKeepMounted(<Host onCreated={created} />);

    // Only "Dangerous" (see `security.dangerousMark`): the "{count} dangerous permission(s)" counter would be superfluous here.
    expect(await screen.findByText('⟦security.dangerousMark⟧')).toBeTruthy();
    expect(screen.queryByText(/security\.dangerous⟧/)).toBeNull();

    fireEvent.change(screen.getByLabelText('⟦security.roleCode⟧'), { target: { value: '  NightShift ' } });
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
      expect(created).toHaveBeenCalledWith('NightShift');
    });
  });
});
