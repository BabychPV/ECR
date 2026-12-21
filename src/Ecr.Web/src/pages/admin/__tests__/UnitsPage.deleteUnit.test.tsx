import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { MemoryRouter } from 'react-router-dom';
import { UnitsPage } from '../UnitsPage';
import { testTheme } from '@/test/render';

/**
 * Directive No. 15, BE-15: the unit delete dialog FIRST shows dependents, and
 * on a `409 ECR-UOM-0409` rejection — the list from the rejection itself instead of "retry".
 */

const SeededStrings: Record<string, string> = {
  'units.checkConversion': 'Check a conversion',
  'units.convert': 'Convert',
  'units.edit': 'Edit',
  'units.baseUnit': 'Base unit',
  'units.swap': 'Swap units',
  'units.search': 'Search',
  'units.noMatch': 'No units match the filters.',
  'units.statUnits': 'units',
  'units.statsLabel': 'Units at a glance',
  'common.close': 'Close',
  'units.title': 'Units of measure',
  'units.code': 'Unit',
  'units.deleted': 'Unit removed.',
  'units.deleteUnused': 'Nothing refers to this unit.',
  'units.deleteUsedIn': 'Referenced in {total} place(s):',
  'common.cancel': 'Cancel',
  'common.delete': 'Remove',
  'units.deleteTitle': 'Remove unit "{code}"?',
  'units.deleteChecking': 'Checking where the unit is used…',
  'usageKind.templateColumn': 'Template column',
  'usageKind.derivedUnit': 'Derived unit',
  'usageKind.unitConversion': 'Unit conversion rule',
};

const column = { kind: 'templateColumn', id: '7', label: 'Fuel.Mass', route: '/admin/templates/1/versions/2' };

interface Api {
  deleteCalls: string[];
}

function mockApi(options: {
  permissions: string[];
  usage: { total: number; items: unknown[] };
  deleteStatus: 204 | 409;
}): Api {
  const deleteCalls: string[] = [];
  // ⚠ Factors as strings: `decimal` in responses travels as a string (`e470777a`).
  let units = [
    {
      id: 1,
      code: 'kg',
      dimensionId: 1,
      factorToBase: '1.0000000000',
      offsetToBase: '0.0000000000',
      dimensionCode: 'Mass',
    },
    {
      id: 5,
      code: 'lb',
      dimensionId: 1,
      factorToBase: '0.4535923700',
      offsetToBase: '0.0000000000',
      dimensionCode: 'Mass',
    },
  ];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200, type = 'application/json'): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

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

      if (url.endsWith('/api/v1/units/5/usage')) {
        return json(options.usage);
      }

      if (url.endsWith('/api/v1/units/5') && method === 'GET') {
        return json({
          id: 5,
          code: 'lb',
          dimensionId: 1,
          factorToBase: '0.4535923700',
          offsetToBase: '0.0000000000',
          isBase: false,
          rowVersion: 'AAAAAAAAB9E=',
          symbolL10n: { en: 'lb' },
          nameL10n: { en: 'Pound' },
        });
      }

      if (url.endsWith('/api/v1/units/5') && method === 'DELETE') {
        deleteCalls.push(url);

        if (options.deleteStatus === 409) {
          return json(
            {
              status: 409,
              title: 'Unit is in use',
              errorCode: 'ECR-UOM-0409',
              detail: 'Unit "lb" cannot be removed.',
              total: '1',
              references: [column],
            },
            409,
            'application/problem+json',
          );
        }

        units = units.filter((unit) => unit.id !== 5);

        return new Response(null, { status: 204 });
      }

      if (url.endsWith('/api/v1/units')) {
        return json(units);
      }

      throw new Error(`No mock for ${method} ${url}`);
    }),
  );

  return { deleteCalls };
}

async function openDialog(): Promise<HTMLElement> {
  await loadCatalog('en', 'private');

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

  // UI-21: "Remove" — in the unit drawer, not as a button in the row.
  fireEvent.click(await screen.findByRole('button', { name: 'lb' }));
  const drawer = await screen.findByRole('dialog', { name: /lb/ });
  fireEvent.click(within(drawer).getByRole('button', { name: 'Remove' }));

  return screen.findByRole('dialog', { name: 'Remove unit "lb"?' });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UnitsPage: видалення одиниці (BE-15)', () => {
  it('одиниця з залежними: діалог показує їх і не пропонує видалити', async () => {
    const api = mockApi({
      permissions: ['Uom.EditCatalog'],
      usage: { total: 23, items: [column] },
      deleteStatus: 204,
    });

    const dialog = await openDialog();

    expect(await within(dialog).findByText('Referenced in 23 place(s):')).toBeTruthy();
    expect(within(dialog).getByText('Fuel.Mass')).toBeTruthy();

    // ⚠ `ConfirmModal` (X-23): confirmation exists but is unavailable — it would lead to a known rejection.
    expect(within(dialog).getByRole('button', { name: 'Remove' })).toHaveProperty('disabled', true);
    expect(api.deleteCalls).toHaveLength(0);
  });

  it('вид залежного — назвою з каталогу, невідомий — сирим значенням у <code>', async () => {
    // ⛔ Before the shared `UsageKindLabel` the badge showed `kind` as is
    // ("derivedUnit"), although the catalog should already have had the name.
    mockApi({
      permissions: ['Uom.EditCatalog'],
      usage: {
        total: 4,
        items: [
          column,
          { kind: 'derivedUnit', id: '9', label: 'kg/h', route: '/admin/units' },
          { kind: 'unitConversion', id: '3', label: 'lb -> kg', route: '/admin/units' },
          { kind: 'futureThing', id: '1', label: 'X.Y', route: null },
        ],
      },
      deleteStatus: 204,
    });

    const dialog = await openDialog();
    const list = await within(dialog).findByTestId('unit-references');

    function badgeOf(label: string): HTMLElement {
      const row = within(list).getByText(label).parentElement;
      const badge = row?.querySelector('.mantine-Badge-root') ?? null;
      if (badge === null) throw new Error(`бейджа виду в ${label} немає`);
      return badge as HTMLElement;
    }

    expect(badgeOf('Fuel.Mass').textContent).toBe('Template column');
    expect(badgeOf('kg/h').textContent).toBe('Derived unit');
    expect(badgeOf('lb -> kg').textContent).toBe('Unit conversion rule');

    const unknown = badgeOf('X.Y');
    expect(unknown.querySelector('code')?.textContent).toBe('futureThing');
    expect(list.textContent).not.toContain('derivedUnit');

    // ⛔ R-20: the badge (`<div>`) no longer sits inside a paragraph (`<p>`).
    expect(list.querySelector('p .mantine-Badge-root')).toBeNull();
  });

  it('діалог називає одиницю, фокус на «Cancel», і перевірка видима, а не порожнеча (X-23)', async () => {
    mockApi({
      permissions: ['Uom.EditCatalog'],
      usage: { total: 0, items: [] },
      deleteStatus: 204,
    });

    const dialog = await openDialog();

    expect(within(dialog).getByText('Remove unit "lb"?')).toBeTruthy();
    await waitFor(() => {
      expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Cancel' }));
    });

    // ⚠ Until the check returns, confirmation is unavailable.
    await within(dialog).findByText('Nothing refers to this unit.');
    expect(within(dialog).getByRole('button', { name: 'Remove' })).toHaveProperty('disabled', false);
  });

  it('одиниця без залежних видаляється і зникає з переліку', async () => {
    const api = mockApi({
      permissions: ['Uom.EditCatalog'],
      usage: { total: 0, items: [] },
      deleteStatus: 204,
    });

    const dialog = await openDialog();

    await within(dialog).findByText('Nothing refers to this unit.');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));

    await waitFor(() => {
      expect(api.deleteCalls).toHaveLength(1);
    });

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: 'lb' })).toBeNull();
    });
  });

  it('відмова 409 показує залежних із самої відмови замість «повторити»', async () => {
    // A reference appeared while the dialog stood open: the list said "0".
    mockApi({
      permissions: ['Uom.EditCatalog'],
      usage: { total: 0, items: [] },
      deleteStatus: 409,
    });

    const dialog = await openDialog();

    await within(dialog).findByText('Nothing refers to this unit.');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));

    expect(await within(dialog).findByText('Fuel.Mass')).toBeTruthy();
    expect(within(dialog).getByText('Referenced in 1 place(s):')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Remove' })).toHaveProperty('disabled', true);
    expect(within(dialog).queryByRole('button', { name: /retry/i })).toBeNull();
  });

  it('без права Uom.EditCatalog кнопки видалення немає', async () => {
    mockApi({ permissions: ['Calculation.View'], usage: { total: 0, items: [] }, deleteStatus: 204 });
    await loadCatalog('en', 'private');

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

    fireEvent.click(await within(await screen.findByRole('table')).findByRole('button', { name: 'lb' }));
    const drawer = await screen.findByRole('dialog', { name: /lb/ });

    // The drawer opened, but without the permission it has neither "Remove" nor "Edit".
    expect(within(drawer).getByRole('button', { name: 'Convert' })).toBeTruthy();
    expect(within(drawer).queryByRole('button', { name: 'Remove' })).toBeNull();
    expect(within(drawer).queryByRole('button', { name: 'Edit' })).toBeNull();
  });
});
