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
 * `U-11`: the `/admin/security` matrix labeled 41 columns with the raw permission code.
 *
 * âš  The test holds BOTH sides of the decision, and that is its whole point:
 * 1) the label is human, from the catalog (otherwise it is a server code on screen again);
 * 2) the code STAYS on screen (otherwise a security administrator who reads codes in
 *    the log and in `Requires permission {permission}` failures loses the link
 *    between the column and what is written in the log).
 * Checking only the first point would pass even if the code vanished completely.
 */

const SeededStrings: Record<string, string> = {
  'security.role': 'Role',
  'security.roles': 'Roles',
  'security.users': 'Users',
  'security.grants': 'Grants',
  'security.title': 'Security',
  'security.noRoles': 'No roles',
  'security.noRolesHint': 'No roles hint',
  'security.builtIn': 'built-in',
  'security.inactive': 'inactive',
  'security.dangerous': '{count} dangerous permission(s)',
  'security.noPermissions': 'no permissions',

  // âš  A string exists for only TWO codes of three â€” the third is deliberately left without a name.
  'permission.Calculation.EditConstant': 'Edit methodology constants',
  'permission.Document.View': 'View documents',
};

const RolesResponse = [
  {
    id: 1,
    code: 'DataEntry',
    isActive: true,
    isBuiltIn: false,
    dangerousPermissions: [],
    permissions: ['Document.View'],
  },
];

const PermissionsResponse = [
  { code: 'Calculation.EditConstant', group: 'Calculation', isDangerous: false },
  { code: 'Document.View', group: 'Document', isDangerous: false },
  // â›” A permission that is not yet in `09-seed.sql`: exactly the case for which
  // `permissionLabel` does not use a bare `t()`.
  { code: 'Future.NotSeededYet', group: 'Future', isDangerous: false },
];

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

beforeEach(() => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }
      if (url.includes('/permissions')) return json(PermissionsResponse);
      if (url.includes('/roles')) return json(RolesResponse);
      if (url.includes('/me')) {
        return json({
          userId: 0,
          userName: 'test',
          language: 'en',
          permissions: [],
          isSimulation: false,
        });
      }

      return json([]);
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function renderRoles(): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?tab=roles&view=compare']}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The column header that holds exactly this permission code. */
async function headerOf(code: string): Promise<HTMLElement> {
  const cell = (await screen.findByText(code)).closest('th');

  expect(cell).not.toBeNull();

  return cell as HTMLElement;
}

describe('SecurityPage: матриця прав підписана назвами, а не кодами (U-11)', () => {
  it('колонка названа рядком каталогу, і код лишається другим рядком', async () => {
    await renderRoles();

    const header = await headerOf('Calculation.EditConstant');

    // â›” This is what breaks when `<Text>{permission.code}</Text>` is restored.
    expect(within(header).getByText('Edit methodology constants')).not.toBeNull();

    // âš  And this breaks if the code is "hidden completely": the label's second line.
    expect(
      header.querySelector('[data-two-line-secondary=""]')?.textContent,
    ).toBe('Calculation.EditConstant');

    // The full code is also available as a hint â€” there are 41 columns, and they are narrow.
    expect(header.querySelector('[data-two-line=""]')?.getAttribute('title')).toBe(
      'Calculation.EditConstant',
    );
  });

  it('право без рядка в каталозі показує СЕБЕ, а не позначений ключ', async () => {
    await renderRoles();

    const header = await headerOf('Future.NotSeededYet');

    expect(header.textContent).not.toContain('⟦');
    expect(header.textContent).not.toContain('permission.Future');

    // âš  The top line is the code itself: there will be no bottom one, because it is the same.
    expect(header.querySelector('[data-two-line-primary=""]')?.textContent).toBe(
      'Future.NotSeededYet',
    );
  });

  it('жоден заголовок матриці не лишився голим кодом', async () => {
    await renderRoles();

    const named = await headerOf('Document.View');

    expect(within(named).getByText('View documents')).not.toBeNull();
  });
});
