import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { RegistriesPage } from '../RegistriesPage';
import { testTheme } from '@/test/render';

/**
 * `U-08` â€” the empty-state rule: **exactly ONE empty state is visible on screen at a time
 * â€” the one that explains the nearest obstacle**.
 *
 * â›” On a clean database the page showed TWO empty states one under the other:
 * "No registries yet" (the registry list boundary) and "Pick a registry aboveâ€¦"
 * (the entries table). The second advice is impossible to follow PRECISELY when the first is
 * shown: there is nothing to choose from.
 *
 * â›” Mutation proof â€” remove `hasRegistries &&` before `<DataTable>` in
 * `RegistriesPage.tsx`: the first case turns RED (two level-4 headings
 * instead of one). The second case guards the opposite side â€” that the fix did not
 * swallow the table along with its state where registries EXIST: replacing the condition with
 * `false` turns exactly that one red.
 */

const SeededStrings: Record<string, string> = {
  'registries.title': 'Registries',
  'registries.empty': 'No registries yet',
  'registries.emptyHint':
    'Registries hold the reference lists columns pick from: equipment, substances, units.',
  'registries.pick': 'Pick a registry',
  'registries.pickHint': 'Pick a registry above to see its entries and validity windows.',
  'registries.noEntries': 'This registry has no entries',
  'registries.noEntriesHint':
    'Columns that look this registry up will offer nothing to choose from.',
  'registries.code': 'Code',
  'registries.name': 'Name',
  'registries.parent': 'Parent',
  'registries.validity': 'Valid',
  'registries.search': 'Search',
  'registries.searchPlaceholder': 'Filter by code or name',
  'registries.searchNoMatches': 'No entries match this search.',
  'filters.clear': 'Clear',
};

const me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

const registry = {
  id: 1,
  code: 'UNITS',
  nameL10n: { values: { en: 'Units' } },
  fields: [],
  isTemporal: false,
  isHierarchical: false,
  sourceKind: 'Local',
};

function mockFetch(registries: readonly unknown[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }
      if (url.includes('/api/v1/me')) return json(me);
      if (url.includes('/entries')) return json([]);
      if (url.includes('/api/v1/registries')) return json(registries);

      return json(null);
    }),
  );
}

function show(path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[path]}>
          <RegistriesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * Empty-state headings on screen.
 *
 * âš  Level 4 on purpose: both `EmptyState` and `ForbiddenState` render
 * `<Title order={4}>`, while the page heading is a different level. So this locator
 * counts EXACTLY "placeholder screens", not any text.
 */
function emptyStateHeadings(): string[] {
  return screen.queryAllByRole('heading', { level: 4 }).map((node) => node.textContent ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistriesPage: рівно один порожній стан (U-08)', () => {
  it('довідників немає — видно лише «No registries yet», без «Pick a registry»', async () => {
    mockFetch([]);
    await loadCatalog('en', 'private');

    show('/admin/registries');

    await screen.findByText('No registries yet');

    /*
     * â›” The core of the case. Without `hasRegistries` there are TWO headings here: "No registries
     * yet" and "Pick a registry" â€” and the second advises an action that cannot be performed.
     */
    expect(
      emptyStateHeadings(),
      'на екрані більше одного порожнього стану',
    ).toEqual(['No registries yet']);

    /*
     * âš  Separately and by name: `queryAllByRole` could match by accident if
     * "Pick a registry" ever moved to a different heading level. Here
     * it is checked that this TEXT is not on the screen at all.
     *
     * âš  The `Select` placeholder with the same string is not caught by the locator â€” it is an
     * attribute, not a text node; the hint "Pick a registry aboveâ€¦" is
     * caught, and it must not be there either.
     */
    expect(screen.queryByText('Pick a registry')).toBeNull();
    expect(
      screen.queryByText('Pick a registry above to see its entries and validity windows.'),
    ).toBeNull();
  });

  it('довідники є, але жоден не обрано — перелік довідників, і жодного порожнього стану', async () => {
    mockFetch([registry]);
    await loadCatalog('en', 'private');

    show('/admin/registries');

    /*
     * â›” The reverse side of the rule. âœŽ UI-35: without `?code=` the page is the registry
     * list (`features/registries/list`), not the entries table with
     * the "Pick a registry" advice; with no obstacle there is no empty state either.
     */
    await screen.findByRole('button', { name: 'Units' });

    expect(emptyStateHeadings()).toEqual([]);
    expect(screen.queryByText('No registries yet')).toBeNull();
    expect(screen.queryByText('Pick a registry')).toBeNull();
  });
});
