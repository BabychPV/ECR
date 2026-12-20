import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * `MethodologiesPage`: the bare `NumberInput` (`documents.period`) in the
 * «Simulate» dialog was replaced with `PeriodPicker` — the same anti-pattern that was already
 * fixed in `DocumentsPage`/`DocumentPage` (UI-06,
 * `DIRECTIVE-15-FRONTEND.md:129`).
 *
 * ⛔ Mutation proof (R-A6): clicking «forward» on December gives January of the NEXT
 * year, not `periodKey + 1` (`…13`).
 *
 * ⚠ `null` semantics — «clearing does NOT reset the simulation period»:
 * `simulationPeriod` is local state, never `null`, and `value ??
 * simulationPeriod` keeps the previous value the same way the replaced
 * `NumberInput` (`typeof value === 'number' ? value : simulationPeriod`).
 *
 * ⚠ The hint `methodologies.simulatePeriodHint` («nothing is saved»)
 * used to live in the `description` of the same `NumberInput`; `PeriodPicker` gives its own
 * `description` under the period label in the interface language, so the hint
 * is placed as a separate line under the control — the test checks this too.
 */

const methodology = {
  id: 1,
  code: 'M1',
  nameL10n: { values: { en: 'Test Methodology' } },
  versions: [
    {
      id: 10,
      versionNumber: 1,
      engine: 'Script',
      level: 'Standard',
      status: 'Draft',
      effectiveFrom: null,
      numericMode: 'Actual',
      traceLevel: 'None',
    },
  ],
};

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      // ⚠ `endsWith`, NOT `includes`: `/api/v1/methodologies` CONTAINS the substring
      // `/api/v1/me` («me» is a prefix of «methodologies»), and `includes` here would catch
      // the methodology list request earlier than its own branch below — the session
      // would arrive instead of an array, and `all.map` would fail on an object.
      if (url.endsWith('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Calculation.View'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/methodologies')) {
        return new Response(JSON.stringify([methodology]), {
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
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

async function openSimulateDialog(): Promise<HTMLElement> {
  // ✎ B-16: «Simulate» of the current version — in the «More» menu.
  fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.moreActions⟧' }));
  fireEvent.click(await screen.findByRole('menuitem', { name: '⟦methodologies.simulate⟧' }));

  return screen.findByRole('dialog');
}

describe('MethodologiesPage: період симуляції — PeriodPicker замість NumberInput', () => {
  it('грудень → «вперед» → січень НАСТУПНОГО року (не 202613)', async () => {
    mockFetch();
    show();

    const dialog = await openSimulateDialog();
    const input = within(dialog).getByLabelText('⟦documents.period⟧');

    fireEvent.change(input, { target: { value: '202612' } });
    // The field shows the human name, not the key; the key goes to onChange/state.
    expect(input).toHaveProperty('value', 'December 2026');

    fireEvent.click(within(dialog).getByRole('button', { name: '⟦period.next⟧' }));

    expect(input).toHaveProperty('value', 'January 2027');
  });

  it('очищення поля НЕ скидає період симуляції — лишається попереднє значення', async () => {
    mockFetch();
    show();

    const dialog = await openSimulateDialog();
    const input = within(dialog).getByLabelText('⟦documents.period⟧');

    fireEvent.change(input, { target: { value: '202603' } });
    expect(input).toHaveProperty('value', 'March 2026');

    fireEvent.change(input, { target: { value: '' } });

    /*
     * ⚠ As in `SnapshotsPage` (the same accepting expression `value ??
     * simulationPeriod`): the DOM after clearing stays empty ONLY IN APPEARANCE —
     * `setSimulationPeriod(null ?? simulationPeriod)` with unchanged state
     * does not trigger a re-render (`Object.is`), so nobody rewrites what
     * the test just erased. The proof takes the REAL state through an action that forces
     * a re-render: clicking «forward» computes the neighbouring period from the `value` prop
     * (`simulationPeriod`), not from what is visible in the field.
     *
     * ⛔ Mutation proof: if clearing REALLY reset `simulationPeriod`
     * (the mutation «always accept what arrived» instead of `value ??
     * simulationPeriod`), the step would not start from 202603, and the result would not be
     * exactly 202604.
     */
    fireEvent.click(within(dialog).getByRole('button', { name: '⟦period.next⟧' }));

    expect(input).toHaveProperty('value', 'April 2026');
  });

  it('підказка «нічого не зберігається» лишається видимою під контролом', async () => {
    mockFetch();
    show();

    const dialog = await openSimulateDialog();

    await waitFor(() =>
      expect(within(dialog).getByText('⟦methodologies.simulatePeriodHint⟧')).toBeTruthy(),
    );
  });
});
