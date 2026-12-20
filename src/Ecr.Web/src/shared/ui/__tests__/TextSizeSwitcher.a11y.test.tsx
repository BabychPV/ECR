import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { mantineProviderProps } from '@/shared/theme/provider';
import { Catalog, Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { TextSizeSwitcher } from '../TextSizeSwitcher';

/** The A / A+ / A++ switcher: axe in both themes; texts — the real catalog from the seed (`UI-textsize.sql`). */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => Catalog[key] ?? `⟦${key}⟧`,
}));

afterEach(() => {
  cleanup();
});

describe('TextSizeSwitcher: a11y', () => {
  it.each(Themes)('%s: без порушень, підписи з сіду, aria-pressed', async (scheme) => {
    const { container } = render(
      <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
        <main>
          <TextSizeSwitcher />
        </main>
      </MantineProvider>,
    );

    expect(container.textContent).not.toContain('⟦');
    expect(container.querySelector('[data-testid="text-size-large"]')?.getAttribute('aria-label')).toBe(
      'Text size: large',
    );
    expect(container.querySelectorAll('button[aria-pressed]')).toHaveLength(3);

    const violations = await findViolations(container);
    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
