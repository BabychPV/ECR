import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { AppLayout } from '@/app/AppLayout';

/**
 * "My tasks" in the header — FOR ALL ROLES (directive №15, backend, §BE-08).
 *
 * ⛔ The profile below has NO right at all — not even `System.ViewHealth`, under which
 * the whole `#/admin/jobs` screen (`routes.ts`) is closed. Exactly such a user is
 * the subject of `UX-09`: they start an export, close the tab and still have no way to
 * learn whether the file is ready (`W-09`). The button must be visible to them.
 *
 * ⛔ Mutation proof of the "all roles" requirement: wrap `<MyTasksLauncher/>` in
 * `AppLayout.tsx` with the condition `can(me, 'System.ViewHealth')` (or any other
 * right) — and this test turns red, because the profile has no rights. The mirror is deliberate:
 * a right check here would be a regression, not a hardening.
 *
 * ⚠ The test lives in `features/jobs/__tests__`, not next to the rest of the `AppLayout`
 * tests: it checks a requirement of THIS feature, and should live together with it.
 */
const MeWithoutPermissions = {
  userId: 7,
  userName: 'operator',
  language: 'en',
  permissions: [] as string[],
  isSimulation: false,
  mustChangePassword: false,
};

function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** How many times the header went for the user's OWN tasks. */
const jobRequests: string[] = [];

beforeEach(() => {
  jobRequests.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) return Promise.resolve(jsonResponse(MeWithoutPermissions));

      if (url.includes('/ui-strings/')) {
        return Promise.resolve(jsonResponse({ languageCode: 'en', revision: 1, strings: {} }));
      }

      if (url.includes('/api/v1/jobs')) {
        jobRequests.push(url);

        return Promise.resolve(jsonResponse([]));
      }

      return Promise.resolve(jsonResponse(null));
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderShell(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createMemoryRouter(
    [
      {
        path: '/',
        element: <AppLayout />,
        children: [{ index: true, element: <div data-testid="page-content">page</div> }],
      },
    ],
    { initialEntries: ['/'] },
  );

  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('шапка застосунку: «My tasks»', () => {
  it('кнопка видима користувачеві БЕЗ жодного права', async () => {
    renderShell();

    expect(await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' })).toBeTruthy();
  });

  it('шапка питає лише ВЛАСНІ задачі (mine=true), і шухляда закрита (L2)', async () => {
    renderShell();

    await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' });

    /*
     * ⛔ Without `mine=true` the server would answer `403` to a user without
     * `System.ViewHealth` — i.e. the header would show a failure state on every
     * page. The mutation "remove mine" turns both assertions red.
     */
    expect(jobRequests.length).toBeGreaterThan(0);
    expect(jobRequests.every((url) => url.includes('mine=true'))).toBe(true);

    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
