import { describe, expect, it } from 'vitest';
import { AA, contrast } from '../contrast';
import { deltaE00 } from '../colorScience';
import {
  expressionDark,
  expressionLight,
  monacoRules,
  paletteTokens,
  type ExpressionPalette,
} from '../expressionTheme';

/**
 * Expression highlighting palette (`FR-9.15a`, `FR-14.17`).
 *
 * ⛔ Computation, not the eye. An unreadable keyword in the editor is not
 * cosmetics: the person cannot see where their formula ends and edits the wrong place.
 */

describe.each([
  ['світла', expressionLight],
  ['темна', expressionDark],
])('%s тема: кожен колір читається', (_name, palette: ExpressionPalette) => {
  it.each(paletteTokens)('%s дає щонайменше AA проти тла', (token) => {
    expect(contrast(palette[token], palette.background)).toBeGreaterThanOrEqual(AA.text);
  });
});

describe('ключ рядка проти числа', () => {
  // ⛔ The only pair where colour is the ONLY carrier of meaning. In `[7001001]` and in `1.5`
  // inside a predicate the digits are the same, and which of them is a name and which a quantity
  // is told only by colour. The other prefixes (`CST.`, `!`, `@`, `HDR.`) are named by the
  // text itself, and there colour only speeds up reading.
  //
  // ⚠ The same threshold as for cell states (`D-144`): ΔE00 ≥ 20 under
  // normal vision. Below that two colours read as shades of one.
  it.each([
    ['світла', expressionLight],
    ['темна', expressionDark],
  ])('%s тема розводить їх за тоном', (_name, palette: ExpressionPalette) => {
    expect(deltaE00(palette.type, palette.number)).toBeGreaterThanOrEqual(20);
  });
});

describe('правила для Monaco', () => {
  it('кольори віддаються без решітки', () => {
    // ⛔ With the `#` sign Monaco applies the theme SILENTLY and with no effect: no error
    // and no warning, just black text. The cause would be sought in the tokenizer.
    for (const rule of monacoRules(expressionLight)) {
      expect(rule.foreground).toMatch(/^[0-9a-f]{6}$/);
    }
  });

  it('кожен клас токена з підсвічування має правило', () => {
    // ⚠ A class without a rule is not an error: it simply stays the text colour.
    // That is exactly why the omission has to be caught by a test: on screen it looks like
    // "for some reason it is not highlighted", not like something broken.
    const covered = new Set(monacoRules(expressionLight).map((rule) => rule.token));

    expect([...covered]).toEqual(
      expect.arrayContaining([
        'keyword',
        'predefined',
        'string',
        'number',
        'constant',
        'variable',
        'tag',
        'attribute.name',
        'type.identifier',
        'operator',
        'invalid',
      ]),
    );
  });
});
