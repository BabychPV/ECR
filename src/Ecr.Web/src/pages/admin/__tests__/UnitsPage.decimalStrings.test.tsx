import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { MemoryRouter } from 'react-router-dom';
import { UnitsPage } from '../UnitsPage';
import { testTheme } from '@/test/render';

/**
 * `decimal` in API responses and requests goes as a STRING (`e470777a`): `JSON.parse`
 * runs a number through IEEE-754 and loses the 16th digit before it
 * can be reached. This suite guards both sides of this change precisely on the units screen -
 * where decimals are both shown and entered.
 *
 * ⛔ Both assertions below are green even on wrong code if checked
 * via `Number`: `Number('1.0000000000') === 1` and
 * `Number('0.4535923700000000') === 0.45359237` - true. So the fixtures here
 * deliberately have the column scale and a tail beyond the 15th digit.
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

/** A factor that differs from the base at the 17th digit - `Number` identifies them. */
const AlmostOne = '1.0000000000000000001';

const seededUnits = [
  {
    id: 1,
    code: 'kg',
    dimensionId: 1,
    // ⚠ Column scale: the same number as `1`, just printed in full.
    factorToBase: '1.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    id: 2,
    code: 'g',
    dimensionId: 1,
    factorToBase: '0.0010000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    id: 3,
    code: 'kg_ish',
    dimensionId: 1,
    factorToBase: AlmostOne,
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
];

interface Calls {
  readonly createCalls: Record<string, unknown>[];
  readonly convertCalls: Record<string, unknown>[];
}

function mockApi(): Calls {
  const createCalls: Record<string, unknown>[] = [];
  const convertCalls: Record<string, unknown>[] = [];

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

      const body = (): Record<string, unknown> =>
        JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'bootstrap',
          language: 'en',
          permissions: ['Uom.EditCatalog'],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/units/convert') && method === 'POST') {
        convertCalls.push(body());
        return json({ unit: 'g', value: '1000.0000000000' });
      }

      if (url.includes('/api/v1/units') && method === 'GET') {
        return json(seededUnits);
      }

      if (url.includes('/api/v1/units') && method === 'POST') {
        createCalls.push(body());
        return json({ ...seededUnits[1], id: 9, code: String(body()['code']) });
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );

  return { createCalls, convertCalls };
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

function rowOf(table: HTMLElement, code: string): HTMLElement {
  // ⚠ By the drawer link, not by text: the base unit code also appears
  // in the "Base unit" column of the other dimension rows (UI-21).
  const cell = table.querySelector(`[data-unit-open="${code}"]`);
  const row = cell?.closest('tr') ?? null;

  expect(row, `рядка одиниці ${code} немає в таблиці`).not.toBeNull();
  return row as HTMLElement;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UnitsPage: базова одиниця впізнається по ЗНАЧЕННЮ множника', () => {
  it('«1.0000000000» — це базова одиниця, «0.0010000000» — ні', async () => {
    mockApi();
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findAllByText('kg');

    // ⛔ Mutation proof: remove the trailing-zero trimming in `normalizeDecimal`
    // (`fraction.replace(/0+$/, '')`) - and the badge disappears, because
    // `'1.0000000000' !== '1'` as text.
    expect(within(rowOf(table, 'kg')).getByText('base')).toBeDefined();
    expect(within(rowOf(table, 'g')).queryByText('base')).toBeNull();
  });

  it('множник, що відходить від одиниці на 17-му знаку, базовим НЕ вважається', async () => {
    mockApi();
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('kg_ish');

    // ⛔ This is exactly the case that breaks `Number(x) === 1`: a check via a number
    // would call `kg_ish` the base unit, and the factor that everything is multiplied by
    // would silently become one.
    expect(Number(AlmostOne) === 1).toBe(true);
    expect(within(rowOf(table, 'kg_ish')).queryByText('base')).toBeNull();
  });
});

describe('UnitsPage: десяткові йдуть на сервер рядком, яким їх ввели', () => {
  it('множник нової одиниці не проходить через число дорогою до запиту', async () => {
    const { createCalls } = mockApi();
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findAllByText('kg');

    fireEvent.click(await screen.findByRole('button', { name: 'New unit' }));
    const dialog = await screen.findByRole('dialog');

    fireEvent.change(within(dialog).getByLabelText('Code'), { target: { value: 'lb' } });
    fireEvent.change(within(dialog).getByLabelText('Symbol'), { target: { value: 'lb' } });
    fireEvent.change(within(dialog).getByLabelText('Name'), { target: { value: 'Pound' } });
    fireEvent.click(within(dialog).getByLabelText('Dimension'));
    fireEvent.click(await screen.findByRole('option', { name: 'Mass' }));

    // ⚠ 16 digits after the point - the width of the `decimal(28,16)` column, for which the
    // contract was switched to a string. Such a number does not fit in a `double`: 19
    // significant digits versus ~17 available.
    fireEvent.change(within(dialog).getByLabelText('Factor to base'), {
      target: { value: ' 123.4567890123456789 ' },
    });

    fireEvent.click(within(dialog).getByRole('button', { name: 'New unit' }));

    await waitFor(() => {
      expect(createCalls).toHaveLength(1);
    });

    /*
     * ⛔ Mutation proof: restore `Number(...)` on the send path
     * (`factorToBase: String(Number(newFactor.trim()))`) — and the server will receive
     * `'123.45678901234568'`, i.e. the last two digits of the factor vanish already in
     * the client, silently. The literal here is deliberately a STRING: an expectation as a number
     * (`toBe(123.4567890123456789)`) would stay green after that same mutation,
     * because both sides of the comparison would go through the same loss.
     */
    expect(createCalls[0]?.['factorToBase']).toBe('123.4567890123456789');
    expect(createCalls[0]?.['offsetToBase']).toBe('0');
  });

  it('значення конверсії їде рядком, а «не число» кнопку не випускає', async () => {
    const { convertCalls } = mockApi();
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findAllByText('kg');

    // UI-21: converter — a dialog behind the second header action.
    fireEvent.click(await screen.findByRole('button', { name: 'Check a conversion' }));
    await screen.findByRole('dialog', { name: 'Check a conversion' });

    fireEvent.change(screen.getByLabelText('Value'), {
      target: { value: '2.5000000000000001' },
    });

    fireEvent.click(screen.getByLabelText('From'));
    fireEvent.click(await screen.findByRole('option', { name: 'kg' }));
    fireEvent.click(screen.getByLabelText('To'));
    fireEvent.click(await screen.findByRole('option', { name: 'g' }));

    const convertButton = screen.getByRole('button', { name: 'Convert' });
    fireEvent.click(convertButton);

    await waitFor(() => {
      expect(convertCalls).toHaveLength(1);
    });

    expect(convertCalls[0]?.['value']).toBe('2.5000000000000001');

    // ⚠ The field is now text, so "not a number" became a possible state: a button
    // that leads to a known server rejection is worse than a disabled one.
    fireEvent.change(screen.getByLabelText('Value'), { target: { value: 'дві з половиною' } });
    expect(screen.getByRole('button', { name: 'Convert' })).toHaveProperty('disabled', true);
  });
});
