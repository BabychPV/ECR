import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * L9-43: methodology publishing lives only on the versions screen.
 *
 * ⛔ The list (`GET /api/v1/methodologies`) by construction returns only
 * PUBLISHED versions, so the «Publish» button with the condition
 * `status !== 'Published'` never appeared here — together with the dialog for
 * reason/date, the mutation and the diff dialog it was dead code that diverged from
 * the live copy in `MethodologyVersionsPage.tsx`.
 *
 * ⚠ The mock deliberately puts a DRAFT into the list and grants the `Calculation.Publish` right —
 * the most favourable conditions for the old button. Mutation «return the publish
 * button block» → the button appears, the test is red.
 */

/** Built anew for every test: one of them changed the shared version, and the other one failed when it ran second. */
const methodology = (version: { readonly engine: string; readonly versionNumber: number } = { engine: 'Script', versionNumber: 1 }) => ({
  id: 1,
  code: 'M1',
  nameL10n: { values: { en: 'Test Methodology' } },
  versions: [
    {
      id: 10,
      ...version,
      level: 'Standard',
      status: 'Draft',
      effectiveFrom: null,
      numericMode: 'Actual',
      traceLevel: 'None',
    },
  ],
});

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });

function mockFetch(served = methodology()): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      // ⚠ `endsWith`, NOT `includes`: `/api/v1/methodologies` contains `/api/v1/me`.
      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Calculation.View', 'Calculation.Publish'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (url.includes('/api/v1/methodologies')) return json([served]);

      return json(null);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologiesPage: публікація — лише на екрані версій (L9-43)', () => {
  it('перелік не пропонує «Опублікувати», а веде до версій', async () => {
    mockFetch();

    render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <MethodologiesPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    // ✎ B-16: versions and run — in the «More» menu, not separate row buttons (the primary action is the editor).
    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.moreActions⟧' }));
    const versions = await screen.findByRole('menuitem', { name: '⟦methodologies.versionsTitle⟧' });
    expect(versions.getAttribute('href')).toBe('/admin/methodologies/1/versions');
    // The neighbouring version action rendered — i.e. the version row is in place.
    expect(screen.getByRole('menuitem', { name: '⟦methodologies.simulate⟧' })).toBeTruthy();

    expect(screen.queryByRole('button', { name: '⟦methodologies.publish⟧' })).toBeNull();

    // ✎ P-1124-1: the main entry is the script-version editor.
    const editor = screen.getByRole('link', { name: '⟦methodologyScript.versions.openEditor⟧' });
    expect(editor.getAttribute('href')).toBe('/admin/methodologies/1/versions/10/script');
  });

  it('формульна версія в переліку не показується і в редактор не веде (P-1124-1)', async () => {
    mockFetch(methodology({ engine: 'Formulas', versionNumber: 7 }));

    render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <MethodologiesPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.moreActions⟧' }));
    await screen.findByRole('menuitem', { name: '⟦methodologies.versionsTitle⟧' });
    expect(screen.queryByRole('link', { name: '⟦methodologyScript.versions.openEditor⟧' })).toBeNull();
    expect(screen.queryByRole('menuitem', { name: '⟦methodologies.simulate⟧' })).toBeNull();
    expect(screen.queryByText(/^7 ·/)).toBeNull();
  });
});
