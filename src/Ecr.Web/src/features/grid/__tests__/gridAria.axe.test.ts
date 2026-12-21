import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import type { PluginProviders } from '@revolist/revogrid';
import { GridAriaPlugin } from '../gridAria';

/**
 * P2-1 (pass B): axe `aria-required-children` (critical) on the document's `revo-grid`.
 * A focused `revogr-viewport-scroll` without a role — a "disallowed child" of `role=grid`. The markup below repeats
 * the real RevoGrid 4.11 structure (row/cell roles are set by the built-in `WCAGPlugin`).
 */
function realisticGrid(): HTMLRevoGridElement {
  const element = document.createElement('revo-grid');
  element.innerHTML =
    '<revogr-attribution><a href="#">RevoGrid</a></revogr-attribution>' +
    '<div class="main-viewport"><div class="viewports">' +
    '<revogr-viewport-scroll class="colPinStart"><div class="inner-content-table">' +
    '<revogr-header><div class="header-rgRow"><div role="columnheader" aria-label="A">A</div></div></revogr-header>' +
    '<div class="vertical-inner"><div class="content-wrapper">' +
    '<revogr-data><div role="row" class="rgRow"><div role="gridcell">1</div></div></revogr-data>' +
    '</div></div>' +
    '</div></revogr-viewport-scroll>' +
    '<revogr-viewport-scroll class="rgCol"><div class="inner-content-table">' +
    '<revogr-header><div class="header-rgRow"><div role="columnheader" aria-label="B">B</div></div></revogr-header>' +
    '<div class="vertical-inner"><div class="content-wrapper">' +
    '<revogr-data><div role="row" class="rgRow"><div role="gridcell">2</div></div></revogr-data>' +
    '<revogr-overlay-selection><revogr-edit></revogr-edit></revogr-overlay-selection>' +
    '</div></div>' +
    '</div></revogr-viewport-scroll>' +
    '</div></div>';
  document.body.append(element);
  return element as unknown as HTMLRevoGridElement;
}

async function violationsOf(element: Element): Promise<string[]> {
  const results = await axe.run(element, {
    runOnly: { type: 'rule', values: ['aria-required-children', 'aria-required-parent'] },
    resultTypes: ['violations'],
  });
  return results.violations.flatMap((v) => v.nodes.map((n) => `${v.id}: ${n.failureSummary ?? ''}`));
}

describe('GridAriaPlugin + axe', () => {
  it('фокусована прокручувана область не порушує aria-required-children / aria-required-parent', async () => {
    const element = realisticGrid();
    const plugin = new GridAriaPlugin(element, {} as PluginProviders);
    // AU-13 N2: the scrollable rows are `.vertical-inner` of each viewport (including the pinned one).
    const scrollers = [...element.querySelectorAll('revogr-viewport-scroll .vertical-inner')];
    expect(scrollers).toHaveLength(2);
    for (const scroller of scrollers) {
      // Both requirements together: the area is focused (axe `scrollable-region-focusable`, CL-17)…
      expect(scroller.getAttribute('tabindex')).toBe('0');
      // …and in the `grid` tree it has an allowed role.
      expect(scroller.getAttribute('role')).toBe('rowgroup');
    }
    expect(await violationsOf(element)).toEqual([]);

    plugin.destroy();
    element.remove();
  });
});
