import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { MemoryRouter } from 'react-router-dom';
import { UnitsPage } from '../UnitsPage';
import { testTheme } from '@/test/render';

/**
 * What the units screen gained from moving to the kit's `DataTable` — and what must
 * NOT have changed in the process.
 *
 * ⛔ The move is a refactoring, so half of this suite guards exactly
 * immutability: the order on open (dimension, then code within it) and the fact
 * that the factor stays a server string, not a rounded number. The second half
 * guards the new: clicking the header sorts, and sorts NUMERICALLY.
 *
 * ⚠ "Show more" is not checked here because the screen does not have it:
 * `GET /api/v1/units` returns the reference as one array without a cursor, so
 * `total`/`onShowMore` are not passed to the table and the button is not rendered at all.
 * Checking a button that is not on the screen would guard someone else's component.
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
  'common.cancel': 'Cancel',
};

/**
 * The fixture is chosen so that EVERY assertion below has something to break on.
 *
 * ⚠ The order in the array is NOT the one in which the screen should show the rows: otherwise
 * removing the sort-on-open would go unnoticed.
 *
 * ⚠ Factors `0.5`, `2`, `9`, `10`: the text order of these strings
 * (`'0.5…' < '10…' < '2…' < '9…'`) does not match the numeric one, so a column
 * sorted by a collator instead of `compareDecimals` will give a different list, not
 * the same one.
 *
 * ⚠ No factor equals one: there is no `base` badge in the first cell,
 * and the cell text is exactly the unit code.
 */
const seededUnits = [
  {
    id: 3,
    code: 'c_half',
    dimensionId: 1,
    factorToBase: '0.5000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    id: 2,
    code: 'b_ten',
    dimensionId: 1,
    factorToBase: '10.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    id: 1,
    code: 'a_nine',
    dimensionId: 1,
    factorToBase: '9.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Mass',
  },
  {
    // ⚠ A different dimension, and its code is ALPHABETICALLY FIRST of all four: if
    // ordering loses the dimension and keeps only the code, this row will jump
    // to the top.
    id: 4,
    code: 'a_first',
    dimensionId: 2,
    factorToBase: '2.0000000000',
    offsetToBase: '0.0000000000',
    dimensionCode: 'Volume',
  },
];

/** Response of `GET /api/v1/units`: a list, empty, or a rejection. */
type UnitsReply = { kind: 'list'; units: unknown[] } | { kind: 'fail' };

function mockApi(reply: UnitsReply): void {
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
          permissions: [],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/units') && method === 'GET') {
        if (reply.kind === 'fail') {
          return json(
            {
              status: 500,
              title: 'Unit catalogue is unavailable',
              // ⚠ The code must be from the CATALOG (`ErrorCodes.cs`), even in a rejection
              // stub: the guard `ClientErrorCodeTests.Client_does_not_mention_codes_that_
              // _are_absent_from_catalog` reads ALL of `src/Ecr.Web/src` and cannot tell the product from the test.
              // The invented `ECR-UOM-0500` turned the `test` and
              // `server` gates red on the shared branch — the second such case in a day (the first
              // was `ECR-SYS-0499`). There is no `UOM-05xx` family at all: the five-hundreds
              // catalog codes are system-only.
              errorCode: 'ECR-SYS-0500',
              detail: 'Unit catalogue is unavailable',
              correlationId: 'c-42',
            },
            500,
            'application/problem+json',
          );
        }

        return json(reply.units);
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );
}

async function show(reply: UnitsReply): Promise<void> {
  mockApi(reply);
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
}

/**
 * Unit codes in the order in which they are drawn.
 *
 * ⚠ The FIRST cell of each body row is read, not the text of the whole table:
 * order is precisely the sequence of rows, and checking it through
 * the table's `textContent` would mean a green assertion on any permutation of
 * columns.
 */
function codes(table: HTMLElement): string[] {
  return within(table)
    .getAllByRole('row')
    .slice(1)
    .map((row) => (row.querySelector('td')?.textContent ?? '').trim());
}

/** The column header as a `<th>` element — `aria-sort` is read from it. */
function header(table: HTMLElement, label: string): HTMLElement {
  const cell = within(table).getByRole('button', { name: label }).closest('th');

  expect(cell, `колонки «${label}» немає в шапці`).not.toBeNull();
  return cell as HTMLElement;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UnitsPage на DataTable: порядок при відкритті не змінився', () => {
  it('рядки йдуть за розмірністю, усередині неї — за кодом', async () => {
    await show({ kind: 'list', units: seededUnits });

    const table = await screen.findByRole('table');
    await within(table).findByText('a_nine');

    /*
     * ⛔ Mutation proof: remove `defaultSort` in `<DataTable>` — and the list
     * comes out in server response order (`c_half, b_ten, a_nine, a_first`).
     * Replace the `sortValue` tuple of the `dimensionCode` column with just
     * `unit.code` — `a_first` from another dimension jumps to the top.
     */
    expect(codes(table)).toEqual(['a_nine', 'b_ten', 'c_half', 'a_first']);

    // No column is sorted by the user yet: no arrows.
    expect(header(table, 'Unit').getAttribute('aria-sort')).toBe('none');
  });

  it('множник — без хвостових нулів, з тисячами, але без жодного втраченого знака (UI-21)', async () => {
    await show({
      kind: 'list',
      units: [
        ...seededUnits,
        {
          id: 7,
          code: 'z_giga',
          dimensionId: 1,
          factorToBase: '1000000000.000000000000000000',
          offsetToBase: '0.0000000000',
          dimensionCode: 'Mass',
        },
        {
          id: 8,
          code: 'z_lb',
          dimensionId: 1,
          factorToBase: '0.4535923700',
          offsetToBase: '0.0000000000',
          dimensionCode: 'Mass',
        },
      ],
    });

    const table = await screen.findByRole('table');
    await within(table).findByText('a_nine');

    /*
     * ⛔ Mutation proofs:
     *  - restore `exact: true` without `render` — the screen again shows
     *    `1000000000.000000000000000000` (mockup `26-units.png`: "1000");
     *  - replace `formatDecimal(x)` with the list ceiling
     *    `formatDecimal(x, undefined, 3)` — `0.45359237` becomes `0.454`, i.e.
     *    the screen would round the very response it is fetched for (`e470777a`).
     */
    expect(within(table).getByText('1,000,000,000')).toBeDefined();
    expect(within(table).getByText('0.45359237')).toBeDefined();
    expect(within(table).getByText('0.5')).toBeDefined();
    expect(within(table).queryByText('0.5000000000')).toBeNull();
  });
});

describe('UnitsPage на DataTable: сортування колонки — те, чого екран не мав', () => {
  it('клац по «Factor to base» впорядковує ЧИСЛОВО, а не текстом', async () => {
    await show({ kind: 'list', units: seededUnits });

    const table = await screen.findByRole('table');
    await within(table).findByText('a_nine');

    fireEvent.click(within(table).getByRole('button', { name: 'Factor to base' }));

    /*
     * ⛔ Mutation proof: remove `num: true` from the `factorToBase` column — and
     * the order becomes textual: `c_half, b_ten, a_first, a_nine`, i.e. "ten"
     * lands between "half" and "two". The literals here are such that this difference is
     * visible: the numeric and text orders of these four rows do not match.
     */
    expect(codes(table)).toEqual(['c_half', 'a_first', 'a_nine', 'b_ten']);
    expect(header(table, 'Factor to base').getAttribute('aria-sort')).toBe('ascending');

    // The second click — back, from larger to smaller.
    fireEvent.click(within(table).getByRole('button', { name: 'Factor to base' }));

    expect(codes(table)).toEqual(['b_ten', 'a_nine', 'a_first', 'c_half']);
    expect(header(table, 'Factor to base').getAttribute('aria-sort')).toBe('descending');
  });
});

describe('UnitsPage на DataTable: порожньо й відмова лишилися різними станами', () => {
  it('порожній довідник пояснює, що саме порожнє і чому це важливо', async () => {
    await show({ kind: 'list', units: [] });

    expect(await screen.findByText('No units registered')).toBeDefined();
    expect(
      screen.getByText('Without units a formula cannot state what its numbers mean.'),
    ).toBeDefined();

    // ⛔ Empty means no table, not a table with only a header.
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('відмова сервера показується відмовою, а не «одиниць немає»', async () => {
    await show({ kind: 'fail' });

    /*
     * ⛔ Mutation proof and the main reason this check is here: the move
     * removed the outer `AsyncBoundary`, and the "rejection ≠ empty" rule is now
     * held by the wrapper INSIDE the table. Remove the `error` prop in `DataTable` —
     * and "No units registered" appears in place of the rejection, i.e. the screen will say
     * the reference is empty, although it simply could not be read.
     */
    const alert = await screen.findByRole('alert');

    expect(within(alert).getByText('Unit catalogue is unavailable')).toBeDefined();
    expect(screen.queryByText('No units registered')).toBeNull();
  });
});
