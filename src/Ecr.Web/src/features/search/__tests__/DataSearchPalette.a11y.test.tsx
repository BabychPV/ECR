import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';
import { SearchLauncher } from '@/features/search/SearchLauncher';

/**
 * The open data search palette (BE-19) under `axe` in both themes.
 *
 * ⚠ `document.body` is checked, not the container: `Modal` lives in a portal.
 * ⚠ The scenario is an open list with matches: that is where the roles
 * `combobox`/`listbox`/`group`/`option` and `aria-activedescendant` must
 * agree with each other.
 *
 * ⛔ The palette module is warmed up in `beforeAll`: a cold `import()` under
 * load (1.6 s, measured) did not fit in the 1 s `findByRole('combobox')`
 * of the first test. Analysis — in `DataSearchPalette.test.tsx`.
 */

beforeAll(async () => {
  await import('@/features/search/DataSearchPalette');
});

const original = globalThis.fetch;

afterEach(() => {
  cleanup();
  globalThis.fetch = original;
});

const Hits = [
  { kind: 'document', id: 42, code: 'DOC-42', title: 'Permit 2026' },
  { kind: 'template', id: 7, code: 'T-7', title: 'Emissions' },
  { kind: 'registry', id: 3, code: 'FUEL', title: 'Fuel types' },
];

describe('Палітра пошуку даних — axe без блокуючих порушень', { timeout: 60_000 }, () => {
  it.each(Themes)('тема %s: перелік збігів відкритий', async (scheme) => {
    globalThis.fetch = vi.fn(
      async () =>
        new Response(JSON.stringify(Hits), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
    ) as typeof globalThis.fetch;

    render(
      <Shell colorScheme={scheme}>
        <SearchLauncher />
      </Shell>,
    );

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /search\.open/ }));
    await user.type(await screen.findByRole('combobox'), 'Pe');
    await screen.findByRole('listbox');

    const violations = await findViolations(document.body);

    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
