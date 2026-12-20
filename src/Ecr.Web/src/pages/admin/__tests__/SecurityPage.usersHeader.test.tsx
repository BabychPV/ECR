import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * Users table (`Q-286`): the "State" header stood above a column that
 * actually draws an "Access" button, while the real state indicators (one-time
 * password/lock/bootstrap) sat in the last column with NO
 * header at all. Both catalog keys (`security.userState`, `security.access`)
 * already existed — they were just applied to the wrong columns.
 *
 * The test renders the real page (the `users` tab via the URL — the same way
 * the component itself picks it, `useUrlState`) with a REAL string catalog
 * (mocked `fetch`, the same values the server takes from `09-seed.sql`) and
 * one user with all three state badges enabled — so as to
 * check not only the header text but also that the content UNDER it matches.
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
};

const UsersResponse = {
  items: [
    {
      id: 1,
      userName: 'jdoe',
      displayName: 'Jane Doe',
      provider: 'Windows',
      email: null,
      isActive: true,
      isBootstrapAdmin: true,
      isLockedOut: true,
      mustChangePassword: true,
      receivesAlerts: false,
    },
  ],
  nextCursor: null,
  totalCount: 1,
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
        // ⛔ `useSession`/`can()` reads `.permissions` without a guard against
        // `undefined` — the response must be an OBJECT of the expected shape, not an
        // empty array stub (otherwise the render fails before it
        // reaches the table this test checks).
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
      // roles/permissions — independent requests of the same page (`SecurityPage`
      // mounts them unconditionally), an empty list is perfectly fine: this card does not
      // touch them.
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

describe('SecurityPage: заголовки таблиці користувачів (Q-286)', () => {
  it('заголовок "Access" стоїть над колонкою з кнопкою «Access», не над бейджами стану', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderUsersTab();

    const accessButton = await screen.findByRole('button', { name: /^Access · / });
    const headerRow = accessButton.closest('table')?.querySelector('thead tr');
    const bodyRow = accessButton.closest('tr');

    expect(headerRow).not.toBeNull();
    expect(bodyRow).not.toBeNull();

    const headerCells = within(headerRow as HTMLElement).getAllByRole('columnheader');
    const bodyCells = within(bodyRow as HTMLElement).getAllByRole('cell');

    // ⛔ Mutation proof: the column index of the «Access» button in the BODY must
    // match the index of the «Access» header in the HEAD. If the keys are mixed up
    // again (return `security.userState` above this column), this
    // line fails first.
    const accessColumnIndex = bodyCells.findIndex((cell) => cell.contains(accessButton));
    expect(accessColumnIndex).toBeGreaterThan(-1);
    expect(headerCells[accessColumnIndex]?.textContent).toBe('Access');
  });

  it('заголовок "State" стоїть над колонкою з бейджами стану (разовий пароль/блокування/bootstrap)', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderUsersTab();

    const mustChangeBadge = await screen.findByText('Must change password');
    const headerRow = mustChangeBadge.closest('table')?.querySelector('thead tr');
    const bodyRow = mustChangeBadge.closest('tr');

    expect(headerRow).not.toBeNull();
    expect(bodyRow).not.toBeNull();

    const headerCells = within(headerRow as HTMLElement).getAllByRole('columnheader');
    const bodyCells = within(bodyRow as HTMLElement).getAllByRole('cell');

    const stateColumnIndex = bodyCells.findIndex((cell) => cell.contains(mustChangeBadge));
    expect(stateColumnIndex).toBeGreaterThan(-1);

    // ⛔ This column used to have `<Table.Th />` — with no text at all. The test
    // fails both on an empty header and on a «State» that would reappear above the
    // «Access» button instead of this column.
    expect(headerCells[stateColumnIndex]?.textContent).toBe('State');
  });
});
