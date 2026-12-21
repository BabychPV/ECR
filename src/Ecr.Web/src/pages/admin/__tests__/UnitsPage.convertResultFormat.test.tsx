import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { MemoryRouter } from 'react-router-dom';
import { UnitsPage } from '../UnitsPage';
import { testTheme } from '@/test/render';

/**
 * `X-36`: the result of the unit converter (`/admin/units`) printed the
 * `decimal(28,16)` string as the server returned it - directly, without any formatting.
 * Trailing zeros ("0.4535923700000000") and a missing thousands separator
 * ("1234567.45359237" instead of "1,234,567.45359237") diverged from the rest of the
 * product: the "Factor to base"/"Offset to base" columns of THIS same page and
 * `SnapshotRowsModal` show the same representation only through the canonical
 * `formatDecimal` (`shared/format/number.ts`).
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
  'units.factor': 'Factor to base',
  'units.offset': 'Offset to base',
  'units.base': 'base',
  'units.empty': 'No units registered',
  'units.emptyHint': 'Without units a formula cannot state what its numbers mean.',
  'units.new': 'New unit',
};

const seededUnits = [
  { id: 1, code: 'kg', dimensionId: 1, factorToBase: '1.0000000000', offsetToBase: '0.0000000000', dimensionCode: 'Mass' },
  { id: 2, code: 'g', dimensionId: 1, factorToBase: '0.0010000000', offsetToBase: '0.0000000000', dimensionCode: 'Mass' },
];

/** Trailing zeros and enough digits in the integer part to need a thousands separator. */
const RawConvertedValue = '1234567.4535923700000000';
const ExpectedShown = '1,234,567.45359237';

function mockApi(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'bootstrap',
          language: 'en',
          permissions: [],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/units/convert') && method === 'POST') {
        return json({ unit: 'g', value: RawConvertedValue });
      }

      if (url.includes('/api/v1/units') && method === 'GET') {
        return json(seededUnits);
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );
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

describe('UnitsPage: результат конверсії показаний через канонічне форматування (X-36)', () => {
  it('хвостові нулі зникають, тисячі розділені комою — як і скрізь у продукті', async () => {
    mockApi();
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findAllByText('kg');

    // UI-21: the converter is a dialog behind the second header action, not fields in the header.
    fireEvent.click(await screen.findByRole('button', { name: 'Check a conversion' }));
    await screen.findByRole('dialog', { name: 'Check a conversion' });

    fireEvent.change(screen.getByLabelText('Value'), { target: { value: '1000' } });

    fireEvent.click(screen.getByLabelText('From'));
    fireEvent.click(await screen.findByRole('option', { name: 'kg' }));
    fireEvent.click(screen.getByLabelText('To'));
    fireEvent.click(await screen.findByRole('option', { name: 'g' }));

    fireEvent.click(screen.getByRole('button', { name: 'Convert' }));

    // ⛔ Mutation proof: return `{result.value} {result.unit}` without
    // `formatDecimal` - this `findByText` will find nothing, because the raw
    // `1234567.4535923700000000 g` will remain on screen.
    const shown = await waitFor(() => screen.getByText(`${ExpectedShown} g`));
    expect(shown).toBeDefined();

    // The server's raw string no longer appears on screen at all.
    expect(screen.queryByText(new RegExp(RawConvertedValue.replace('.', '\\.')))).toBeNull();
  });
});
