import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { MemoryRouter } from 'react-router-dom';
import { UnitsPage } from '../UnitsPage';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 4: "Units page is entirely read-only - no way to create,
 * edit, or delete a unit of measure»
 * (`docs/build/audit-drafts/lane4-units-page-no-create-control.md`, severity
 * High): no account, including a full-rights administrator, had
 * a way to add a unit of measure - the same defect class as the one already
 * fixed for reference lists (`Q-200`).
 *
 * ✎ There used to be a stub of the whole `@mantine/core` here, replacing `Select`
 * with a homemade `<select>` - supposedly because of "`Select` hanging under jsdom"
 * (`Q-299`). The cause was different and is already eliminated: jsdom <-> nwsapi recursion on
 * stateful pseudo-classes (comment in `src/test/setup.ts`). The test works with
 * the same `Select` that a human uses.
 */

const SeededStrings: Record<string, string> = {
  'units.checkConversion': 'Check a conversion',
  'units.baseUnit': 'Base unit',
  'units.swap': 'Swap units',
  'units.search': 'Search',
  'units.noMatch': 'No units match the filters.',
  'units.statUnits': 'units',
  'units.statsLabel': 'Units at a glance',
  'common.close': 'Close',
  'units.title': 'Units of measure',
  'units.value': 'Value',
  'units.from': 'From',
  'units.to': 'To',
  'units.pickFrom': 'Pick the source unit first',
  'units.convert': 'Convert',
  'units.code': 'Unit',
  'units.dimension': 'Dimension',
  'units.dim.Mass': 'Mass',
  'units.factor': 'Factor to base',
  'units.offset': 'Offset to base',
  'units.base': 'base',
  'units.empty': 'No units registered',
  'units.emptyHint': 'Without units a formula cannot state what its numbers mean.',
  'units.new': 'New unit',
  'units.newCode': 'Code',
  'units.newCodeHint': 'Latin letters, digits and underscore; cannot be changed later.',
  'units.symbol': 'Symbol',
  'units.symbolHint': 'Shown next to values, e.g. "kg".',
  'units.name': 'Name',
  'units.factorHint': "Multiplier to the dimension's base unit.",
  'units.offsetHint': 'Only nonzero for temperature units.',
  'units.created': 'Unit created.',
  'common.cancel': 'Cancel',
};

/**
 * ⚠ Factors are STRINGS with the column scale, because that is how the server returns them
 * (`decimal` in responses goes as a string, `e470777a`). A fixture with numbers
 * would check a shape that no longer exists on the wire.
 */
const seededUnits = [
  {
    id: 1,
    code: 'kg',
    dimensionId: 1,
    factorToBase: '1.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    id: 2,
    code: 'm3',
    dimensionId: 2,
    factorToBase: '1.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Volume',
  },
];

function mockApi(options: { permissions: string[] }): { createCalls: unknown[] } {
  const createCalls: unknown[] = [];
  let units = seededUnits;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'bootstrap',
          language: 'en',
          permissions: options.permissions,
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/units') && method === 'GET') {
        return json(units);
      }

      if (url.includes('/api/v1/units') && method === 'POST') {
        const body = JSON.parse(String(init?.body ?? '{}')) as { code: string };
        createCalls.push(body);

        const created = {
          id: 3,
          code: body.code,
          dimensionId: 1,
          factorToBase: '0.0010000000',
          offsetToBase: '0.0000000000',
          dimensionCode: 'Mass',
        };
        units = [...units, created];

        return json(created);
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );

  return { createCalls };
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <UnitsPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UnitsPage: заведення нової одиниці виміру (lane4)', () => {
  it('з правом Uom.EditCatalog нова одиниця з\'являється в списку після заведення', async () => {
    const { createCalls } = mockApi({ permissions: ['Uom.EditCatalog'] });
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('kg');

    fireEvent.click(await screen.findByRole('button', { name: 'New unit' }));

    const dialog = await screen.findByRole('dialog');

    fireEvent.change(within(dialog).getByLabelText('Code'), { target: { value: 'g' } });
    fireEvent.change(within(dialog).getByLabelText('Symbol'), { target: { value: 'g' } });
    fireEvent.change(within(dialog).getByLabelText('Name'), { target: { value: 'Gram' } });
    fireEvent.click(within(dialog).getByLabelText('Dimension'));
    fireEvent.click(await screen.findByRole('option', { name: 'Mass' }));

    fireEvent.click(within(dialog).getByRole('button', { name: 'New unit' }));

    await waitFor(() => {
      expect(createCalls).toHaveLength(1);
    });

    expect(createCalls[0]).toMatchObject({
      code: 'g',
      symbolL10n: { en: 'g' },
      nameL10n: { en: 'Gram' },
      dimensionId: 1,
    });

    // ⛔ Mutation proof (RED on the unfixed code before this card): before
    // the fix the creation form did not exist at all - this query would find
    // neither the "New unit" button nor the newly created unit in the list.
    await waitFor(() => {
      expect(within(table).getByText('g')).toBeDefined();
    });
  });

  it('без права Uom.EditCatalog кнопки «New unit» немає', async () => {
    mockApi({ permissions: [] });
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('kg');
    expect(screen.queryByRole('button', { name: 'New unit' })).toBeNull();
  });
});
