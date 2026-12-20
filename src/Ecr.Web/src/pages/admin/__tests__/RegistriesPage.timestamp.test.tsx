import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { formatDate } from '@/shared/format';
import { RegistriesPage } from '../RegistriesPage';
import { testTheme } from '@/test/render';

/**
 * `UI-07`: a registry entry's validity window â€” readable on screen, exact in
 * the markup, and "valid indefinitely" does not pretend to be "no value".
 *
 * â›” Why separate from `shared/ui/__tests__/Timestamp.test.tsx`. That one proves
 * the COMPONENT's behavior and would stay green if no page ever
 * called it â€” which is exactly the state the `shared/format` module lived in: written,
 * tested, with no product consumer. What is checked here is a different
 * assertion: THIS column of THIS page shows dates through the kit.
 *
 * â›” Three assertions, none of which follows from the rest:
 *   1. the visible text does NOT equal the raw input (`2024-01-01` â†’ "Jan 1, 2024");
 *   2. the exact value stayed in the markup (`<time dateTime>`) â€” so nothing
 *      is lost for copying, reconciliation, and the e2e locator;
 *   3. an empty bound is NOT shown as a dash.
 *
 * âš  The expected text is taken from `shared/format`, NOT written as a literal:
 * a literal would be a check of the ICU version in Node and would go red on an environment
 * update without anything being broken.
 *
 * âš  Response shapes are checked against the page's calls, not guessed:
 * `apiFetch<RegistryDefDto[]>('/api/v1/registries')` and
 * `apiFetch<RegistryEntryDto[]>('â€¦/entries')` are ARRAYS, not `{ items: [...] }`.
 * A stub of the `{ items }` shape breaks the page with `registries.data?.find is not
 * a function`, and the suite would fail by timeout for a completely different reason than the one it
 * checks. The registry choice goes through `useUrlState('code')`, i.e. the address
 * `/admin/registries?code=UNITS`.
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
  isTemporal: true,
  isHierarchical: false,
  sourceKind: 'Master',
};

/** Start of the validity window â€” a calendar date (`Format: date`). */
const ValidFrom = '2024-01-01';

/** End of the validity window â€” also a calendar date, not a moment. */
const ValidTo = '2025-01-01';

/** An entry with both bounds: valid exactly inside the window. */
const Bounded = {
  id: 1,
  code: 'KG',
  display: 'Kilogram',
  parentEntryId: 7,
  validFrom: ValidFrom,
  validTo: ValidTo,
};

/** The same entry without both bounds: valid from the start and indefinitely. */
const Unbounded = {
  ...Bounded,
  id: 2,
  code: 'TN',
  display: 'Tonne',
  validFrom: null,
  validTo: null,
};

function mockFetch(entries: readonly unknown[], registryDef: unknown = registry): void {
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
      if (url.includes('/api/v1/registries')) return json([registryDef]);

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

/** The `<time>` node with exactly this `dateTime`. */
function timeNode(iso: string): HTMLElement | null {
  return document.querySelector(`time[datetime="${iso}"]`);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('RegistriesPage: вікно чинності запису довідника', () => {
  it(
    'обидві межі читабельні на екрані й точні в розмітці — без вигаданої години',
    async () => {
      mockFetch([Bounded]);
      show();

      await screen.findByText('Kilogram', {}, { timeout: SlowEnvTimeout });

      const from = timeNode(ValidFrom);
      expect(from, 'початок вікна чинності не намальовано елементом <time>').not.toBeNull();
      expect(from?.textContent).toBe(formatDate(ValidFrom));

      const to = timeNode(ValidTo);
      expect(to, 'кінець вікна чинності не намальовано елементом <time>').not.toBeNull();
      expect(to?.textContent).toBe(formatDate(ValidTo));

      /*
       * â›” The first half: the visible text does NOT equal the raw input. Without it the suite
       * would stay green on a formatter that returns its input â€”
       * i.e. on exactly the state this change removes (string concatenation
       * printed `2024-01-01` as is).
       */
      expect(from?.textContent).not.toBe(ValidFrom);
      expect(to?.textContent).not.toBe(ValidTo);

      /*
       * â›” The second half: the exact value did not go anywhere â€” it stayed
       * in the markup, usable for copying, reconciliation, and the e2e locator. This
       * assertion is what distinguishes the chosen option from `formatDate()` inside
       * the concatenation: there the text would also become readable, but the exact value
       * would have NOWHERE to stay â€” a string has no attributes.
       */
      expect(from?.getAttribute('title')).toBe(ValidFrom);
      expect(to?.getAttribute('title')).toBe(ValidTo);

      /*
       * âš  `dateOnly`: the contract returns both bounds as `Format: date`, i.e.
       * hour in the data at all. "12:00 AM" would attribute to it a precision
       * the server never sent.
       */
      expect(from?.textContent).not.toMatch(/\d{1,2}:\d{2}/);
      expect(to?.textContent).not.toMatch(/\d{1,2}:\d{2}/);

      // âš  The window separator was not eaten by parsing the concatenation: the cell still
      // reads as a single range "Jan 1, 2024 â€” Jan 1, 2025".
      const cell = from?.closest('td');
      expect(cell?.textContent).toBe(
        `${formatDate(ValidFrom)} — ${formatDate(ValidTo)}`,
      );
    },
    SlowEnvTimeout,
  );

  it(
    'межі немає — «…», а не тире: запис чинний далі, а не «без значення»',
    async () => {
      mockFetch([Unbounded]);
      show();

      await screen.findByText('Tonne', {}, { timeout: SlowEnvTimeout });

      const empties = document.querySelectorAll('[data-timestamp="none"]');

      // Two empty bounds â€” the start and end of one entry's validity window.
      expect(empties).toHaveLength(2);

      /*
       * â›” This very assertion is the subject of the decision: the `Timestamp` default is
       * a dash, and it is NOT used here. Remove `fallback={Unbounded}` in
       * `RegistriesPage.tsx` â€” both bounds become dashes, and this `expect`
       * turns red ("expected 'â€”' to be 'â€¦'").
       *
       * âš  `queryByText('â€”')` is NOT suitable as proof here: the neighboring cell
       * "parent entry" prints a dash with its own `?? 'â€”'`, and the check
       * would catch it instead of the window bounds. The selector by `data-timestamp` looks
       * exactly at what `Timestamp` drew.
       */
      for (const node of empties) {
        expect(node.textContent).toBe('…');
      }

      // An empty bound is not a `<time>`: there is no moment, and a machine-readable
      // value has nothing to come from either.
      expect(document.querySelector('time')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'D7: нетемпоральний довідник — без «… — …» у колонці, підпис «Fields» з кількістю',
    async () => {
      // â›” Mutation: remove the `isTemporal !== true` branch in the column render â€” "â€¦ â€” â€¦" appears.
      mockFetch([Unbounded], { ...registry, isTemporal: false, fields: [{}, {}, {}] });
      show();

      await screen.findByText('Tonne', {}, { timeout: SlowEnvTimeout });

      expect(document.querySelector('[data-timestamp="none"]')).toBeNull();
      expect(document.body.textContent).not.toContain('… — …');
      expect(screen.getByText(/: 3$/)).toBeTruthy();
    },
    SlowEnvTimeout,
  );
});
