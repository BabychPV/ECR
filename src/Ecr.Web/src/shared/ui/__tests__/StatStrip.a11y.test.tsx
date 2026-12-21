import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { ListPage } from '@/shared/ui/ListPage';
import type { StatStripItems } from '@/shared/ui/StatStrip';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';

/**
 * Accessibility of the stat strip and the list template in BOTH themes (`FR-14.16`,
 * `D-127`).
 *
 * ⛔ A separate file with the `.a11y.` suffix, because `axe` lives in its own run
 * (`vitest.a11y.config.ts`): the base config excludes such files so that `npm
 * test` does not pull in `axe` on every run. So this check runs in the gates
 * `a11y (dark)` and `a11y (light)`, not in `client`.
 *
 * ⚠ What is checked is the template with the STRIP inside, not the strip alone: `L4`
 * allows four toggle buttons in a row, and the question «does each of them have an
 * accessible name and are they not nested in one another» makes sense only in the
 * markup in which they stand on screen.
 */

const four: StatStripItems = [
  { id: 'running', label: 'running', value: 3, hint: 'Filter the list: running' },
  { id: 'queued', label: 'queued', value: 12 },
  { id: 'filled', label: 'sheets filled', value: 48, of: 60 },
  { id: 'issues', label: 'validation errors', value: 7, tone: 'danger' },
];

afterEach(cleanup);

describe('StatStrip і ListPage — axe без блокуючих порушень', () => {
  it.each(Themes)('тема %s: смуга з чотирьох показників, кожен — тумблер', async (scheme) => {
    const { container } = render(
      <Shell colorScheme={scheme}>
        <ListPage
          header={{ title: 'Jobs', meta: 'Background work of this project' }}
          stats={{ label: 'Summary', items: four, active: 'issues', onSelect: () => {} }}
          filters={<div>filters</div>}
          table={<div>table</div>}
          detail={{ panelId: 'J-1', title: 'J-1', closeLabel: 'Close details' }}
        />
      </Shell>,
    );

    const violations = await findViolations(container);

    expect(violations, describeViolations(violations)).toHaveLength(0);
  });

  it.each(Themes)('тема %s: смуга без обробника — самі цифри', async (scheme) => {
    const { container } = render(
      <Shell colorScheme={scheme}>
        <ListPage
          header={{ title: 'Documents' }}
          stats={{ label: 'Campaign summary', items: four }}
          table={<div>table</div>}
        />
      </Shell>,
    );

    const violations = await findViolations(container);

    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
