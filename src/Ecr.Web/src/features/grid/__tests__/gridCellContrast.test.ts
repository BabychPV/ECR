import { describe, it, expect } from 'vitest';
import { AA, contrast, flatten } from '@/shared/theme/contrast';
import { cellState, themeSurface } from '@/shared/theme/theme';
import {
  AppCss,
  PackageCss,
  declared,
  gridCascade,
  parseCss,
  resolveVar,
  type El,
} from './cssCascade';

/**
 * Text contrast in a LIVE grid cell (`FR-14.17`, `FR-14.18`).
 *
 * ⛔ Why this test was missing and what exactly was overlooked. `contrast.test.ts`
 * checked the pair "state background" + `themeSurface[scheme].text` - i.e. it ASSUMED
 * that the cell text color is set by our theme. It is not: it is set by the package
 * (`revo-grid[theme=compact] revogr-data .rgCell { color: rgba(0,0,0,0.87) }`),
 * and in the dark theme this gave **1.35:1** on the `#242424` background. The value entered by the operator
 * was practically invisible, while the computed one read perfectly, because the package
 * sets `.rgCell.disabled { background-color: #f7f7f7 }` (a light background in the
 * DARK theme). The result was inverted: you could see what cannot be changed, and
 * could not see what was just entered.
 *
 * ⛔ A second defect of the same root: `#f7f7f7` from `.rgCell.disabled` has
 * specificity (0,3,2) against (0,1,0) in `.ecr-cell--calculated`, so the STATE fill
 * lost to the package altogether. Five states, measured and separated by
 * ΔE00 in `theme.ts`, merged into one gray on readonly cells.
 *
 * ⚠ axe cannot help here in principle: the `color-contrast` rule paints the
 * element onto a `<canvas>`, which does not exist in jsdom (`test/a11y.ts`). So the proof is
 * a computation over the stylesheets THEMSELVES, including the one that lies in
 * `node_modules`.
 */

const Schemes = ['light', 'dark'] as const;
type Scheme = (typeof Schemes)[number];

/** `readOnly` → `read-only`. */
function kebab(name: string): string {
  return name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);
}

/**
 * Cells for which RevoGrid adds its own `disabled` class
 * (`column.service.js`: `{ [DISABLED_CLASS]: this.isReadOnly(r, c) }`).
 * These two states mean "the server did not allow editing".
 */
const DisabledStates = new Set(['readOnly', 'calculated']);

const StateNames = Object.keys(cellState) as (keyof typeof cellState)[];

/** Document root: the scheme is set by Mantine as an attribute on `<html>`. */
function rootOf(scheme: Scheme): El {
  return {
    tag: 'html',
    isRoot: true,
    attrs: { 'data-mantine-color-scheme': scheme },
  };
}

/**
 * The cell's ancestor chain is exactly what RevoGrid builds.
 *
 * ⚠ The `ecr-cell` class is deliberately absent for a cell WITHOUT state: `gridColumns`
 * in `DocumentGrid.tsx` returns an empty `cellProperties` (`return {}`) when
 * there is no state, marker, or author style. Exactly such a cell -
 * an ordinary editable one - was measured at 1.35:1, so an override
 * that relies on `.ecr-cell` would not have touched it.
 */
function cellChain(scheme: Scheme, state: keyof typeof cellState | null): El[] {
  const classes = ['rgCell'];
  if (state !== null) classes.push('ecr-cell', `ecr-cell--${kebab(state)}`);
  if (state !== null && DisabledStates.has(state)) classes.push('disabled');

  return [
    rootOf(scheme),
    { tag: 'revo-grid', attrs: { theme: 'compact' } },
    { tag: 'revogr-data' },
    { tag: 'div', classes: ['rgRow'] },
    { tag: 'div', classes },
  ];
}

/** Actual text color and cell background after the cascade. */
function paint(
  rules: ReturnType<typeof gridCascade>,
  scheme: Scheme,
  state: keyof typeof cellState | null,
): { text: string; background: string } {
  const chain = cellChain(scheme, state);
  const root = rootOf(scheme);
  const surface = themeSurface[scheme];

  const rawBackground = declared(rules, chain, 'background-color');
  const background = flatten(
    rawBackground === null ? surface.body : (resolveVar(rules, root, rawBackground) ?? surface.body),
    surface.body,
  );

  // Color not declared - inherited from the page body, which Mantine paints.
  const rawText = declared(rules, chain, 'color');
  const text = flatten(
    rawText === null ? surface.text : (resolveVar(rules, root, rawText) ?? surface.text),
    background,
  );

  return { text, background };
}

describe('Контраст тексту в комірці сітки (ФВ-14.17)', () => {
  const rules = gridCascade();

  describe.each(Schemes)('схема «%s»', (scheme) => {
    it('звичайна редагована комірка: текст оператора читається', () => {
      const { text, background } = paint(rules, scheme, null);

      expect(contrast(text, background), `${text} на ${background}`).toBeGreaterThanOrEqual(
        AA.text,
      );
    });

    it.each(StateNames)('комірка в стані «%s»: текст читається', (name) => {
      const { text, background } = paint(rules, scheme, name);

      expect(contrast(text, background), `${text} на ${background}`).toBeGreaterThanOrEqual(
        AA.text,
      );
    });

    it.each(StateNames)('заливка стану «%s» переживає власні стилі RevoGrid', (name) => {
      // ⛔ Not cosmetic: without this `readOnly` and `calculated` got
      // `#f7f7f7` from `.rgCell.disabled` in BOTH themes, i.e. two different states
      // looked the same, and all the work on separating the palette by ΔE00
      // (`theme.ts`, `D-144`) did not apply to them at all.
      expect(paint(rules, scheme, name).background).toBe(cellState[name][scheme].bg);
    });

    it('редактор комірки: те, що оператор ДРУКУЄ, теж читається', () => {
      // `revogr-edit` is an overlay NEXT TO the cell, not inside it, so
      // the state class does not affect it, while the package sets `background-color: #fff`
      // on it permanently. In the dark theme the inherited `#c9c9c9` on white gave 1.66:1.
      const root = rootOf(scheme);
      const surface = themeSurface[scheme];
      const editor: El[] = [root, { tag: 'revo-grid', attrs: { theme: 'compact' } }, { tag: 'revogr-edit' }];
      const input: El[] = [...editor, { tag: 'input' }];

      const rawBackground = declared(rules, input, 'background-color')
        ?? declared(rules, editor, 'background-color');
      const background = flatten(
        rawBackground === null ? surface.body : (resolveVar(rules, root, rawBackground) ?? surface.body),
        surface.body,
      );

      const rawText = declared(rules, input, 'color') ?? declared(rules, editor, 'color');
      const text = flatten(
        rawText === null ? surface.text : (resolveVar(rules, root, rawText) ?? surface.text),
        background,
      );

      expect(contrast(text, background), `${text} на ${background}`).toBeGreaterThanOrEqual(
        AA.text,
      );
    });
  });

  /**
   * Calibration of the check itself. Without it the test could be green because
   * the resolver finds nothing, not because the contrast is fixed.
   */
  it('контроль: самого пакета досі не досить — саме наш CSS тримає гейт', () => {
    // The cascade WITHOUT our stylesheet - i.e. what it was before this
    // fix. If someone ever removes the override from
    // `cell-states.css`, the tests above will go red, and this line will explain why.
    const packageOnly = parseCss(PackageCss);
    const chain = cellChain('dark', null);

    // RevoGrid 4.35 no longer hardcodes `rgba(0, 0, 0, 0.87)` on the cell: it sets `var(--rg-theme-text)`, declared on
    // `revo-grid` as `var(--revo-grid-text, black)` (the `compact` theme is the light scheme). The guarantee is the same:
    // the package alone paints the operator's text dark on the dark body.
    const rawText = declared(packageOnly, chain, 'color') ?? '';
    expect(rawText).toBe('var(--rg-theme-text)');
    expect(resolveVar(packageOnly, chain, rawText)).toBe('black');

    const onDarkBody = flatten('#000000', themeSurface.dark.body);
    expect(contrast(onDarkBody, themeSurface.dark.body)).toBeCloseTo(1.35, 1);

    // And the state fill likewise lost to the package: `.rgCell.disabled` (4.11: `#f7f7f7`; 4.35: the theme variable
    // `--rg-theme-cell-disabled-bg`, a translucent gray) - one fill for every read-only state.
    const calculated = cellChain('dark', 'calculated');
    const rawFill = declared(packageOnly, calculated, 'background-color') ?? '';
    expect(resolveVar(packageOnly, calculated, rawFill)).toBe('rgba(0, 0, 0, 0.07)');

    // Our stylesheet exists and overrides both declarations.
    expect(parseCss(AppCss).length).toBeGreaterThan(0);
  });
});
