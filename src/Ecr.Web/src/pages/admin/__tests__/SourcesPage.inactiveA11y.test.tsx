import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourcesPage } from '@/pages/admin/SourcesPage';

/**
 * An inactive source was marked ONLY by `opacity={0.5}` on the table row — a purely
 * pixel-level sign. A screen reader does not read opacity, so the row
 * of an inactive source sounded the same as an active one (violation of FV-14,
 * accessibility).
 *
 * ⛔ Mutation proof: the test looks for an ACCESSIBLE name (`aria-label`/badge text)
 * that carries the word «Inactive» — not merely «the row exists». Rolling back to a bare
 * `opacity={0.5}` with no text/aria carrier leaves the row with no
 * accessible name containing this word, and the test fails.
 */
// ⚠ The names DELIBERATELY do not contain the word «Inactive» — otherwise a match with the word in
// the source's own name (and not with the added marker) would make this test
// green even without the fix: the first version of the test erred exactly that way (the name
// `'Inactive source'` itself contained the searched word).
const sources = [
  { id: 1, code: 'FLD-1', displayName: 'Field weather feed', entityPath: null, isActive: true, lastRun: null, oldestGap: null, transport: 'Rest' },
  { id: 2, code: 'FLD-2', displayName: 'Legacy soil sensor', entityPath: null, isActive: false, lastRun: null, oldestGap: null, transport: 'Rest' },
];

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: [],
            simulatedForUserId: null,
            userId: 1,
            userName: 'Тестовий адміністратор',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/data-sources')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/sources')) {
        return new Response(JSON.stringify(sources), {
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
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <SourcesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SourcesPage: доступна позначка неактивного джерела', () => {
  it('неактивне джерело має текстовий/aria-носій зі словом «Inactive», активне — ні', async () => {
    respond();
    show();

    await screen.findByText('Field weather feed');

    // ⛔ Main claim: the row of an inactive source has an accessible name or
    // a visible badge that directly says «inactive» — not only opacity. The word
    // is NOT part of the source's own name (see the comment above the fixture),
    // so a match is possible ONLY through the added badge/aria-label.
    //
    // ⚠ Without a loaded translation catalog `t('sources.inactive')`
    // returns the marked key `⟦sources.inactive⟧` (`shared/i18n/index.ts`,
    // `Missing`), not the English text «Inactive» — the case-insensitive
    // `/inactive/i` catches BOTH variants (the real translation and the marked
    // key in the test), without binding to a specific catalog string.
    const inactiveRow = (await screen.findByText('Legacy soil sensor')).closest('tr');
    expect(inactiveRow).not.toBeNull();
    expect(inactiveRow?.textContent ?? '').toMatch(/inactive/i);
    expect(inactiveRow?.getAttribute('aria-label') ?? '').toMatch(/inactive/i);

    const activeRow = (await screen.findByText('Field weather feed')).closest('tr');
    expect(activeRow?.getAttribute('aria-label')).toBeNull();
    expect(activeRow?.textContent ?? '').not.toMatch(/inactive/i);

    // ⛔ The connections table preloads the drawer chunk in advance (`void loadDataSourcePage()` as soon as there is a list). Without this
    // await the file could finish before that `import()`, and vitest closed the module runner in the middle of it:
    // «Vite module runner has been closed» (`DataSourceDrawer.tsx`) — an unhandled rejection that turns the `shuffle` job red
    // (seed 23107). First — the list of connections on screen (the preload is already started), then — the same module.
    await screen.findByText('⟦sources.connectionsEmpty⟧');
    await import('@/features/integration/DataSourcePage');
  });
});
