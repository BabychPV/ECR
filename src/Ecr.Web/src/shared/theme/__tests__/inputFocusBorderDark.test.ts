import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { DEFAULT_THEME, mergeMantineTheme } from '@mantine/core';
import { AA, contrast } from '../contrast';
import { cssVariablesResolver } from '../cssVariables';
import { brand, theme } from '../theme';

/**
 * The backgrounds on which, in the Mantine dark theme, a field/menu sits: Paper and the `default` field (dark-6), the `filled` field
 * (dark-5), the page background (dark-7), a menu item on hover (dark-5).
 */
const DarkFieldBackgrounds = ['#2e2e2e', '#3b3b3b', '#242424'] as const;

describe('T2-05: --ecr-focus (реальний вивід резолвера) у Dark ≥ 3:1 на фонах полів', () => {
  const out = cssVariablesResolver(mergeMantineTheme(DEFAULT_THEME, theme));
  const focus = out.dark['--ecr-focus'];

  it.each(DarkFieldBackgrounds)('на %s', (bg) => {
    expect(focus, 'резолвер не віддав --ecr-focus для dark').toBeTruthy();
    expect(contrast(focus ?? '', bg)).toBeGreaterThanOrEqual(AA.nonText);
  });
});

/**
 * T2-05: the focused field border in the dark theme was `brand[5]` (#5558c8) on the Paper/menu surface `#2e2e2e` —
 * 2.34:1 (< 3:1, WCAG 1.4.11). Mantine fields suppress `outline` and change only the border colour, so the ring from
 * `motion.css` does not apply to them; the rule `--input-bd: var(--ecr-focus)` gives them `brand[4]`.
 */

/** `--mantine-color-dark-6` — the fill of Paper, the menu and the field itself in the Mantine dark theme. */
const DarkPaper = '#2e2e2e';

const css = readFileSync(path.resolve(process.cwd(), 'src/shared/theme/motion.css'), 'utf8').replace(
  /\/\*[\s\S]*?\*\//g,
  '',
);

describe('T2-05: рамка поля у фокусі, темна тема', () => {
  it('першопричина виміряна: колір рамки за замовчуванням — нижче 3:1, колір кільця — вище', () => {
    // brand[5] — `--mantine-primary-color-filled` in the dark scheme (primaryShade.dark = 5).
    expect(contrast(brand[5] ?? '', DarkPaper)).toBeLessThan(AA.nonText);
    // brand[4] — `--ecr-focus` in the dark scheme.
    expect(contrast(brand[4] ?? '', DarkPaper)).toBeGreaterThanOrEqual(AA.nonText);
  });

  it('поле у фокусі бере --ecr-focus для рамки', () => {
    expect(css).toMatch(
      /:root\[data-mantine-color-scheme='dark'\]\s+\.mantine-Input-input:focus,\s*:root\[data-mantine-color-scheme='dark'\]\s+\.mantine-Input-input:focus-within\s*\{\s*--input-bd:\s*var\(--ecr-focus\);\s*\}/,
    );
  });

  it('поле з помилкою лишається червоним у фокусі (специфічніше правило повертає колір помилки)', () => {
    expect(css).toMatch(
      /:root\[data-mantine-color-scheme='dark'\]\s+\[data-error\]\s+\.mantine-Input-input:focus[^{]*\{\s*--input-bd:\s*var\(--mantine-color-error\);\s*\}/,
    );
  });
});
