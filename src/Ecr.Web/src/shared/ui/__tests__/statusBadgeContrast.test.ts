import { describe, expect, it } from 'vitest';
import { DEFAULT_THEME, mergeMantineTheme } from '@mantine/core';
import { AA, contrast, flatten } from '@/shared/theme/contrast';
import { cssVariablesResolver } from '@/shared/theme/cssVariables';
import { theme } from '@/shared/theme/theme';
import { statusTones, toneFills, type StatusTone, type ToneFill } from '@/shared/ui/StatusBadge';

/**
 * `UI-04`, contrast of the status tones (`FV-14.17`).
 *
 * ⛔ What is measured is NOT invented values but the very variables the app gives
 * to the browser: `cssVariablesResolver` is called here for real, with the real
 * theme. A test that rewrote the colours alongside would check its own copy —
 * exactly the defect that `contrast.test.ts` guards `cell-states.css` against.
 *
 * ⛔ And most importantly: «no colour» here is NOT read as «the colour is correct».
 * Every token lookup either returns a value or THROWS with the token's name and
 * scheme. A silent `undefined` would pass through `contrast()` as an exception with no
 * reason or — worse — as a skipped case in the loop.
 */

const resolved = cssVariablesResolver(mergeMantineTheme(DEFAULT_THEME, theme));

const schemes = ['light', 'dark'] as const;
type Scheme = (typeof schemes)[number];

/** The value of the token `var(--ecr-*)` in a scheme — or a named reason for failure. */
function tokenValue(reference: string, scheme: Scheme): string {
  const name = /^var\((--[a-z0-9-]+)\)$/.exec(reference)?.[1];

  if (name === undefined) {
    throw new Error(`тон посилається не на токен теми, а на «${reference}» — ФВ-14.11`);
  }

  // `CSSVariables` is indexed by the template type `--${string}`, not by `string`.
  const value = resolved[scheme][name as `--${string}`];

  if (value === undefined) {
    throw new Error(
      `токен ${name} не оголошений у cssVariablesResolver (схема «${scheme}») — ` +
        'тон лишився БЕЗ кольору, а не з правильним',
    );
  }

  return value;
}

/**
 * The tone's fill — or a named reason why there is none.
 *
 * ⛔ Not `toneFills[tone]` directly: if someone removed a row, the expression would give
 * `undefined`, and accessing its field would be a `TypeError` with no hint of
 * the cause. Here the cause is named in words.
 */
function fillOf(tone: StatusTone): ToneFill {
  const fill: ToneFill | undefined = toneFills[tone];

  if (fill === undefined) {
    throw new Error(`тон «${tone}» не має заливки — колір ЗНИК, а не став правильним`);
  }

  return fill;
}

/** The surfaces the badge actually lies on: the page background and the panel. */
function surfacesOf(scheme: Scheme): readonly [string, string] {
  return [tokenValue('var(--ecr-ground)', scheme), tokenValue('var(--ecr-surface)', scheme)];
}

describe('тони StatusBadge покриті токенами', () => {
  /*
   * ⛔ The first and most important check: the list of tones and the list of fills are
   * THE SAME. If someone removed a row from `toneFills`, the loops below would simply
   * become shorter: none of them would fail, because they iterate what exists.
   */
  it('кожен тон має заливку, і зайвих заливок немає', () => {
    expect(Object.keys(toneFills).sort()).toEqual([...statusTones].sort());
    expect(statusTones).toHaveLength(5);
  });

  it.each(statusTones)('тон «%s» має розв’язний колір в обох схемах', (tone: StatusTone) => {
    const fill = fillOf(tone);

    for (const scheme of schemes) {
      expect(tokenValue(fill.text, scheme)).toMatch(/^#[0-9a-f]{6}$/i);
      expect(tokenValue(fill.bg, scheme)).toMatch(/^#[0-9a-f]{6}$/i);
    }
  });
});

describe('контраст тонів StatusBadge (ФВ-14.17)', () => {
  it.each(statusTones)('«%s»: напис читається на власній заливці — обидві схеми', (tone) => {
    const fill = fillOf(tone);

    for (const scheme of schemes) {
      const text = tokenValue(fill.text, scheme);
      const bg = tokenValue(fill.bg, scheme);

      expect(contrast(text, bg), `${tone}/${scheme}`).toBeGreaterThanOrEqual(AA.text);
    }
  });

  /*
   * ⚠ `quiet` (dense tables) removes the fill — and then the background becomes the PAGE
   * ITSELF. This is a different pair than above, and checking only the fill would mean
   * not checking half of the use cases: `KIT.md` §6.7 puts
   * `quiet` exactly where there are the most badges.
   */
  it.each(statusTones)('«%s»: quiet-напис читається на обох поверхнях обох схем', (tone) => {
    const fill = fillOf(tone);

    for (const scheme of schemes) {
      const text = tokenValue(fill.text, scheme);

      for (const surface of surfacesOf(scheme)) {
        expect(contrast(text, surface), `${tone}/${scheme}/${surface}`).toBeGreaterThanOrEqual(
          AA.text,
        );
      }
    }
  });
});

describe('перевірка не може бути зеленою випадково', () => {
  /*
   * ⚠ Calibration of the ruler — as in `theme/__tests__/contrast.test.ts`: without
   * it a function that always returns 21 would make everything above green.
   */
  it('лінійка дає відомі значення', () => {
    expect(contrast('#000000', '#ffffff')).toBeCloseTo(21, 5);
    expect(contrast('#777777', '#ffffff')).toBeCloseTo(4.48, 2);
  });

  /*
   * ⛔ The other side of the mutation: proof that the threshold here really filters something. This is
   * exactly how the «simple» way to draw neutral and faded tones would look —
   * `variant="light" color="gray"` Mantine. `primaryShade: { light: 6 }`
   * take `gray[6]` (`#868e96`) and put it on its own 10 % fill: ≈2.9:1,
   * i.e. an AA failure. This is the same flaw as `W4.2` (`red`/`orange`) and `Q-262`
   * (`green`), just on grey — and that is why the tones take `--ecr-*`, not
   * the Mantine scale.
   */
  it('відкинутий варіант — gray Mantine — поріг НЕ проходить', () => {
    const gray = DEFAULT_THEME.colors['gray'];
    if (gray === undefined) throw new Error('у Mantine зникла шкала gray — перевірка втратила сенс');

    const grayShade = gray[6];
    if (grayShade === undefined) throw new Error('у шкалі gray немає відтінку 6');

    // Mantine's `light` variant: 10 % of the colour over the page body, the text is the same
    // shade. The composite is computed by the existing `flatten` from `theme/contrast.ts`.
    const composite = flatten(`${grayShade}1a`, tokenValue('var(--ecr-surface)', 'light'));

    expect(contrast(grayShade, composite)).toBeLessThan(AA.text);
  });

  it('токен, якого немає, валить перевірку з НАЗВАНОЮ причиною, а не мовчки', () => {
    expect(() => tokenValue('var(--ecr-no-such-token)', 'light')).toThrow(
      /не оголошений у cssVariablesResolver/,
    );

    expect(() => tokenValue('#c92a2a', 'light')).toThrow(/не на токен теми/);
    expect(() => fillOf('nope' as StatusTone)).toThrow(/колір ЗНИК/);
  });
});
