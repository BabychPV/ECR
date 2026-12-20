import { themeSurface } from './theme';

/**
 * Highlighting palette for the expression language (`FR-9.15a`).
 *
 * ⛔ Lives in `shared/theme` because this is the **only** place in the application where
 * colour literals are allowed (`D-126`, the `no-restricted-syntax` gate). Monaco accepts only
 * hexadecimal strings — its `defineTheme` does not understand CSS variables — and that is
 * why the palette could not stay next to the component.
 *
 * ⚠ What is measured here and what is NOT measured.
 *
 * **Contrast — is measured and is a gate.** Every colour gives ≥ 4.5:1 against the background
 * of its theme (`AA.text`, `FR-14.17`). An unreadable keyword in the editor is
 * not cosmetic: a person cannot see where their formula ends.
 *
 * **Mutual distinguishability — is measured only where colour is the SOLE
 * carrier.** This distinguishes the palette from cell states (`D-144`), where colour carried everything
 * and so every pair was checked for ΔE00 in three dichromacy simulations. Here
 * `CST.`, `!`, `@` and `HDR.` are named by the text itself: they cannot be confused with anything
 * even in full greyscale, and colour only speeds up reading.
 *
 * ⛔ There is one exception and it is genuine: **row key versus number**. In `[7001001]` and
 * in `1.5` inside a predicate the digits are the same, and which is a name and which a quantity
 * is told ONLY by colour. So this pair is separated by hue (purple versus blue)
 * and checked for ΔE00.
 */

/** Token classes painted by the highlighting. */
export interface ExpressionPalette {
  /** Editor background — what the contrast is computed against. */
  readonly background: string;
  /** Main text. */
  readonly foreground: string;
  /** `AND`, `OR`, `NOT`, `WHERE`, `Period`. */
  readonly keyword: string;
  /** Dialect function names. */
  readonly predefined: string;
  /** String literal. */
  readonly string: string;
  /** A number and `TRUE` / `FALSE` / `NULL`. */
  readonly number: string;
  /** Methodology constant — `CST.`. */
  readonly constant: string;
  /** Source row argument — `@`. */
  readonly variable: string;
  /** Reference to another formula of the version — `!`. */
  readonly tag: string;
  /** Document header field — `HDR.`. */
  readonly attribute: string;
  /** Row code and key inside square brackets. */
  readonly type: string;
  /** Operators and separators. */
  readonly operator: string;
  /** A symbol that does not exist in the language at all. */
  readonly invalid: string;
}

/** Light palette. */
export const expressionLight: ExpressionPalette = {
  background: themeSurface.light.body,
  foreground: '#1f1f1f',
  keyword: '#7b1fa2',
  predefined: '#8a4b00',
  string: '#0a6640',
  number: '#0a4a98',
  constant: '#6a1b9a',
  variable: '#a03000',
  tag: '#00695c',
  attribute: '#00588a',
  type: '#8a1c5c',
  operator: '#444444',
  invalid: '#b3170c',
};

/** Dark palette. */
export const expressionDark: ExpressionPalette = {
  background: themeSurface.dark.body,
  foreground: '#e0e0e0',
  keyword: '#d4a0ff',
  predefined: '#f0b96b',
  string: '#7fd6a8',
  number: '#9fd0ff',
  constant: '#c58fff',
  variable: '#ffab7a',
  tag: '#66d9c8',
  attribute: '#7fc9f0',
  type: '#f09ac8',
  operator: '#b0b0b0',
  invalid: '#ff8f7a',
};

/** Colours that must be readable against the background of their theme. */
export const paletteTokens = [
  'foreground',
  'keyword',
  'predefined',
  'string',
  'number',
  'constant',
  'variable',
  'tag',
  'attribute',
  'type',
  'operator',
  'invalid',
] as const satisfies readonly (keyof ExpressionPalette)[];

/**
 * Monaco rules: token class → colour.
 *
 * ⚠ Monaco expects the colour **without** the hash. With it the theme is applied silently and
 * without effect — no error in the console, just black text, and the cause
 * is sought in the tokenizer.
 */
export function monacoRules(
  palette: ExpressionPalette,
): readonly { token: string; foreground: string; fontStyle?: string }[] {
  const bare = (color: string): string => color.replace('#', '');

  return [
    { token: 'keyword', foreground: bare(palette.keyword) },
    { token: 'predefined', foreground: bare(palette.predefined) },
    { token: 'string', foreground: bare(palette.string) },
    { token: 'string.quote', foreground: bare(palette.string) },
    { token: 'string.escape', foreground: bare(palette.string), fontStyle: 'bold' },
    { token: 'number', foreground: bare(palette.number) },
    { token: 'number.float', foreground: bare(palette.number) },
    { token: 'constant.language', foreground: bare(palette.number) },
    { token: 'constant', foreground: bare(palette.constant) },
    { token: 'variable', foreground: bare(palette.variable) },
    { token: 'variable.predefined', foreground: bare(palette.variable) },
    { token: 'tag', foreground: bare(palette.tag) },
    { token: 'attribute.name', foreground: bare(palette.attribute) },
    { token: 'type.identifier', foreground: bare(palette.type) },
    { token: 'identifier', foreground: bare(palette.foreground) },
    { token: 'operator', foreground: bare(palette.operator) },
    { token: 'delimiter', foreground: bare(palette.operator) },
    { token: 'delimiter.square', foreground: bare(palette.operator) },
    { token: 'delimiter.parenthesis', foreground: bare(palette.operator) },
    { token: 'invalid', foreground: bare(palette.invalid), fontStyle: 'underline' },
  ];
}
