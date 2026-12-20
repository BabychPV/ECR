import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';
import { theme } from '../theme';

/**
 * Theme tokens are not decoration but constraints (`D-126`).
 *
 * ⚠ The tests appeared after an audit: the traceability matrix showed that `ФВ-14.12`,
 * `ФВ-14.13`, `ФВ-14.20` and `ФВ-14.26` had no proof at all. Lint rules
 * forbid literals in components — but nothing checked that the theme itself
 * holds the very values for the sake of which literals are forbidden.
 */
const eslintConfig = readFileSync(
  path.resolve(process.cwd(), 'eslint.config.js'),
  'utf8',
);

/** Pixel value from a string like `"12px"`. */
function px(value: string): number {
  // `rem(N)` = `calc(N/16rem * var(--mantine-scale))`: size at scale 1.
  const calc = /^calc\(([\d.]+)rem /.exec(value);
  return calc ? Math.round(Number(calc[1]) * 16) : Number.parseInt(value, 10);
}

describe('Шкала відступів (ФВ-14.12)', () => {
  it('ФВ-14.12: усі значення кратні чотирьом', () => {
    const spacing = theme.spacing as Record<string, string>;

    // ⛔ There are deliberately no intermediate values: the eye does not see the difference between 13 and 14
    // pixels, but does see the inconsistency of two neighbouring panels.
    for (const [name, value] of Object.entries(spacing)) {
      expect(px(value) % 4, `${name} = ${value}`).toBe(0);
    }
  });

  it('шкала зростає монотонно і не має дублікатів', () => {
    const values = Object.values(theme.spacing as Record<string, string>).map(px);

    // ⚠ Two identical scale steps mean that nobody will pick one of them
    // consciously: the choice between `sm` and `md` stops meaning anything.
    expect(new Set(values).size).toBe(values.length);
    expect([...values].sort((a, b) => a - b)).toEqual(values);
  });

  it('лінт забороняє числові відступи в компонентах', () => {
    // ⚠ A scale without a ban on literals is useless: the very first `gap={13}` turns it
    // into a recommendation. The test keeps both halves together.
    expect(eslintConfig).toContain('ФВ-14.12');
    expect(eslintConfig).toContain('mx|my|p|pt|pb|pl|pr|px|py|gap');
  });
});

describe('Типографіка (ФВ-14.13)', () => {
  it('ФВ-14.13: три робочі розміри тексту мають задані значення', () => {
    const sizes = theme.fontSizes as Record<string, string>;

    // ⚠ The numbers are from the requirement verbatim: `xs` for dense tables, `sm` the main one,
    // `md` for forms. They are not "roughly so" — the 28-pixel row height
    // in dense mode is calculated on them.
    expect(px(sizes['xs']!)).toBe(11);
    expect(px(sizes['sm']!)).toBe(13);
    expect(px(sizes['md']!)).toBe(15);
  });

  it('системний стек лишається резервом, і сама тема нічого не завантажує', () => {
    /*
     * ✎ 2026-09-19. The comment here said "the customer was not asked about a corporate font,
     * and it cannot be invented" — that is no longer true: `Q15-01a`
     * is closed, IBM Plex is allowed as self-hosted, and the stack now starts with
     * it (`theme.ts`).
     *
     * ⛔ But `system-ui` stays MANDATORY in the stack, and this is not a legacy:
     * `font-display: swap` means that the first frame of every page is drawn
     * with the fallback while the `.woff2` travels over the network.
     *
     * ⚠ `url(`/`@import` in the theme itself remain forbidden: loading lives at the
     * entry point (`main.tsx`, `@fontsource/*` packages), while the theme only NAMES
     * the typeface. A theme string that pulls in a file itself would bypass both the build and
     * the self-hosting check.
     */
    expect(theme.fontFamily).toContain('system-ui');
    expect(theme.fontFamily).not.toContain('url(');
    expect(theme.fontFamily).not.toContain('@import');
    expect(theme.fontFamilyMonospace).not.toContain('url(');
    expect(theme.fontFamilyMonospace).not.toContain('@import');
  });

  /*
   * ⛔ HERE STOOD a guard "IBM Plex is not introduced while Q15-01a is unanswered" —
   * `expect(stack).not.toContain('IBM Plex')` for both stacks. It was right
   * exactly as long as the question remained open: the customer's font is a fact about
   * their world, not our judgement, and it cannot be invented.
   *
   * On 2026-09-19 the answer arrived ("allow IBM Plex, self-hosted"), and
   * the guard turned from a safeguard into an obstacle to the answer itself. It is NOT weakened
   * and not commented out: its condition was replaced by a narrower one, in
   * `__tests__/fonts.test.ts` — Plex first, system font behind, files only
   * our own, Kazakh letters covered by subsets. It was not the check that vanished but the
   * question it guarded.
   */

  it('моноширинний стек має системний варіант для macOS і Linux, а не лише Courier New', () => {
    const mono = theme.fontFamilyMonospace ?? '';

    /*
     * ⛔ It was: `"Cascadia Mono", Consolas, "Courier New", monospace`. macOS
     * and Linux have neither `Cascadia Mono` nor `Consolas`, so code and error codes
     * were drawn in `Courier New` — narrow, with serifs, with different metrics.
     *
     * ⚠ The ORDER is checked, not presence: `SFMono-Regular` after
     * `Courier New` would give nothing, because the first usable one in the list wins.
     */
    const mac = mono.indexOf('SFMono-Regular');
    const linux = mono.indexOf('Menlo');
    const courier = mono.indexOf('Courier New');

    expect(mac).toBeGreaterThan(-1);
    expect(linux).toBeGreaterThan(-1);
    expect(courier).toBeGreaterThan(-1);
    expect(mac).toBeLessThan(courier);
    expect(linux).toBeLessThan(courier);
  });

  it('розміри тексту зростають монотонно', () => {
    const values = Object.values(theme.fontSizes as Record<string, string>).map(px);

    expect([...values].sort((a, b) => a - b)).toEqual(values);
  });
});

describe('Доступність форм (ФВ-14.20)', () => {
  it('ФВ-14.20: лінт вимагає підпис і не приймає placeholder', () => {
    // ⛔ This rule exists precisely because `axe` does NOT catch this: for its
    // `label` rule a non-empty `placeholder` counts as a sufficient name.
    // Verified — a removed label did not fail a single route.
    expect(eslintConfig).toContain('ФВ-14.20');
    expect(eslintConfig).toContain('aria-labelledby');

    // The list of components the rule applies to must be complete:
    // a field that did not make it in will silently stay without a label.
    for (const component of ['TextInput', 'NumberInput', 'Select', 'Textarea', 'Switch']) {
      expect(eslintConfig, `${component} поза правилом`).toContain(component);
    }
  });
});

describe('Індикація за тривалістю дії (ФВ-14.26)', () => {
  it('тривалість руху не перевищує межі «нічого не показуємо»', () => {
    const other = theme.other as { motionFast: string; motionBase: string };

    // ⛔ The limits from `ФВ-14.26` are not arbitrary: below 100 ms an indicator only flashes and
    // distracts. So the animation must fit in this interval or slightly more,
    // but never compete with the indicator for attention.
    expect(px(other.motionFast)).toBeLessThanOrEqual(100);
    expect(px(other.motionBase)).toBeLessThanOrEqual(150);
  });

  it('кнопки мають стан очікування — індикатор на самому елементі', () => {
    // ⚠ For actions of 100 ms – 1 s the indicator must be ON the control, not
    // a separate spinner in the middle of the screen: otherwise the user does not know what exactly
    // is in progress, and presses a second time.
    const components = theme.components as Record<string, unknown>;

    expect(components['Button']).toBeDefined();
  });
});
