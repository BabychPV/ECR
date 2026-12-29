import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { describe as report, findViolations } from '@/test/a11y';
import { loadCatalog } from '@/shared/i18n';
import { createScanClient, registerA11yFetchMock, RouteShell, settleQueries, Themes } from '@/test/__tests__/a11yFixtures';
import { SourcesPage } from '../SourcesPage';

/**
 * WCAG 2.1 AA on the places of the Sources page that open by an address (F294). The page as it opens is in
 * `accessibility.part3.a11y.test.tsx`.
 */
registerA11yFetchMock();

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe.each(Themes)('Sources: accessibility (%s)', (colorScheme) => {
  it.each([
    ['?tab=runs', '[data-collection-runs-panel] table'],
    ['?show=inactive&q=zzz', '[data-reads-nothing]'],
    ['?panel=PI-MAIN', '[data-connection-page] [data-reads]'],
    ['?panel=PI-MAIN&columns=setup', '[data-entities-tab] table'],
    ['?panel=PI-MAIN&tab=connection', '[data-connection-page] dl'],
    ['?entity=12', '[data-source-entity-problem]'],
    ['?entity=14&tab=setup', '[data-source-entity-setup]'],
    ['?view=trash', '[data-deleted-sources]'],
  ])('%s has no critical or serious violations', async (search, marker) => {
    await loadCatalog('en', 'private');
    const client = createScanClient();
    const view = render(
      <RouteShell colorScheme={colorScheme} client={client} path="/admin/sources" entry={`/admin/sources${search}`}>
        <SourcesPage />
      </RouteShell>,
    );
    await waitFor(() => expect(document.querySelector(marker)).not.toBeNull(), { timeout: 15_000 });
    await settleQueries(client);

    const violations = await findViolations(view.baseElement);
    expect(violations, report(violations)).toHaveLength(0);
  });
});
