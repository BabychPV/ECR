import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { RegistriesPage } from '../RegistriesPage';
import { testTheme } from '@/test/render';

/**
 * Moving the registry entries list to the kit table (`KIT.md` Â§6.5,
 * directive No. 15 Â§3).
 *
 * â›” The test was written BEFORE the move and is RED on the unchanged file â€” otherwise it
 * would prove nothing. The raw `<Table>` cannot do two things that are checked
 * here:
 *   1. the header is not a button and carries no `aria-sort` â€” so for someone who
 *      cannot see the screen, the column order does not exist as a concept;
 *   2. in the "filter found nothing" state there is nothing to reset that filter with â€”
 *      the only action that leads out of this state was left to guesswork.
 *
 * â›” The third assertion is NOT about new behavior but about preserved behavior: "the registry
 * is empty" and "the filter found nothing" are two different screens, and they were
 * different BEFORE the move (`AsyncBoundary` versus its own `<Text>`). This is what
 * is easiest to lose in a move: `DataTable` sees an empty array in both
 * cases and only the caller (`filtered`) can tell them apart. So both
 * cases are checked separately, and each names what must NOT be on the
 * screen.
 *
 * âš  The profile deliberately does NOT have the `Registry.EditData` permission: without it the rows
 * have no action buttons, and "Code" appears on screen exactly once â€” the column header. Otherwise
 * the header button locator would compete with the row buttons.
 */

const SeededStrings: Record<string, string> = {
  'registries.title': 'Registries',
  'registries.pick': 'Pick a registry',
  'registries.pickHint': 'Pick a registry above to see its entries and validity windows.',
  'registries.code': 'Code',
  'registries.name': 'Name',
  'registries.parent': 'Parent',
  'registries.validity': 'Valid',
  'registries.search': 'Search',
  'registries.searchPlaceholder': 'Filter by code or name',
  'registries.searchNoMatches': 'No entries match this search.',
  'registries.noEntries': 'This registry has no entries',
  'registries.noEntriesHint':
    'Columns that look this registry up will offer nothing to choose from.',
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
  sourceKind: 'Master',
};

/**
 * The server order deliberately does NOT match either of the two sort
 * orders: otherwise "the click reordered the rows" would be indistinguishable from
 * "nothing happened".
 */
const Entries = [
  { id: 2, code: 'B_TONNE', display: 'Tonne', parentEntryId: null, validFrom: null, validTo: null },
  {
    id: 1,
    code: 'A_KILOGRAM',
    display: 'Kilogram',
    parentEntryId: null,
    validFrom: null,
    validTo: null,
  },
  { id: 3, code: 'C_GRAM', display: 'Gram', parentEntryId: null, validFrom: null, validTo: null },
];

function mockFetch(entries: readonly unknown[]): void {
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
      if (url.includes('/entries')) return json(entries);
      if (url.includes('/api/v1/registries')) return json([registry]);

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/registries?code=UNITS']}>
          <RegistriesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Values of the FIRST column of all rows â€” in the order they appear in the DOM. */
function codeColumn(): string[] {
  return Array.from(document.querySelectorAll('tbody tr')).map(
    (row) => row.querySelector('td')?.textContent ?? '',
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistriesPage: перелік записів на таблиці набору', () => {
  it('шапка «Code» — кнопка з aria-sort, і клац по ній переставляє рядки', async () => {
    mockFetch(Entries);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Kilogram');

    // The order on open is the one that came from the server: the table sorts nothing
    // until asked to.
    expect(codeColumn()).toEqual(['B_TONNE', 'A_KILOGRAM', 'C_GRAM']);

    const header = screen.getByRole('columnheader', { name: 'Code' });

    /*
     * â›” RED on the raw `<Table>`: `Table.Th` without `aria-sort` yields `null`.
     * This is exactly what the kit adds â€” the sort state announced by a standard
     * attribute, not by a drawn arrow.
     */
    expect(
      header.getAttribute('aria-sort'),
      'шапка колонки не оголошує стану сортування (aria-sort)',
    ).toBe('none');

    const button = within(header).getByRole('button', { name: 'Code' });

    fireEvent.click(button);

    expect(header.getAttribute('aria-sort')).toBe('ascending');
    expect(codeColumn()).toEqual(['A_KILOGRAM', 'B_TONNE', 'C_GRAM']);

    fireEvent.click(button);

    expect(header.getAttribute('aria-sort')).toBe('descending');
    expect(codeColumn()).toEqual(['C_GRAM', 'B_TONNE', 'A_KILOGRAM']);
  });

  it('ідентифікатор батька показано як ідентифікатор, а не як число з розрядами', async () => {
    /*
     * â›” A trap of the kit itself, wider than the `num` prop: `Cell` runs ANY numeric
     * field through `formatNumber`, so the identifier `1234` would appear on screen as
     * `1,234` â€” a number that is not in the database and that nothing can be found by. The column
     * is closed off by its own `render`, and this case guards exactly that.
     *
     * âš  A four-digit parent on purpose: at `7` no separator appears, and the
     * assertion would be green with the fix and without it.
     */
    mockFetch([
      { id: 9, code: 'CHILD', display: 'Child', parentEntryId: 1234, validFrom: null, validTo: null },
    ]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Child');

    expect(screen.getByText('1234')).toBeDefined();
    expect(screen.queryByText('1,234')).toBeNull();
  });

  it('довідник без записів — «записів немає», і НЕ «фільтр нічого не знайшов»', async () => {
    mockFetch([]);
    await loadCatalog('en', 'private');

    show();

    expect(await screen.findByText('This registry has no entries')).toBeDefined();

    /*
     * â›” The second half of the assertion matters more than the first: saying "nothing
     * found by filter" where the registry is simply empty means
     * sending a person to clear a filter they never set.
     */
    expect(screen.queryByText('No entries match this search.')).toBeNull();
  });

  it('фільтр без збігів — «нічого не знайдено», і НЕ «записів немає»', async () => {
    mockFetch(Entries);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Kilogram');

    fireEvent.change(screen.getByLabelText('Search'), {
      target: { value: 'no-such-entry-anywhere' },
    });

    expect(await screen.findByText('No entries match this search.')).toBeDefined();

    /*
     * â›” The mirror half of the previous case: the registry HAS entries, and
     * "this registry is empty" is untrue here. Both `queryBy` together
     * hold the difference that the move most easily loses.
     */
    expect(screen.queryByText('This registry has no entries')).toBeNull();
    expect(screen.queryByText('Kilogram')).toBeNull();
  });

  it('зі стану «нічого не знайдено» фільтр скидається названою кнопкою', async () => {
    mockFetch(Entries);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Kilogram');

    fireEvent.change(screen.getByLabelText('Search'), {
      target: { value: 'no-such-entry-anywhere' },
    });

    expect(screen.queryByText('Kilogram')).toBeNull();

    /*
     * â›” RED on the raw `<Table>`: its own state switcher wrote the explanation
     * as text and gave NO action out of this state.
     *
     * âš  The locator is by `data-table-clear-filters`, not by name: the filter
     * row has its own reset button with the same label, and a search by
     * role would find two. The name is checked separately â€” it proves
     * that the label came from the catalog (`filters.clear`) and was not left as the
     * `Ã—` glyph from the kit default.
     *
     * âš  This case deliberately does NOT wait for the "nothing found" title:
     * otherwise a mutation in `noMatchTitle` would turn it red too, and the two assertions
     * would stop being independent.
     */
    const clear = document.querySelector<HTMLButtonElement>('[data-table-clear-filters="true"]');

    expect(clear, 'у стані «фільтр нічого не знайшов» немає чим скинути фільтр').not.toBeNull();
    expect(clear?.textContent).toBe('Clear');

    fireEvent.click(clear as HTMLButtonElement);

    expect(await screen.findByText('Kilogram')).toBeDefined();
  });
});
