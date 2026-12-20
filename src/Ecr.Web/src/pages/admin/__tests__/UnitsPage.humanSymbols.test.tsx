import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { derivedBaseSymbol, humanizeUnitCode, unitName } from '@/features/units/unitFormat';
import { testTheme } from '@/test/render';
import { UnitsPage } from '../UnitsPage';

/**
 * LUX AC-23: the units reference shows the human-readable symbol (`MJ/kg`, `% vol`), not the code; a name that repeats the code is not
 * duplicated; derived units have the "Base unit" column filled (`kg/s`); the factor is rounded to 10 significant digits, the full
 * value is in the tooltip.
 *
 * ⛔ Mutation proof: make `unitSymbol` return `unit.code` — the first case is red; make `derivedBaseSymbol` return
 * `null` — the third.
 */

const Strings: Record<string, string> = {
  'units.title': 'Units of measure',
  'units.code': 'Unit',
  'units.dimension': 'Dimension',
  'units.factor': 'Factor to base',
  'units.offset': 'Offset to base',
  'units.base': 'base',
  'units.baseUnit': 'Base unit',
  'units.search': 'Search',
  'units.new': 'New unit',
  'units.checkConversion': 'Check a conversion',
  'units.statsLabel': 'Units at a glance',
  'units.statUnits': 'units',
  'units.statDimensions': 'dimensions',
  'units.statOffset': 'with an offset',
  'units.empty': 'No units registered',
  'filters.clear': 'Clear',
};

const row = (
  id: number,
  code: string,
  dimensionId: number,
  dimensionCode: string,
  factorToBase: string,
  isBase: boolean,
): Record<string, unknown> => ({
  id,
  code,
  dimensionId,
  dimensionCode,
  factorToBase,
  offsetToBase: '0',
  isBase,
  // As in the seed: both the symbol and the name equal the code.
  symbolL10n: { en: code },
  nameL10n: { en: code },
  usedIn: null,
});

const units = [
  row(1, 'kg', 1, 'Mass', '1', true),
  row(2, 's', 4, 'Time', '1', true),
  row(3, 'MJ', 3, 'Energy', '1000000', false),
  row(4, 'J', 3, 'Energy', '1', true),
  row(5, 'g', 1, 'Mass', '0.001', false),
  row(6, 'g_per_s', 8, 'MassFlow', '0.001', false),
  row(7, 'MJ_per_kg', 18, 'EnergyPerMass', '1000000', false),
  row(8, 'Sm3_per_h', 13, 'StdVolumeFlow', '0.016666666666666667', false),
  row(9, 'pct_vol', 7, 'Dimensionless', '0.01', false),
  row(10, 'one', 7, 'Dimensionless', '1', true),
  row(11, 'Sm3', 12, 'StdVolume', '1', true),
  row(12, 'h', 4, 'Time', '3600', false),
];

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 't',
          language: 'en',
          permissions: [],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }
      if (url.endsWith('/api/v1/units')) return json(units);

      return json(null);
    }),
  );

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/units']}>
          <UnitsPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const rowOf = (table: HTMLElement, code: string): HTMLElement =>
  table.querySelector(`[data-unit-open="${code}"]`)?.closest('tr') as HTMLElement;

describe('UnitsPage: людське позначення, база похідних і множник (LUX AC-23)', () => {
  it('позначення — людське, а не код; назва, що повторює код, не виводиться другим рядком', async () => {
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('MJ/kg');

    expect(within(rowOf(table, 'pct_vol')).getByText('% vol')).toBeTruthy();
    expect(within(rowOf(table, 'Sm3_per_h')).getByText('Sm³/h')).toBeTruthy();
    expect(within(table).queryByText('MJ_per_kg')).toBeNull();
    // The name equals the code — there is no second line (previously: "MJ_per_kg" under "MJ_per_kg").
    expect(rowOf(table, 'MJ_per_kg').textContent).not.toContain('_per_');
  });

  it('множник округлено до 10 значущих цифр, повне значення — у підказці', async () => {
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('Sm³/h');

    const cell = rowOf(table, 'Sm3_per_h');
    expect(within(cell).getByText('0.01666666667')).toBeTruthy();
    expect(cell.textContent).not.toContain('0.016666666666666667');
    expect(cell.querySelector('[data-factor-rounded]')).not.toBeNull();
  });

  it('у похідних одиниць «Base unit» заповнена базою чисельника/знаменника', async () => {
    await loadCatalog('en', 'private');
    show();

    const table = await screen.findByRole('table');
    await within(table).findByText('g/s');

    expect(within(rowOf(table, 'g_per_s')).getByText('kg/s')).toBeTruthy();
    expect(within(rowOf(table, 'MJ_per_kg')).getByText('J/kg')).toBeTruthy();
    expect(within(rowOf(table, 'Sm3_per_h')).getByText('Sm³/s')).toBeTruthy();
  });
});

describe('unitFormat', () => {
  it('humanizeUnitCode: _per_, pct, степені', () => {
    expect(humanizeUnitCode('MJ_per_kg')).toBe('MJ/kg');
    expect(humanizeUnitCode('kg_per_Sm3')).toBe('kg/Sm³');
    expect(humanizeUnitCode('pct_vol')).toBe('% vol');
    expect(humanizeUnitCode('pct_wt')).toBe('% wt');
    expect(humanizeUnitCode('m2')).toBe('m²');
    expect(humanizeUnitCode('kg')).toBe('kg');
    expect(humanizeUnitCode('m_per_s')).toBe('m/s');
  });

  it('unitName: назва, що повторює код чи позначення, зникає; інша лишається', () => {
    const base = { id: 1, dimensionId: 1, dimensionCode: 'Mass', factorToBase: '1', offsetToBase: '0', isBase: false, usedIn: null };
    expect(unitName({ ...base, code: 'MJ_per_kg', nameL10n: { en: 'MJ_per_kg' } })).toBeUndefined();
    expect(unitName({ ...base, code: 'MJ_per_kg', nameL10n: { en: 'MJ / kg' } })).toBeUndefined();
    expect(unitName({ ...base, code: 'kg', nameL10n: { en: 'Kilogram' } })).toBe('Kilogram');
  });

  it('derivedBaseSymbol: немає чисельника в каталозі — null', () => {
    const orphan = { id: 1, dimensionId: 99, dimensionCode: 'X', factorToBase: '1', offsetToBase: '0', isBase: false, usedIn: null, code: 'foo_per_bar' };
    expect(derivedBaseSymbol(orphan, new Map(), new Map())).toBeNull();
  });
});
