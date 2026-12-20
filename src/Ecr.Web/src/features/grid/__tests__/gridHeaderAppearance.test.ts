import { describe, it, expect } from 'vitest';
import { AA, contrast } from '@/shared/theme/contrast';
import { surfaces, themeSurface } from '@/shared/theme/theme';
import { declared, gridCascade, type El } from './cssCascade';

/**
 * The document grid header reads as a header (`U-04`).
 *
 * ⛔ What exactly was broken. In the browser on a live document `.rgHeaderCell` had
 * `background-color: rgba(0, 0, 0, 0)` and `border-bottom: 0px none` — so the only thing
 * distinguishing it from a data row was the package's `font-weight: 600`. For comparison,
 * the regular `<th>` of this same app (document list, units, templates) have
 * a fill plus weight 700. The mechanism itself was not missing: the header of the SELECTED
 * column is filled by the package itself (`.rgHeaderCell.focused-cell`), so what was missing
 * was precisely the REST STATE.
 *
 * ⛔ The proof is a computation over the style sheets THEMSELVES, including two that
 * live in `node_modules`, using the same cascade resolver that already proves
 * cell contrast (`gridCellContrast.test.ts`). Rendering would not help here:
 * jsdom does not implement specificity-based cascade for arbitrary selectors, and it is
 * specificity that decides here — the Stencil style insertion order relative to our
 * bundle is not guaranteed, so our rule must win STRICTLY.
 */

const Schemes = ['light', 'dark'] as const;
type Scheme = (typeof Schemes)[number];

/**
 * The value of the theme token used in the rule.
 *
 * ⛔ Not a copy of a colour next to the test: the very `surfaces` fields that
 * `cssVariables.ts` emits under these names. These two lists have no right to
 * diverge — otherwise the test would measure a colour that is not on screen, exactly the
 * defect `gridCellContrast.test.ts` has already caught once.
 */
const TokenValue: Record<string, (scheme: Scheme) => string> = {
  '--ecr-sunken': (scheme) => surfaces[scheme].sunken,
  '--ecr-text': (scheme) => surfaces[scheme].text,
  '--ecr-border-strong': (scheme) => surfaces[scheme].borderStrong,
  '--ecr-accent-soft': (scheme) => surfaces[scheme].accentSoft,
};

/** `var(--ecr-x)` → theme colour; anything else is a test error, not "nothing". */
function colorOf(value: string | null, scheme: Scheme): string {
  const token = /^var\(\s*(--[\w-]+)\s*\)$/.exec((value ?? '').trim())?.[1] ?? '';
  const resolve = TokenValue[token];

  expect(resolve, `оголошення «${String(value)}» — не токен теми`).toBeDefined();

  return (resolve as (s: Scheme) => string)(scheme);
}

/** Document root: Mantine sets the scheme via an attribute on `<html>`. */
function rootOf(scheme: Scheme): El {
  return { tag: 'html', isRoot: true, attrs: { 'data-mantine-color-scheme': scheme } };
}

/**
 * Ancestor chain of a header cell — exactly what RevoGrid builds
 * (`header-cell-renderer.js` inside `revogr-header`).
 */
function headerChain(scheme: Scheme, focused: boolean): El[] {
  const classes = ['rgHeaderCell'];
  if (focused) classes.push('focused-cell');

  return [
    rootOf(scheme),
    { tag: 'revo-grid', attrs: { theme: 'compact' } },
    { tag: 'revogr-header' },
    { tag: 'div', classes: ['header-rgRow'] },
    { tag: 'div', classes },
  ];
}

describe('Шапка сітки документа (U-04)', () => {
  const rules = gridCascade();

  describe.each(Schemes)('схема «%s»', (scheme) => {
    it('у спокої має заливку, а не прозорість', () => {
      const background = declared(rules, headerChain(scheme, false), 'background-color');

      expect(background, 'заливки шапки в спокої немає').not.toBeNull();
      expect(colorOf(background, scheme)).not.toBe(themeSurface[scheme].body);
    });

    it('у спокої має нижню межу, а не `0px none`', () => {
      const border = declared(rules, headerChain(scheme, false), 'border-bottom');

      expect(border, 'нижньої межі шапки немає').not.toBeNull();
      expect(border).toMatch(/^[1-9]\d*px\s+solid\s/);
    });

    it('важча за рядок даних', () => {
      const weight = declared(rules, headerChain(scheme, false), 'font-weight');

      // 600 is the PACKAGE's weight, which turned out to be insufficient on its own; the rest
      // of the app (`<th>`) already uses 700.
      expect(Number(weight ?? '400')).toBeGreaterThanOrEqual(700);
    });

    it('нижня межа відокремлює шапку видимо: ≥ 3:1 і до заливки шапки, і до поверхні даних', () => {
      const chain = headerChain(scheme, false);
      const line = colorOf(declared(rules, chain, 'border-bottom')?.split(/\s+/).slice(2).join(' ') ?? null, scheme);
      const fill = colorOf(declared(rules, chain, 'background-color'), scheme);

      expect(contrast(line, fill), `${line} на ${fill}`).toBeGreaterThanOrEqual(AA.nonText);
      expect(
        contrast(line, themeSurface[scheme].body),
        `${line} на ${themeSurface[scheme].body}`,
      ).toBeGreaterThanOrEqual(AA.nonText);
    });

    it('текст заголовка читається на власній заливці', () => {
      const chain = headerChain(scheme, false);
      const text = colorOf(declared(rules, chain, 'color'), scheme);
      const fill = colorOf(declared(rules, chain, 'background-color'), scheme);

      expect(contrast(text, fill), `${text} на ${fill}`).toBeGreaterThanOrEqual(AA.text);
    });

    /*
     * ⛔ The most important assertion in the file: the new rest fill must not eat
     * the signal of the SELECTED column. The package rule for the selected one
     * (`revo-grid[theme=compact] revogr-header .rgHeaderCell.focused-cell`)
     * has specificity EQUAL to our rest rule — so without its own
     * override the winner would depend on style insertion order, which
     * nobody guarantees.
     */
    it('обране лишається помітним поверх заливки спокою', () => {
      const focused = headerChain(scheme, true);
      const rest = headerChain(scheme, false);

      const focusedFill = colorOf(declared(rules, focused, 'background-color'), scheme);
      const restFill = colorOf(declared(rules, rest, 'background-color'), scheme);

      expect(focusedFill).not.toBe(restFill);

      // A second carrier, not the fill alone: the difference between two surfaces is small, while
      // an accent line stays readable even after a screenshot is desaturated.
      const focusedLine = declared(rules, focused, 'border-bottom-color');
      const restLine = declared(rules, rest, 'border-bottom');

      expect(focusedLine, 'колір лінії обраної колонки не перевизначено').not.toBeNull();
      expect(restLine).not.toContain(focusedLine ?? '');
    });
  });
});
