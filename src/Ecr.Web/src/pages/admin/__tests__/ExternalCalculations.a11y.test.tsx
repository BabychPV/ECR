import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { describe as report, findViolations } from '@/test/a11y';
import { loadCatalog } from '@/shared/i18n';
import { RouteShell, Themes, createScanClient, settleQueries } from '@/test/__tests__/a11yFixtures';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { ExternalCalculationsPage } from '../ExternalCalculationsPage';
import { serve } from './externalCalculationsFixtures';

/**
 * WCAG 2.1 AA on the "External calculations" screen (✎ integ-calc-pi-4): the list with a mini-chain, the stream drawer — chain, periods
 * with rows, editor. A separate file, because the drawer and tabs open only with an address parameter and a click.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe.each(Themes)('Зовнішні розрахунки: доступність (%s)', (colorScheme) => {
  async function open(entry: string) {
    serve();
    await loadCatalog('en', 'private');
    const client = createScanClient();
    const view = render(
      <RouteShell colorScheme={colorScheme} client={client} path="/admin/external-calculations" entry={entry}>
        <ExternalCalculationsPage />
      </RouteShell>,
    );
    await settleQueries(client);
    return { client, container: view.baseElement };
  }

  it('перелік: без порушень critical і serious', async () => {
    const { container } = await open('/admin/external-calculations');
    await screen.findByTestId('extcalc-minichain');
    const violations = await findViolations(container);
    expect(violations, report(violations)).toHaveLength(0);
  });

  it.each([
    ['chain', 'extcalc-chain'],
    ['periods', 'extcalc-rows'],
    ['settings', 'extcalc-editor'],
  ])('шторка, вкладка %s: без порушень critical і serious', async (tab, marker) => {
    const { client, container } = await open('/admin/external-calculations?panel=subject-7');
    if (tab !== 'chain') fireEvent.click(await screen.findByRole('tab', { name: Catalog[`extcalc.tab.${tab}`]! }));
    await screen.findByTestId(marker);
    await settleQueries(client);
    const violations = await findViolations(container);
    expect(violations, report(violations)).toHaveLength(0);
  });
});
