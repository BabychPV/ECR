import { DEFAULT_THEME, defaultCssVariablesResolver, mergeMantineTheme } from '@mantine/core';
import { describe, expect, it } from 'vitest';
import { AA, contrast } from '../contrast';
import { cssVariablesResolver } from '../cssVariables';
import { surfaces, theme } from '../theme';

/**
 * Text `c="statusError|statusWarning|statusSuccess"` and `c="dimmed"` is readable on every surface in both
 * schemes (`FR-14.17`, WCAG 1.4.3).
 *
 * ⚠ The blind spot this file closes: `contrast.test.ts` measures status colours in COMPONENT variants
 * (`filled`, `outline`, `light`, `subtle`), while bare text `<Text c="statusWarning">` is painted by Mantine with
 * ANOTHER variable — `--mantine-color-<colour>-text` (light scheme — `filled`, dark — shade `[4]`).
 * New panels use it to write reasons ("no grant" in the access breakdown), and `c="dimmed"` — hints
 * under every SMTP, template and schedule form. axe does not compute contrast in jsdom (`test/a11y.ts`), so
 * without this file nothing measured such a pair.
 *
 * ⚠ The variables are what the browser will see: the default Mantine resolver, with ours on top (the order of
 * `getMergedVariables`), with `var(...)` expanded.
 *
 * ⛔ Mutation proof (local, 2026-10-02): `statusWarning[4]` → `#8a3008` (a dark shade) — the
 * "statusWarning" dark scheme case goes red.
 */
type Scheme = 'light' | 'dark';

function mergedVars(scheme: Scheme): Record<string, string> {
  const full = mergeMantineTheme(DEFAULT_THEME, theme);
  const base = defaultCssVariablesResolver(full);
  const ours = cssVariablesResolver(full);

  return { ...base.variables, ...base[scheme], ...ours.variables, ...ours[scheme] };
}

function deref(vars: Record<string, string>, name: string): string {
  let value = vars[name];

  for (let depth = 0; depth < 10 && value !== undefined; depth++) {
    const ref = /^var\((--[\w-]+)\)$/.exec(value.trim());
    if (ref === null) return value.trim().toLowerCase();
    value = vars[ref[1]!];
  }

  throw new Error(`змінна «${name}» не розгортається в колір`);
}

const variables = [
  '--mantine-color-statusError-text',
  '--mantine-color-statusWarning-text',
  '--mantine-color-statusSuccess-text',
  '--mantine-color-dimmed',
  // Error under a field (`Input.Error`).
  '--mantine-color-error',
] as const;

const cases = variables.flatMap((name) => (['light', 'dark'] as const).map((scheme) => [name, scheme] as const));

describe('голий статусний і приглушений текст — контраст на поверхнях', () => {
  it.each(cases)('%s, схема «%s»: ≥ AA на ground/surface/sunken/raised', (name, scheme) => {
    const text = deref(mergedVars(scheme), name);

    for (const page of ['ground', 'surface', 'sunken', 'raised'] as const) {
      const bg = surfaces[scheme][page];

      expect(contrast(text, bg), `${scheme}: ${name} (${text}) на ${page} (${bg})`).toBeGreaterThanOrEqual(AA.text);
    }
  });
});
