import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { RegistriesPage } from '../RegistriesPage';
import { testTheme } from '@/test/render';

/**
 * UI audit pass 8, lane4, two independent items on one page:
 *
 * 1. (item 5) A long registry entry name without spaces (~570 characters in "Name ·
 *    English") is neither wrapped nor truncated — it stretches the cell, the table
 *    and the WHOLE page.
 * 2. (item 6) The registry entries table is a bare list with no search or filter.
 *
 * âœŽ Here the registry picker in the header (`Select`) used to be stubbed with a light `<select>`
 * as "the one that hangs under jsdom" (`Q-299`). The cause of the hang was found and
 * eliminated (jsdom â†” nwsapi recursion on stateful pseudo-classes â€” see the comment in
 * `src/test/setup.ts`); the real `Select` is rendered here with no change to the
 * assertions.
 */

const SeededStrings: Record<string, string> = {
  'registries.title': 'Registries',
  'registries.pick': 'Pick a registry',
  'registries.code': 'Code',
  'registries.name': 'Name',
  'registries.parent': 'Parent',
  'registries.validity': 'Valid',
  'registries.search': 'Search',
  'registries.searchPlaceholder': 'Filter by code or name',
  'registries.searchNoMatches': 'No entries match this search.',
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

// â›” Item 5: ~570 characters with no spaces â€” the same size as described
// in the audit ("~570 characters").
const longName = 'x'.repeat(570);

const entries = [
  { id: 1, code: 'SHORT', display: 'Kilogram', parentEntryId: null, validFrom: null, validTo: null },
  { id: 2, code: 'LONG', display: longName, parentEntryId: null, validFrom: null, validTo: null },
];

function mockFetch(): void {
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
      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(me), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/entries')) {
        return new Response(JSON.stringify(entries), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/api/v1/registries')) {
        return new Response(JSON.stringify([registry]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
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

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistriesPage: записи довідника (аудит-пас 8, lane4, п.5 і п.6)', () => {
  it('п.5: довге ім\'я без пробілів доходить до DOM ЦІЛИМ і має клас переносу', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show();

    const cell = await screen.findByText(longName);

    // â›” Mutation proof: the value is NOT truncated in code (the full value is in the
    // DOM â€” truncation, if ever needed, should stay on the side of
    // CSS/the browser rather than hide data) and the cell carries a class that lets the
    // browser wrap the line instead of stretching the table. Removing
    // `className="ecr-wrap-anywhere"` in `RegistriesPage.tsx` turns the second
    // `expect` red.
    expect(cell.textContent).toBe(longName);
    expect(cell.className).toContain('ecr-wrap-anywhere');
  });

  it('п.6: пошук фільтрує рядки за кодом чи назвою', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Kilogram');
    expect(screen.getByText(longName)).toBeDefined();

    const search = screen.getByLabelText('Search');
    fireEvent.change(search, { target: { value: 'short' } });

    // â›” Main assertion: the "LONG" row disappears, "SHORT" stays â€”
    // the filter is applied, not a cosmetic input with no effect.
    expect(screen.getByText('Kilogram')).toBeDefined();
    expect(screen.queryByText(longName)).toBeNull();
  });

  it('п.6: пошук без збігів показує пояснення, а не порожню таблицю', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Kilogram');

    fireEvent.change(screen.getByLabelText('Search'), {
      target: { value: 'no-such-entry-anywhere' },
    });

    expect(await screen.findByText('No entries match this search.')).toBeDefined();
    expect(screen.queryByText('Kilogram')).toBeNull();
  });
});
