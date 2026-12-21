import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * Replacing roles that would leave the system without an administrator (`409 lastAdministrator`, `ReplaceUserRolesHandler`).
 *
 * ⛔ What the file is for: the refusal is read not only by a toast that disappears, but also under the roles field — the field
 * gets `aria-invalid` and an error description (`aria-describedby`), the dialog stays open, and as soon as
 * the roles are changed the mark disappears. Another refusal (500 or another 409) does not make the roles field invalid.
 *
 * Mutation proofs (local only): without `error={rolesError}` in `MultiSelect` — tests 1–2 are red;
 * without `setRolesError(null)` in `onChange` — test 2 is red; without the `messageKey` check — test 4 is red.
 */
configure({ asyncUtilTimeout: 10_000 });

const user: UserView = {
  id: 7,
  userName: 'admin2',
  displayName: 'Адміністратор',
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
  { id: 1, code: 'SecurityAdmin', isActive: true, isBuiltIn: true, dangerousPermissions: [], permissions: ['Security.ManageUsers'] },
  { id: 2, code: 'DataEntry', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: ['Document.View'] },
];

const LastAdmin = {
  type: 'about:blank',
  title: 'Conflict',
  status: 409,
  detail: null,
  errorCode: 'ECR-SEC-0409',
  correlationId: 'cid-last-admin',
  messageKey: 'err.ECR-SEC-0409.lastAdministrator',
  userName: 'admin2',
};

const Crash = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: null,
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-crash',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

/** Another `409` (dangerous role without confirmation) — not about the last administrator. */
const OtherConflict = {
  type: 'about:blank',
  title: 'Conflict',
  status: 409,
  detail: null,
  errorCode: 'ECR-SEC-0409',
  correlationId: 'cid-other',
  messageKey: 'err.ECR-SEC-0409.dangerousRoleNeedsConfirmation',
};

function serve(putAnswer: unknown, putStatus: number): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = init?.method ?? 'GET';
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
        });

      if (path.endsWith('/api/v1/users/7/roles')) {
        return method === 'PUT' ? json(putAnswer, putStatus) : json(['SecurityAdmin']);
      }

      return json([]);
    }),
  );
}

function show(onClose: () => void = () => {}): void {
  render(
    <MantineProvider theme={testTheme}>
      <Notifications />
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <UserAccessEditor user={user} roles={roles} onClose={onClose} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function rolesInput(): Promise<HTMLInputElement> {
  // The field is filled with assigned roles — the form is ready.
  await screen.findByText('Security admin');
  return screen.getByRole('textbox', { name: /security\.roles/ }) as HTMLInputElement;
}

async function save(): Promise<void> {
  const button = screen.getByRole('button', { name: '⟦common.save⟧' }) as HTMLButtonElement;
  await waitFor(() => expect(button.disabled).toBe(false));
  fireEvent.click(button);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor — останній адміністратор', () => {
  it('409 lastAdministrator — помилка під полем ролей, aria-invalid і опис; діалог відкритий', async () => {
    serve(LastAdmin, 409);
    const onClose = vi.fn();
    show(onClose);

    const input = await rolesInput();
    await save();

    await waitFor(() => expect(input.getAttribute('aria-invalid')).toBe('true'));
    const describedBy = input.getAttribute('aria-describedby') ?? '';
    const described = describedBy
      .split(' ')
      .map((id) => document.getElementById(id)?.textContent ?? '')
      .join(' ');
    // The text is the same as in the toast (`problemText`): there is no key in the test catalogue, so it is the name.
    expect(described).toMatch(/Conflict/);
    expect(onClose).not.toHaveBeenCalled();
  });

  it('позначка зникає, щойно ролі змінюють', async () => {
    serve(LastAdmin, 409);
    show();

    const input = await rolesInput();
    await save();
    await waitFor(() => expect(input.getAttribute('aria-invalid')).toBe('true'));

    // Removing a role chip is a change of the role set.
    const remove = document.querySelector('.mantine-Pill-remove, [data-pill-remove], button[aria-hidden][tabindex="-1"]');
    if (remove instanceof HTMLElement) {
      fireEvent.click(remove);
    } else {
      fireEvent.keyDown(input, { key: 'Backspace' });
    }

    await waitFor(() => expect(input.getAttribute('aria-invalid')).not.toBe('true'));
  });

  it('інша відмова (500) поле ролей помилковим не робить', async () => {
    serve(Crash, 500);
    show();

    const input = await rolesInput();
    await save();

    await waitFor(() => expect(document.body.textContent ?? '').toMatch(/ECR-SYS-0500|unexpected/));
    expect(input.getAttribute('aria-invalid')).not.toBe('true');
  });

  it('інший 409 (не останній адміністратор) поле ролей помилковим не робить', async () => {
    serve(OtherConflict, 409);
    show();

    const input = await rolesInput();
    await save();

    await waitFor(() => expect(document.body.textContent ?? '').toMatch(/Conflict|ECR-SEC-0409/));
    expect(input.getAttribute('aria-invalid')).not.toBe('true');
  });
});
