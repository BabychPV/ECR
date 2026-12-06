import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateRoleModal } from '@/features/security/CreateRoleModal';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * fx-admin-polish AC-5 (LOW): після створення роль ВИБРАНА — діалог повідомляє код сторінці (`onCreated`), а та ставить
 * `?role=`. Без цього створена роль губилася серед інших, а список лишався на першій.
 *
 * ⛔ Мутація: прибрати `onCreated?.(roleCode.trim())` з `onSuccess` — червоний; віддавати код без `trim()` — червоний.
 * Також: бейдж небезпечного права — «Dangerous», а не «1 dangerous permission(s)» капсом (B-?/LOW).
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

    // Лише «Dangerous» (див. `security.dangerousMark`): лічильник «{count} dangerous permission(s)» тут був би зайвим.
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
