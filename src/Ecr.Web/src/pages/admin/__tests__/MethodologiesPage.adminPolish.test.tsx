import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * fx-admin-polish AC-2 (B-16): methodology list — the row's primary action + «More» (was: editor, versions, mode badge,
 * «Simulate», «N earlier versions» — five or six elements side by side); the mode badge — a short word with a hint; «New
 * methodology» has «Cancel», and «Kind» uses human names, not the raw `DataDriven`.
 *
 * ⛔ Mutations: return the «Versions» link into the row — the first test is red; remove «Cancel» — the second; `label: 'DataDriven'` — the third.
 */
const methodologies = [
  {
    id: 1,
    code: 'M1',
    nameL10n: { values: { en: 'First' } },
    versions: [
      {
        id: 10,
        versionNumber: 1,
        engine: 'Script',
        level: 'Configuration',
        status: 'Published',
        effectiveFrom: null,
        numericMode: 'Legacy',
        calendarMode: 'Actual',
        traceLevel: 'ErrorsOnly',
      },
    ],
  },
];

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Calculation.View', 'Calculation.EditFormula'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }
      if (url.includes('/api/v1/methodologies')) return json(methodologies);

      return json(null);
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('MethodologiesPage: fx-admin-polish', () => {
  it('B-16: у рядку — редактор і «More»; «Versions» і «Simulate» лише в меню; бейдж режиму коротким словом', async () => {
    show();
    const row = (await screen.findByText('First')).closest('tr') as HTMLElement;

    expect(within(row).getByRole('link', { name: '⟦methodologyScript.versions.openEditor⟧' })).toBeTruthy();
    expect(within(row).queryByRole('link', { name: '⟦methodologies.versionsTitle⟧' })).toBeNull();
    expect(within(row).queryByRole('button', { name: '⟦methodologies.simulate⟧' })).toBeNull();
    // Row: «editor» + «More» — and that is all (one version, no «earlier»).
    expect(row.querySelectorAll('a, button')).toHaveLength(2);

    expect(row.querySelector('[data-version-modes]')?.textContent).toBe('⟦methodologies.mode.badge.Legacy⟧');

    fireEvent.click(within(row).getByRole('button', { name: '⟦methodologies.moreActions⟧' }));
    expect(await screen.findByRole('menuitem', { name: '⟦methodologies.versionsTitle⟧' })).toBeTruthy();
    expect(screen.getByRole('menuitem', { name: '⟦methodologies.simulate⟧' })).toBeTruthy();
  });

  it('B-16: «New methodology» — є «Cancel», що закриває діалог; «Kind» — людськими назвами', async () => {
    show();
    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.newMethodology⟧' }));

    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByLabelText('⟦methodologies.kind⟧'));
    for (const name of ['⟦methodologies.kind.DataDriven⟧', '⟦methodologies.kind.Bespoke⟧', '⟦methodologies.kind.Library⟧']) {
      expect(await screen.findByRole('option', { name })).toBeTruthy();
    }
    expect(screen.queryByRole('option', { name: 'DataDriven' })).toBeNull();
    fireEvent.keyDown(within(dialog).getByLabelText('⟦methodologies.kind⟧'), { key: 'Escape' });

    fireEvent.click(within(dialog).getByTestId('methodology-new-cancel'));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });
});
