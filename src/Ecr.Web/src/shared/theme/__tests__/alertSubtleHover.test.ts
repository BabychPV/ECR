import { readFileSync } from 'node:fs';
import path from 'node:path';
import { DEFAULT_THEME, defaultCssVariablesResolver, mergeMantineTheme } from '@mantine/core';
import { describe, expect, it } from 'vitest';
import { AA, contrast, flatten } from '../contrast';
import { cssVariablesResolver } from '../cssVariables';
import { surfaces, theme } from '../theme';

/**
 * ✎ debt-1109 b+ (F13 p212, P3): in the dark theme the `subtle` button "Hide rows" in a `light` banner had on hover
 * 4.42:1 — the button's `brand-light-hover` background lay over the banner's `brand-light` background. Now hover in a banner is
 * an underline without a background (`controls.css`), and the text stays on the banner background.
 *
 * ⚠ jsdom does not apply external styles, so the rule is read from the file (like `inspectorSurfaces.test.ts`), and
 * the contrast is computed from the same variables that `cssVariablesResolver` supplies.
 */
const css = readFileSync(path.resolve(process.cwd(), 'src/shared/theme/controls.css'), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');

function dark(): Record<string, string> {
  const full = mergeMantineTheme(DEFAULT_THEME, theme);
  const base = defaultCssVariablesResolver(full);
  const ours = cssVariablesResolver(full);

  return { ...base.variables, ...base.dark, ...ours.variables, ...ours.dark };
}

function deref(vars: Record<string, string>, name: string): string {
  let value = vars[name] ?? '';
  for (let depth = 0; depth < 10; depth++) {
    const ref = /^var\((--[\w-]+)\)$/.exec(value.trim());
    if (ref === null) break;
    value = vars[ref[1] as string] ?? '';
  }

  return value;
}

describe('b+: наведення subtle-кнопки в light-банері темної теми', () => {
  it('правило controls.css: без власного тла, з підкресленням', () => {
    const selector =
      "[data-mantine-color-scheme='dark'] .mantine-Alert-root .mantine-Button-root[data-variant='subtle']:not(:disabled, [data-disabled]):hover";
    const start = css.indexOf(`${selector} {`);

    expect(start, 'немає правила наведення subtle у банері').toBeGreaterThanOrEqual(0);
    const body = css.slice(css.indexOf('{', start) + 1, css.indexOf('}', start));
    expect(body).toMatch(/background\s*:\s*transparent/u);
    expect(body).toMatch(/text-decoration\s*:\s*underline/u);
  });

  it('текст кнопки на тлі банера ≥ 4.5 на кожній поверхні; старий композит (тло наведення поверх банера) — нижче', () => {
    const vars = dark();
    const text = deref(vars, '--mantine-color-brand-light-color');
    let stackedWorst = Infinity;

    for (const page of ['surface', 'raised', 'sunken'] as const) {
      const banner = flatten(deref(vars, '--mantine-color-brand-light'), surfaces.dark[page]);
      expect(contrast(text, banner), `текст на банері поверх ${page}`).toBeGreaterThanOrEqual(AA.text);
      stackedWorst = Math.min(stackedWorst, contrast(text, flatten(deref(vars, '--mantine-color-brand-light-hover'), banner)));
    }

    // This very composite gave 4.42 — which is why the hover background in the banner was removed.
    expect(stackedWorst).toBeLessThan(AA.text);
  });
});
