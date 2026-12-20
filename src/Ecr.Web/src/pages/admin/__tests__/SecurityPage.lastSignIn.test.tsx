import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { formatDateTime } from '@/shared/format';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * The "Last sign-in" column in the users list (`BE-12`).
 *
 * â›” The server returns `lastSignInAt: string | null` â€” `null` when the account
 * has NEVER signed in yet. Before this change the column did not exist at all:
 * `lastSignInAt` in the response was silently ignored.
 *
 * âš  `null` is shown as the word "never", NOT a dash/emptiness: "never
 * signed in" is an answer, not an absence of data (`shared/ui/Timestamp`
 * defaults to a dash precisely for "not loaded yet", and here it is deliberately
 * overridden via `fallback={t('sources.never')}` â€” the same key that already
 * carries this value for `CollectionScheduleTab`).
 *
 * âš  The column header goes through `t('security.lastSignIn')`. The seed
 * (`09-seed.sql`) is added by the integrator, not by this branch, and the key is not there yet:
 * the test deliberately does NOT add `security.lastSignIn` to `SeededStrings` â€” this
 * makes `t()` unresolved, and the component shows the marked key
 * (`âŸ¦security.lastSignInâŸ§`), exactly as `EndpointCoverageTests` sees it
 * before the row appears in the seed.
 */

const SeededStrings: Record<string, string> = {
  'security.login': 'Login',
  'security.name': 'Name',
  'security.kind': 'Kind',
  'security.userState': 'State',
  'security.access': 'Access',
  'security.alerts': 'Alerts',
  'security.mustChangePassword': 'Must change password',
  'security.lockedOut': 'Locked out',
  'security.bootstrap': 'Bootstrap',
  'security.noUsers': 'No users',
  'security.noUsersHint': 'No users hint',
  'security.alertsNeedEmail': 'Needs an email address',
  'sources.never': 'never',
};

const SignedInAt = '2026-03-14T09:30:00Z';

const UsersResponse = {
  items: [
    {
      id: 1,
      userName: 'signed.in',
      displayName: 'Signed In',
      provider: 'Windows',
      email: null,
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
      lastSignInAt: SignedInAt,
    },
    {
      id: 2,
      userName: 'never.signed.in',
      displayName: 'Never Signed In',
      provider: 'Windows',
      email: null,
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
      lastSignInAt: null,
    },
  ],
  nextCursor: null,
  totalCount: 2,
};

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return new Response(
          JSON.stringify({ languageCode: 'en', revision: 1, strings: SeededStrings }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/users')) {
        return new Response(JSON.stringify(UsersResponse), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/me')) {
        return new Response(
          JSON.stringify({
            userId: 0,
            userName: 'test',
            language: 'en',
            permissions: [],
            isSimulation: false,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

beforeEach(() => {
  stubFetch();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderUsersTab() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?tab=users']}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('SecurityPage: колонка «Останній вхід» (BE-12)', () => {
  it('показує час входу через <time>, а для null — «never», не тире й не порожнечу', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderUsersTab();

    const signedInRow = (await screen.findByText('signed.in')).closest('tr');
    const neverRow = (await screen.findByText('never.signed.in')).closest('tr');
    expect(signedInRow).not.toBeNull();
    expect(neverRow).not.toBeNull();

    // â›” Mutation proof 1: the value is shown via <time dateTime="â€¦">, not as a
    // raw string and not as an empty cell. If the component printed emptiness
    // instead of the value, this node would not be found.
    const timeNode = (signedInRow as HTMLElement).querySelector(
      `time[datetime="${SignedInAt}"]`,
    );
    expect(timeNode, '<time> зі значенням входу не знайдено').not.toBeNull();
    expect(timeNode?.textContent).toBe(formatDateTime(SignedInAt));
    expect(timeNode?.textContent).not.toBe(SignedInAt);

    // â›” Mutation proof 2: `null` is shown as the word "never", NOT a dash (`â€”`)
    // and NOT an empty cell. If `null` were drawn as an empty string or
    // the `Timestamp` dash default, both following assertions would fail.
    expect(within(neverRow as HTMLElement).getByText('never')).not.toBeNull();
    expect(within(neverRow as HTMLElement).queryByText('—')).toBeNull();
  });

  it('заголовок ⟦security.lastSignIn⟧ стоїть рівно над колонкою значень (ключ без сіду)', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderUsersTab();

    const neverCell = await screen.findByText('never');
    const headerRow = neverCell.closest('table')?.querySelector('thead tr');
    const bodyRow = neverCell.closest('tr');

    expect(headerRow).not.toBeNull();
    expect(bodyRow).not.toBeNull();

    const headerCells = within(headerRow as HTMLElement).getAllByRole('columnheader');
    const bodyCells = within(bodyRow as HTMLElement).getAllByRole('cell');

    const columnIndex = bodyCells.findIndex((cell) => cell.contains(neverCell));
    expect(columnIndex).toBeGreaterThan(-1);
    // âš  The key `security.lastSignIn` is deliberately ABSENT from this file's
    // `SeededStrings`: the seed is added by the integrator. Until then `t()` sees an unresolved key and
    // returns it marked â€” the same way the real catalog would see it before
    // the row appears in 09-seed.sql.
    expect(headerCells[columnIndex]?.textContent).toBe('⟦security.lastSignIn⟧');
  });
});
