import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RoleView, UserView } from '@/api/types';
import { UserAccessEditor } from '@/features/security/UserAccessEditor';
import { testTheme } from '@/test/render';

/**
 * Roles of an existing user (`Q-254`).
 *
 * ⛔ `assigned.error` was rendered NOWHERE: a failed roles request and a user
 * who truly has no role drew ONE and the same yellow alert
 * "no roles" - the same class of defect as `A7-04` (an empty health
 * dashboard looked like a healthy system).
 *
 * ✎ Here `MultiSelect` was replaced with a stub `() => null` because of "Mantine hanging
 * under jsdom". The cause of the hang was found and eliminated (recursion
 * jsdom ↔ nwsapi on state pseudo-classes - comment in `src/test/setup.ts`),
 * so the stub was removed: the real component is rendered.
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
  { id: 1, code: 'DataEntry', isActive: true, isBuiltIn: false, dangerousPermissions: [], permissions: [] },
];

function respond(body: unknown, status = 200): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
      ),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <UserAccessEditor user={user} roles={roles} onClose={() => {}} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Ролі наявного користувача', () => {
  it('Q-254: невдалий запит ролей показує помилку, а НЕ «ролей немає»', async () => {
    respond(
      {
        title: 'Недоступно',
        status: 503,
        errorCode: 'ECR-SYS-0503',
        correlationId: 'cid-roles-1',
      },
      503,
    );
    show();

        // ⛔ Main assertion: before the fix an empty alert
        // "no roles" was drawn here (the same color as for a genuinely empty list),
        // while the error went NOWHERE.
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('ECR-SYS-0503');

        // The text "no roles" is about a DIFFERENT state (a genuine absence), and in
        // the error state it must not be shown.
    expect(screen.queryByText('⟦security.noRolesWarning⟧')).toBeNull();
  });

  it('дійсно порожній перелік ролей пояснюється, а не мовчить, і НЕ виглядає як помилка', async () => {
    respond([]);
    show();

        // The AsyncBoundary empty state - a heading/explanation, WITHOUT role="alert".
    expect(await screen.findByText('⟦security.noRolesTitle⟧')).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('успішний запит із реальними ролями НЕ показує ні помилку, ні «ролей немає»', async () => {
    respond(['DataEntry']);
    show();

        // ⛔ Neither an error nor "no roles" - the form (stubbed `MultiSelect`,
        // see the comment above) received its data. `waitFor` (not an immediate
        // check) - the request is asynchronous, and the assertion must wait for its
        // completion.
    await waitFor(() => {
      expect(screen.queryByRole('alert')).toBeNull();
      expect(screen.queryByText('⟦security.noRolesWarning⟧')).toBeNull();
      expect(screen.queryByText('⟦security.noRolesTitle⟧')).toBeNull();
    });
  });
});
