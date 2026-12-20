import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * Audit 2026-09-16, §10.8: two-stage saving (roles → email) did not report
 * a PARTIAL failure and did not invalidate the cache.
 *
 * ⛔ `mutationFn` performs TWO independent writes in sequence: `PUT …/roles`,
 * then `PUT …/email`. When the first passed and the second failed, `onSuccess` is not
 * run at all, so (a) the cache `['users']`/`['user-roles', id]` stays
 * with the OLD roles although the server has already changed them, and (b) the admin sees only the text of the
 * email error and does not know the roles have already been applied. The worst consequence is a
 * retry: the admin "fixes" what is already saved, looking at a
 * stale list.
 *
 * ✎ Here `MultiSelect` used to be replaced by a light stub, supposedly because
 * the real one "hangs under jsdom". The cause of the hang was found and removed:
 * mutual recursion jsdom ↔ nwsapi on stateful pseudo-classes (comment in
 * `src/test/setup.ts`). The stub was removed; the role list is read from the
 * component itself, as "pills" above the field.
 */

/** Selected roles the way `MultiSelect` shows them: as "pills" above the field. */
function selectedRoles(): string[] {
  return Array.from(document.querySelectorAll('.mantine-Pill-label')).map(
    (pill) => pill.textContent ?? '',
  );
}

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
  {
    id: 1,
    code: 'DataEntry',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: ['Document.View'],
  },
];

/** Messages the application showed (of any colour). */
const shown: string[] = [];

vi.mock('@mantine/notifications', () => ({
  notifications: {
    show: (options: { message?: string }) => {
      shown.push(String(options.message ?? ''));
    },
  },
}));

/** Text of the second-stage failure, the one the server names. */
const EmailFailure = 'Адреса вже належить іншому обліковому запису.';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/**
 * ⚠ `localized` is whether the server marked `detail` with a catalogue key (`messageKey`).
 * Only then can the detail be shown to the person (`problemText`, `X-08`).
 */
function mockServer({ localized = true }: { localized?: boolean } = {}): void {
  shown.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'PUT' && url.includes('/email')) {
        return jsonResponse(
          {
            title: 'Email already in use',
            status: 409,
            detail: EmailFailure,
            errorCode: 'ECR-USR-0409',
            correlationId: 'corr-1',
            ...(localized ? { messageKey: 'err.ECR-USR-0409' } : {}),
          },
          409,
        );
      }

      if (init?.method === 'PUT' && url.includes('/roles')) {
        return jsonResponse({ roles: 1 });
      }

      // `GET …/roles`: roles already assigned to the user.
      return jsonResponse(['DataEntry']);
    }),
  );
}

interface Harness {
  closed: () => number;
  invalidated: unknown[][];
}

function show(): Harness {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const invalidated: unknown[][] = [];
  const original = client.invalidateQueries.bind(client);
  client.invalidateQueries = ((filters?: { queryKey?: unknown[] }) => {
    if (filters?.queryKey !== undefined) invalidated.push(filters.queryKey);

    return original(filters as Parameters<typeof original>[0]);
  }) as typeof client.invalidateQueries;

  let closes = 0;

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <UserAccessEditor
          user={user}
          roles={roles}
          onClose={() => {
            closes += 1;
          }}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return { closed: () => closes, invalidated };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UserAccessEditor: часткова відмова двоетапного збереження названа (§10.8)', () => {
  it('ролі збережено, пошта — ні: кеш перечитується, попри відмову', async () => {
    mockServer();
    const { invalidated } = show();

    await waitFor(() => expect(selectedRoles()).toEqual(['Data entry']));

    fireEvent.change(screen.getByLabelText(/security\.email/), {
      target: { value: 'ivanov@example.com' },
    });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(shown.length).toBeGreaterThan(0));

    // ⛔ Mutation proof (RED before the fix): invalidation lived only in `onSuccess`,
    // so on failure of the SECOND write the cache stayed with the old roles although the
    // server had already applied the new ones.
    expect(invalidated).toContainEqual(['user-roles', 7]);
    expect(invalidated).toContainEqual(['users']);
  });

  it('повідомлення каже і що збережено, і що ні', async () => {
    mockServer();
    show();

    await waitFor(() => expect(selectedRoles()).toEqual(['Data entry']));

    fireEvent.change(screen.getByLabelText(/security\.email/), {
      target: { value: 'ivanov@example.com' },
    });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(shown.length).toBeGreaterThan(0));

    // ⛔ Before the fix ONLY the email failure text was shown: the admin did not know the roles
    // had already been changed, and a retry "fixed" what was already saved.
    const message = shown.join(' | ');
    expect(message).toContain(EmailFailure);
    expect(message).toContain('security.accessSaved');
  });

  it('X-08: подробиця БЕЗ messageKey (сире речення сервера) не показується — лише назва', async () => {
    mockServer({ localized: false });
    show();

    await waitFor(() => expect(selectedRoles()).toEqual(['Data entry']));

    fireEvent.change(screen.getByLabelText(/security\.email/), {
      target: { value: 'ivanov@example.com' },
    });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(shown.length).toBeGreaterThan(0));

    // ⛔ The mutation "return `error.message`" (the old `messageOf`) gives exactly the
    // raw Ukrainian sentence here.
    const message = shown.join(' | ');
    expect(message).not.toContain(EmailFailure);
    expect(message).toContain('Email already in use');
    expect(message).toContain('security.accessSaved');
  });

  it('діалог не закривається, поки другий етап не пройшов', async () => {
    mockServer();
    const { closed } = show();

    await waitFor(() => expect(selectedRoles()).toEqual(['Data entry']));

    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
    await waitFor(() => expect(shown.length).toBeGreaterThan(0));

    // ⚠ Closing the dialog would hide what remained unsaved.
    expect(closed()).toBe(0);
  });
});
