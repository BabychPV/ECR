import { describe, it, expect, afterEach } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { mantineProviderProps } from '../provider';
import { Shell } from '@/test/__tests__/a11yFixtures';

/**
 * The `a11y` gate must check THE SAME application that ships to the user.
 *
 * ⛔ What happened without this. `UI-01` added `cssVariablesResolver`, and added it
 * only in `App.tsx`. The a11y suite's harness built its own
 * `<MantineProvider theme={theme}>`, so **two of the seven gates** ran the
 * application on Mantine's default variables: no `--ecr-*`, different background, text
 * and field border. The gates stayed green because they checked what is not on
 * the screen.
 *
 * ⚠ The shared object (`mantineProviderProps`) on its own already makes the
 * divergence impossible by construction. This test guards something else: that the object
 * really TAKES EFFECT, that the resolver reaches the DOM and does not merely sit in the props.
 * The difference is the same as between "the rule is in the config" and "the rule fires".
 */

afterEach(() => {
  cleanup();
});

/** All variables Mantine wrote into the document of the current render. */
function injectedCss(): string {
  return [...document.querySelectorAll('style')].map((s) => s.textContent ?? '').join('\n');
}

describe('приладдя a11y і застосунок підіймають однаковий провайдер', () => {
  it('об_єкт провайдера несе і тему, і резолвер', () => {
    expect(mantineProviderProps.theme).toBeDefined();

    /*
     * ⛔ Not `toBeDefined()` on the whole object: the resolver was exactly the prop
     * that reached only one of the two places.
     */
    expect(mantineProviderProps.cssVariablesResolver).toBeTypeOf('function');
  });

  it('Shell набору a11y доносить --ecr-* до документа', () => {
    render(
      <Shell colorScheme="light">
        <p>зонд</p>
      </Shell>,
    );

    const css = injectedCss();

    /*
     * ⚠ SPECIFIC variables are checked, not the fact that "something was written": Mantine
     * always writes its own variables, and `css.length > 0` would stay green even without the
     * resolver, i.e. it would prove exactly nothing.
     */
    expect(css).toContain('--ecr-surface');
    expect(css).toContain('--ecr-ground');
    expect(css).toContain('--ecr-text');
  });

  it('ФВ-14.15: у документі є ОБИДВА значення --ecr-surface, а не одне на дві схеми', () => {
    render(
      <Shell colorScheme="dark">
        <p>зонд</p>
      </Shell>,
    );

    /*
     * ⚠ The first edition of this test rendered the Shell twice and required the
     * written CSS to differ. It does NOT differ, and this is not a defect: Mantine
     * writes the variables of both schemes in one block (`:root` + a dark selector), and
     * switches them by an attribute on the element. So the assertion checked
     * a mechanism that does not exist.
     *
     * ⛔ What must be checked is something else and more important: that the resolver returned TWO different
     * values. If it returned identical ones, the a11y suite would run both schemes
     * on the same colour and equally go green, while checking the dark scheme
     * (`W4.3`) is half of what the gate was split in two for.
     */
    const values = [...injectedCss().matchAll(/--ecr-surface:\s*([^;]+);/g)].map((m) =>
      m[1]?.trim(),
    );

    expect(values.length).toBeGreaterThanOrEqual(2);
    expect(new Set(values).size).toBeGreaterThanOrEqual(2);
  });

  it('провайдер БЕЗ спільного об_єкта не дає --ecr-* — тобто тест ловить саме це', () => {
    /*
     * ⚠ Self-check: reproduces the edition of the harness that existed before the fix.
     * If `--ecr-*` were written not by the resolver but by something else (global CSS,
     * `tokens.css`), the assertions above would pass even without it, and this requirement
     * would fail, showing that the proof is empty.
     */
    render(
      <MantineProvider theme={mantineProviderProps.theme} forceColorScheme="light">
        <p>зонд</p>
      </MantineProvider>,
    );

    expect(injectedCss()).not.toContain('--ecr-surface');
  });
});
