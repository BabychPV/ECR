import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * fx-live-fails-1210 (live 10.12): діалог «Access» користувача (1) питає «Відкинути зміни?» на Esc/✕ із введеним
 * email і закривається одразу без введеного; (2) мультивибір Roles показує НАЗВИ ролей, а не коди.
 */
const user: UserView = {
  id: 7,
  userName: 'ivanov',
  displayName: 'Іванов',
  email: null,
  provider: 'Local',
  isActive: true,
  isBootstrapAdmin: false,
  isLockedOut: false,
  mustChangePassword: false,
  receivesAlerts: false,
  lastSignInAt: null,
};

const roles: RoleView[] = [
  { id: 1, code: 'ReportViewer', nameL10n: { values: { en: 'Report reader' } }, isActive: true, isBuiltIn: true, dangerousPermissions: [], permissions: [] },
  { id: 2, code: 'DataEntry', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: [] },
];

function show(onClose: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(['ReportViewer']), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <UserAccessEditor user={user} roles={roles} onClose={onClose} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor: Discard і назви ролей (fx-live-fails-1210)', () => {
  it('Esc з набраним email питає «Відкинути зміни?»; без введеного закриває одразу', async () => {
    const onClose = vi.fn();
    show(onClose);
    const email = await screen.findByLabelText('⟦security.email⟧');

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
    await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
    onClose.mockClear();

    fireEvent.change(email, { target: { value: 'a@b.kz' } });
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });

    expect(await screen.findByTestId('dialog-discard')).toBeTruthy();
    expect(onClose).not.toHaveBeenCalled();

    fireEvent.click(screen.getByTestId('dialog-discard-confirm'));
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('Roles: чіп і пункти списку — назви ролей, не коди; пошук за назвою', async () => {
    show(() => {});
    const field = await screen.findByLabelText('⟦security.roles⟧');
    await waitFor(() => expect(screen.getByText('Report reader')).toBeTruthy());
    expect(screen.queryByText('ReportViewer')).toBeNull();

    fireEvent.click(field);
    fireEvent.change(field, { target: { value: 'Data' } });
    const options = screen.getAllByRole('option').map((option) => option.textContent);
    expect(options).toEqual(['Data entry']);
    expect(screen.queryByText('DataEntry')).toBeNull();
  });
});
