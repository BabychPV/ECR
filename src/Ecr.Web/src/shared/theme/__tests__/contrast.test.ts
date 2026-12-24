import { readFileSync } from 'node:fs';
import path from 'node:path';
import { DEFAULT_THEME, defaultCssVariablesResolver, mergeMantineTheme } from '@mantine/core';
import { describe, it, expect } from 'vitest';
import { AA, contrast, flatten, parseColor } from '../contrast';
import { cssVariablesResolver } from '../cssVariables';
import {
  brand,
  brandTextOnDark,
  cellRequired,
  cellSinceSubmission,
  cellState,
  statusError,
  statusSuccess,
  statusWarning,
  surfaces,
  theme,
  themeSurface,
} from '../theme';
import { policyCalendarPalette } from '../policyCalendarPalette';

// ⚠ Path from the project root, not from import.meta.url: under jsdom
// it has no file: scheme, and fileURLToPath throws.
const css = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/cell-states.css'),
  'utf8',
);

/** Value of a CSS variable in the given block. */
function cssVar(name: string, scheme: 'light' | 'dark'): string | null {
  // Light values are in `:root`, dark ones in the `[data-mantine-color-scheme='dark']` block.
  const blocks = css.split(':root');
  const block = blocks.find((b) =>
    scheme === 'dark' ? b.includes("data-mantine-color-scheme='dark'") : b.trimStart().startsWith('{'),
  );

  return block?.match(new RegExp(`${name}:\\s*(#[0-9a-f]{3,8})`, 'i'))?.[1]?.toLowerCase() ?? null;
}

/** `readOnly` → `read-only`. */
function kebab(name: string): string {
  return name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);
}

const names = Object.keys(cellState) as (keyof typeof cellState)[];

describe('Контраст токенів (ФВ-14.17)', () => {
  it.each(names)('текст читається в комірці «%s» в обох темах', (name) => {
    const token = cellState[name];

    // ⛔ EVERY theme is checked separately. A dark theme made by inverting the
    // light one yields formally "the same" colors and fails contrast: `#fff8e1`
    // glows on a dark background instead of marking.
    expect(contrast(token.light.bg, themeSurface.light.text)).toBeGreaterThanOrEqual(AA.text);
    expect(contrast(token.dark.bg, themeSurface.dark.text)).toBeGreaterThanOrEqual(AA.text);
  });

  it.each(names)('лінія стану «%s» видна на обох фонах, з якими межує', (name) => {
    const token = cellState[name];

    // ⛔ The line borders TWO backgrounds: its own cell and the neighbouring one (i.e. the page
    // background). Checking only against its own background would have missed the original
    // `#f0b429`, which gave 1.8:1 against white.
    expect(contrast(token.light.line, token.light.bg)).toBeGreaterThanOrEqual(AA.nonText);
    expect(contrast(token.light.line, themeSurface.light.body)).toBeGreaterThanOrEqual(AA.nonText);
    expect(contrast(token.dark.line, token.dark.bg)).toBeGreaterThanOrEqual(AA.nonText);
    expect(contrast(token.dark.line, themeSurface.dark.body)).toBeGreaterThanOrEqual(AA.nonText);
  });

  it('ФВ-14.17: кільце фокуса контрастне в обох темах', () => {
    // `brand[6]` in light, `brand[4]` in dark — as set in `motion.css`
    // (`--mantine-color-brand-6` / `--mantine-color-brand-4`). Taken from
    // `theme.ts`, not as a literal: otherwise replacing the placeholder palette with
    // the NCOC brand one would not move this test an inch, and it would silently check
    // the contrast of a color that no longer exists in the app.
    expect(contrast(brand[6], themeSurface.light.body)).toBeGreaterThanOrEqual(AA.nonText);
    expect(contrast(brand[4], themeSurface.dark.body)).toBeGreaterThanOrEqual(AA.nonText);
  });

  /**
   * FR-14.17: the label on the primary button fill is readable in both themes.
   *
   * ⛔ This check did NOT EXIST, and that came to light when replacing the placeholder
   * palette with the brand one (2026-09-17). `primaryShade: { light: 6, dark: 5 }`
   * means that `variant="filled"` — i.e. every "Save",
   * "Publish", "Submit" button — puts WHITE text on `brand[6]` in the light theme
   * and on `brand[5]` in the dark one. No test measured this pair: the gate above
   * guards only the focus ring, which has a lower threshold (`nonText`, 3:1) and
   * takes DIFFERENT indices (6 and 4).
   *
   * ⚠ The consequence would be silent: a mid-lightness brand color would give the label
   * ~3:1 — the button would look fine in a screenshot and be unreadable at an angle
   * or on a poor screen, and no check would fail. Exactly the class of
   * defect because of which `cellState` already has its own measured tokens.
   */
  it('ФВ-14.17: напис на основній кнопці читається в обох темах', () => {
    const label = '#ffffff';

    expect(contrast(label, brand[6])).toBeGreaterThanOrEqual(AA.text);
    expect(contrast(label, brand[5])).toBeGreaterThanOrEqual(AA.text);
  });

  /**
   * W4.2: status colors (`error`/`warning`) replaced bare `color="red"` /
   * `color="orange"` in features — and here is why the bare name was a defect, not
   * a style. `primaryShade: { light: 6, dark: 5 }` applies to
   * EVERY Mantine color, not only `brand` (verified by reading
   * `getPrimaryShade` in `@mantine/core`): the shade of the `filled` variant in the
   * dark theme is taken at index 5. The standard Mantine `red`/
   * `orange` scale is light at this index, and white text on it gave ~2.2–2.8:1
   * — below AA. Neither of the two reference colors was picked by eye:
   * the values were found by search against the REAL Mantine variants (`filled` —
   * white label on a fill; `outline` — text/border on the page background), in both
   * schemes.
   *
   * `Q-262` added a third: `success` — the same thing, found on `<Badge
   * color="green">` (2.36:1 light / 2.01:1 dark) and `<Alert color="green"
   * variant="light">` (2.36:1 text on its own background, light theme).
   */
  describe.each([
    ['error', statusError],
    ['warning', statusWarning],
    ['success', statusSuccess],
  ] as const)('статусний колір «%s» контрастний у варіантах Mantine', (name, tuple) => {
    it(`«filled» (біла мітка на заливці) — обидві схеми (${name})`, () => {
      // Index 6 — the `filled` fill in the LIGHT scheme (`primaryShade.light`),
      // index 5 — the same fill in the DARK one (`primaryShade.dark`). Precisely
      // index 5, not 8 (the Mantine default for a typical theme), and precisely here
      // the standard `red`/`orange`/`green` failed.
      expect(contrast('#ffffff', tuple[6])).toBeGreaterThanOrEqual(AA.text);
      expect(contrast('#ffffff', tuple[5])).toBeGreaterThanOrEqual(AA.text);
    });

    it(`«outline»/«light» (текст на тлі сторінки) — обидві схеми (${name})`, () => {
      // Light scheme: `outline` text/border and `light` text — the same
      // index 6. Dark scheme: `outline` takes index 1
      // (`Math.max(primaryShade.dark - 4, 0)` = 1) — a PALE shade, on purpose:
      // on a dark background a bright/dark shade either vanishes or hurts the eyes.
      // ✎ 2026-09-22: `cssVariables.ts` (`statusOutline`) overrides the dark
      // `outline` to `[3]` — `[1]` was almost white, with no status tint.
      // This tuple check is left as is; what the browser sees is guarded by
      // `describe('статусні кольори: «outline» …')` below.
      expect(contrast(tuple[6], themeSurface.light.body)).toBeGreaterThanOrEqual(AA.nonText);
      expect(contrast(tuple[1], themeSurface.dark.body)).toBeGreaterThanOrEqual(AA.nonText);
    });
  });

  /**
   * `Q-262`: checks the `<Alert variant="light">` text specifically (not only
   * `outline`), because the real background is not a solid page but its own 10%/15%
   * fill of the color over it (`getCSSColorVariables` in `@mantine/core`).
   * The approximation to a solid background in the test above is sufficient for error/warning,
   * but this is exactly where the live defect T7-03 was — so we compute the composite explicitly.
   */
  it('«light» (Alert): текст «success» читається на власному тлі, обидві схеми', () => {
    // Composites `hex` with opacity `alphaValue` over `bgHex` — the same
    // equation as `alpha()`/`rgba()` in `@mantine/core`.
    function blend(hex: string, alphaValue: number, bgHex: string): string {
      const parse = (h: string): [number, number, number] => {
        const m = h.match(/^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i);
        if (m === null) throw new Error(`не hex-колір: ${h}`);
        return [parseInt(m[1]!, 16), parseInt(m[2]!, 16), parseInt(m[3]!, 16)];
      };
      const [fr, fg, fb] = parse(hex);
      const [br, bg, bb] = parse(bgHex);
      const mix = (f: number, b: number) => Math.round(f * alphaValue + b * (1 - alphaValue));
      const toHex = (v: number) => v.toString(16).padStart(2, '0');
      return `#${toHex(mix(fr, br))}${toHex(mix(fg, bg))}${toHex(mix(fb, bb))}`;
    }

    // Light theme: the `light` variant background is alpha(tuple[6], 0.1) over the white
    // page body; text is tuple[6] (the same index as filled).
    const composedLight = blend(statusSuccess[6], 0.1, '#ffffff');
    expect(contrast(statusSuccess[6], composedLight)).toBeGreaterThanOrEqual(AA.text);

    // Dark theme: background is alpha(tuple[3], 0.15) over the `#242424` body; text is
    // tuple[Math.max(primaryShade.dark - 5, 0)] = tuple[0] (the maximally
    // pale shade, on purpose — so it neither vanishes nor blinds on dark).
    const composedDark = blend(statusSuccess[3], 0.15, themeSurface.dark.body);
    expect(contrast(statusSuccess[0], composedDark)).toBeGreaterThanOrEqual(AA.text);
  });

  /**
   * `Q-262`, mutation proof: if `statusSuccess[5]`/`[6]` is rolled back to
   * any shade of the default Mantine `green` scale (wherever the AA
   * threshold lies — at 5, 6 or anywhere else), the test BELOW must fail. Just
   * "contrast ≥ 4.5" does not catch a regression where someone brings back "a green that
   * looks like green" instead of the tuned one — so a
   * SPECIFIC value is checked here, not the mere fact of passing the threshold.
   */
  it('Q-262: «success» — саме підібраний відтінок, не дефолтний Mantine `green`', () => {
    expect(statusSuccess[5]).toBe('#1a7431');
    expect(statusSuccess[6]).toBe('#1a7431');

    // The default Mantine `green` scale at these same indices — a control that
    // this test really catches a regression: without the override this contrast fails.
    const defaultMantineGreen5 = '#51cf66';
    const defaultMantineGreen6 = '#40c057';
    expect(contrast('#ffffff', defaultMantineGreen5)).toBeLessThan(AA.text);
    expect(contrast('#ffffff', defaultMantineGreen6)).toBeLessThan(AA.text);
  });

  /**
   * `Q-272`: the same defect (T7-02/T7-03), left OUTSIDE the Q-262 boundary —
   * `<Badge color="green" variant="light">` («збіглося»/«ні») in
   * `AccessDiagnosticsPanel.tsx`, line 83. Q-262 itself recorded this as
   * NOT covered: "another call, outside the card's file list". The composite is the
   * same as for `Alert` above (`getCSSColorVariables` in `@mantine/core`
   * — `variant="light"` with no explicit shade takes text and background from
   * `tuple[primaryShade]` with ONE resolver for any component, not
   * only `Alert`), so the defect and the fix are identical.
   */
  it('Q-272: Badge «збіглося» в AccessDiagnosticsPanel — `statusSuccess`, не голий `green`', () => {
    const source = readFileSync(
      path.resolve(process.cwd(), 'src/features/security/AccessDiagnosticsPanel.tsx'),
      'utf8',
    );

    // ⛔ Mutation proof on the source: should someone bring back a bare `'green'` instead of
    // `'statusSuccess'` — this line catches the regression at once, without waiting until
    // someone opens DevTools and measures the contrast by hand.
    expect(source).toMatch(/color=\{group\.matched \? 'statusSuccess' : 'gray'\}/);
    expect(source).not.toMatch(/color=\{group\.matched \? 'green' : 'gray'\}/);

    // The same `blend` as for Alert above: checks not only the presence of the
    // line but also that the substitution gives a REAL contrast improvement, not a cosmetic
    // rename.
    function blend(hex: string, alphaValue: number, bgHex: string): string {
      const parse = (h: string): [number, number, number] => {
        const m = h.match(/^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i);
        if (m === null) throw new Error(`не hex-колір: ${h}`);
        return [parseInt(m[1]!, 16), parseInt(m[2]!, 16), parseInt(m[3]!, 16)];
      };
      const [fr, fg, fb] = parse(hex);
      const [br, bg, bb] = parse(bgHex);
      const mix = (f: number, b: number) => Math.round(f * alphaValue + b * (1 - alphaValue));
      const toHex = (v: number) => v.toString(16).padStart(2, '0');
      return `#${toHex(mix(fr, br))}${toHex(mix(fg, bg))}${toHex(mix(fb, bb))}`;
    }

    // BEFORE (regression control): the default Mantine `green` scale, index 6 —
    // text and background of the `light` variant in the light theme. 2.175:1 — an AA failure.
    const defaultMantineGreen6 = '#40c057';
    const beforeComposite = blend(defaultMantineGreen6, 0.1, '#ffffff');
    expect(contrast(defaultMantineGreen6, beforeComposite)).toBeLessThan(AA.text);

    // AFTER: `statusSuccess[6]` — the same composite, 5.075:1 — passes.
    const afterComposite = blend(statusSuccess[6], 0.1, '#ffffff');
    expect(contrast(statusSuccess[6], afterComposite)).toBeGreaterThanOrEqual(AA.text);
  });

  /**
   * `Q-285`: the same defect (T7-02/T7-03), four more calls left outside the
   * `Q-262`/`Q-272` boundary — `badgeColor()` in `HealthPage.tsx` (state
   * `Healthy`), `stateColor()` in `JobsPage.tsx` (state `Succeeded`) and
   * `PeriodsPage.tsx` (state `Open`), and `showDone()` in `notify.ts` — the SHARED
   * success toast shown from every screen of the app (role created,
   * user created, access saved...). The method is the same: a check
   * of the source (a regression will not go unnoticed) plus a check that the replacement gives a
   * real contrast improvement, not a cosmetic rename.
   *
   * ✎ 2026-09-19. The three helpers named above NO LONGER EXIST: the pages
   * moved to `StatusBadge`. The description is kept as the card's history, not as a description
   * of the current code — searching for `badgeColor`/`stateColor` in these files is pointless. What
   * is checked instead is in the comment inside the `describe`.
   */
  describe('Q-285: чотири виклики поза Q-262/Q-272 — `statusSuccess`, не голий `green`', () => {
    /*
     * ✎ 2026-09-19, the same retargeting as in `Q-289` below, and for the same
     * reason. Here stood three verbatim `toMatch` checks on the BODIES of the three local
     * helpers:
     *   `/if \(status === 'Healthy'\) return 'statusSuccess';/`     (HealthPage)
     *   `/case 'Succeeded':\s*\n\s*return 'statusSuccess';/`        (JobsPage)
     *   `/case 'Open':\s*\n\s*return 'statusSuccess';/`             (PeriodsPage)
     *
     * ⛔ The card's subject was color versus a bare `green`, and in that the guard was
     * right. But by pinning the WORDING, it also pinned the very existence of
     * three separate decisions about status color — i.e. the divergence that
     * `StatusBadge` was introduced to remove: `JobsPage.stateColor` gave an
     * unknown state blue (the same as `Queued`), `PeriodsPage
     * .stateColor` painted `Scheduled` with the same blue, and `HealthPage
     * .badgeColor` had its own trio. Any reduction of them to one set
     * would look like a regression to this guard.
     *
     * ⚠ Now the PROPERTY is checked: none of the three pages has its
     * own decision about status color — it comes from the set. The contrast
     * of the set's tones is guarded by `shared/ui/__tests__/statusBadgeContrast.test.ts`,
     * the distribution of states over tones — by `StatusBadge.test.tsx` and the three
     * `*.statusTone.test.tsx` tests next to the pages (by rendering, not by text).
     *
     * ⚠ The half of `Q-285` that computes token contrast, and the line about
     * `notify.showDone()`, stay unchanged: they do not read these pages.
     */
    const kitPages: readonly (readonly [string, string, string])[] = [
      ['HealthPage', 'src/pages/admin/HealthPage.tsx', 'health'],
      ['JobsPage', 'src/pages/admin/JobsPage.tsx', 'job'],
      ['PeriodsPage', 'src/pages/admin/PeriodsPage.tsx', 'period'],
    ];

    it.each(kitPages)('%s: статус іде через набір, а не через власного помічника', (_name, file, kind) => {
      const source = readFileSync(path.resolve(process.cwd(), file), 'utf8');

      expect(source).toMatch(new RegExp(`<StatusBadge kind="${kind}" state=\\{`));

      /*
       * ⛔ Mutation proof on the source in both directions: both bringing back a local
       * helper and a bare `green` instead of the token are caught right here.
       *
       * ⚠ Precisely the function DECLARATION, not any mention of the name: the comment next to
       * the fix quotes the old name, and a "mention" guard would fail on
       * its own explanation — exactly as already happened with `Q-289`.
       */
      expect(source).not.toMatch(/function (badgeColor|stateColor)\s*\(/);
      expect(source).not.toMatch(/color=\{(badgeColor|stateColor)\(/);
      expect(source).not.toMatch(/color="green"|color=\{'green'\}/);
    });

    /**
     * ⛔ The highest leverage of this card: `showDone()` is ONE function, called from
     * every success toast in the app (role created, user created,
     * access saved, period opened/frozen...). The fix here
     * applies to ALL these places at once, without editing each one separately.
     */
    it('notify.showDone(): спільний тост успіху — `statusSuccess`', () => {
      const source = readFileSync(
        path.resolve(process.cwd(), 'src/shared/ui/notify.ts'),
        'utf8',
      );

      // ⛔ The BODY of `showDone` is checked, not a verbatim one-line call.
      // There stood `toMatch(/notifications\.show\(\{ color: 'statusSuccess',
      // message \}\);/)` — and it failed not on a color regression but because
      // the call became multi-line (`closeButtonProps` was added to it, F8).
      // A guard tied to formatting declares a line break a defect:
      // the card's subject is color, and that is what must be held.
      const body = source.slice(source.indexOf('export function showDone'));

      expect(body).toMatch(/color: 'statusSuccess'/);
      expect(body).not.toMatch(/color: 'green'/);
    });

    // The same `blend` as for Q-272 above: proves not only the presence of the
    // line but also that the substitution gives a REAL contrast improvement — all four
    // calls use `filled` (Badge by default, Notification),
    // not `light`, so the composite is direct text-on-fill, with no alpha blending.
    it('усі чотири виклики: `statusSuccess` filled проходить AA там, де голий `green` провалювався', () => {
      const defaultMantineGreen5 = '#51cf66';
      const defaultMantineGreen6 = '#40c057';

      // BEFORE (regression control): precisely these two measured contrasts are documented by
      // `theme.ts` (2.36:1 light / 2.01:1 dark) — both deep below AA.
      expect(contrast('#ffffff', defaultMantineGreen5)).toBeLessThan(AA.text);
      expect(contrast('#ffffff', defaultMantineGreen6)).toBeLessThan(AA.text);

      // AFTER: `statusSuccess` at the same indices (`filled`, both themes).
      expect(contrast('#ffffff', statusSuccess[6])).toBeGreaterThanOrEqual(AA.text);
      expect(contrast('#ffffff', statusSuccess[5])).toBeGreaterThanOrEqual(AA.text);
    });
  });

  /**
   * `Q-289`: the same defect (T7-02/T7-03), one more call left outside the
   * `Q-285` boundary (which itself recorded itself as "four calls" —
   * `HealthPage`, `JobsPage`, `PeriodsPage`, `notify.showDone()`; `Badge`
   * in `SourcesPage.tsx` ("last run", state `Succeeded`) did not make it into the list).
   * `variant="light"` — the same color resolver as
   * `Q-272` (an alpha composite, not a direct fill), so the contrast check
   * here mirrors `Q-272`, not `Q-285`.
   */
  describe('Q-289: SourcesPage — «останній запуск» не фарбується вручну', () => {
    /*
     * ✎ 2026-09-19. Here stood the verbatim
     * `toMatch(/source\.lastRun\.status === 'Succeeded' \? 'statusSuccess' : 'statusWarning'/)`
     * — i.e. the guard REQUIRED the very ternary that was the defect: it
     * painted `Failed` (no data at all) with the same `statusWarning` as
     * `Degraded` (partial data). The card's subject was color versus a bare `green`,
     * and in that part the guard was right; but by pinning the EXPRESSION, it also
     * pinned the wrong distribution of states, and any fix would have looked
     * like a regression.
     *
     * ⛔ A lesson wider than this line: a guard on the source text protects not
     * a property but a wording. Now the property is checked — the page does not
     * have its OWN decision about the run status color; it comes from the set
     * (`StatusBadge`, the `collectionRun` kind), and the set's tones are guarded by
     * `shared/ui/__tests__/statusBadgeContrast.test.ts`. The distribution of states over
     * tones is proved by `SourcesPage.runStatusTone.test.tsx` — by rendering, not by
     * text.
     */
    it('SourcesPage: статус прогону йде через набір, а не через власну тернарку', () => {
      const source = readFileSync(
        // ✎ integ-pi-wizard-6: entity rows moved from the `SourcesPage` table into connection cards.
        path.resolve(process.cwd(), 'src/features/integration/ConnectionCards.tsx'),
        'utf8',
      );

      expect(source).toMatch(/<StatusBadge kind="collectionRun" state=\{entity\.lastRun\.status\}/);

      // ⚠ Precisely the `color` prop computed from `lastRun`, not any mention
      // of the state: the comment next to the fix quotes the old ternary, and the guard
      // on "mention" would fail on its own explanation.
      expect(source).not.toMatch(/color=\{[^}]*lastRun/);
      expect(source).not.toMatch(/color="green"|color=\{'green'\}/);
    });

    // The same `blend` as for Q-272: proves not only the presence of the line,
    // but also that the substitution gives a REAL contrast improvement — the Badge here is also
    // `variant="light"`, i.e. an alpha composite, not a direct fill.
    it('підміна дає реальне покращення контрасту (variant="light", той самий композит, що й Q-272)', () => {
      function blend(hex: string, alphaValue: number, bgHex: string): string {
        const parse = (h: string): [number, number, number] => {
          const m = h.match(/^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i);
          if (m === null) throw new Error(`не hex-колір: ${h}`);
          return [parseInt(m[1]!, 16), parseInt(m[2]!, 16), parseInt(m[3]!, 16)];
        };
        const [fr, fg, fb] = parse(hex);
        const [br, bg, bb] = parse(bgHex);
        const mix = (f: number, b: number) => Math.round(f * alphaValue + b * (1 - alphaValue));
        const toHex = (v: number) => v.toString(16).padStart(2, '0');
        return `#${toHex(mix(fr, br))}${toHex(mix(fg, bg))}${toHex(mix(fb, bb))}`;
      }

      // BEFORE (regression control): the default Mantine `green` scale, index 6 —
      // text and background of the `light` variant in the light theme. AA failure.
      const defaultMantineGreen6 = '#40c057';
      const beforeComposite = blend(defaultMantineGreen6, 0.1, '#ffffff');
      expect(contrast(defaultMantineGreen6, beforeComposite)).toBeLessThan(AA.text);

      // AFTER: `statusSuccess[6]` — the same composite, passes AA.
      const afterComposite = blend(statusSuccess[6], 0.1, '#ffffff');
      expect(contrast(statusSuccess[6], afterComposite)).toBeGreaterThanOrEqual(AA.text);
    });
  });

  it('обчислення контрасту дає відомі значення', () => {
    // ⚠ Calibration of the ruler itself. Without it the test would verify its own
    // error: a function that always returns 21 would make everything above green.
    expect(contrast('#000000', '#ffffff')).toBeCloseTo(21, 5);
    expect(contrast('#777777', '#ffffff')).toBeCloseTo(4.48, 2);
    expect(contrast('#ffffff', '#ffffff')).toBeCloseTo(1, 5);
  });
});

/**
 * Text of `variant="subtle"`/`"light"` of status colors — precisely status text, and
 * is read on every page surface.
 *
 * ⛔ A defect no threshold saw: in the dark scheme Mantine takes the text
 * `--mantine-color-<status>-light-color` at index
 * `max(primaryShade.dark − 5, 0)` = `[0]` — almost white (`#fff5f5` for error).
 * The contrast of such text is 9–17:1, i.e. it passes AA with room to spare; what is broken is not
 * legibility but the meaning itself — the "Delete" button looked like plain text.
 * So next to the threshold stands a shade requirement: the text must equal
 * the scheme's status text (`--ecr-danger`/`-warning`/`-success`) and NOT be `[0]`.
 *
 * ⚠ Variables are taken not from the tuple but from what the browser will see: the output of
 * Mantine's default resolver, with our `cssVariablesResolver` on top
 * (the same order as `getMergedVariables` in `@mantine/core`), with
 * `var(...)` expanded. Otherwise the test would check the index we BELIEVE
 * is taken, not the one actually taken.
 */
describe('статусні кольори: текст «subtle»/«light» — статусного відтінку', () => {
  type Scheme = 'light' | 'dark';

  /** Scheme variables as Mantine will merge them: default, with our resolver on top. */
  function mergedVars(scheme: Scheme): Record<string, string> {
    const full = mergeMantineTheme(DEFAULT_THEME, theme);
    const base = defaultCssVariablesResolver(full);
    const ours = cssVariablesResolver(full);

    return { ...base.variables, ...base[scheme], ...ours.variables, ...ours[scheme] };
  }

  /** Variable value with `var(--x)` expanded; if missing — a failure. */
  function deref(vars: Record<string, string>, name: string): string {
    let value = vars[name];

    for (let depth = 0; depth < 10 && value !== undefined; depth++) {
      const ref = /^var\((--[\w-]+)\)$/.exec(value.trim());
      if (ref === null) return value.trim().toLowerCase();
      value = vars[ref[1]!];
    }

    throw new Error(`змінна «${name}» не розгортається в колір`);
  }

  const statuses = [
    ['statusError', statusError, '--ecr-danger'],
    ['statusWarning', statusWarning, '--ecr-warning'],
    ['statusSuccess', statusSuccess, '--ecr-success'],
  ] as const;

  const cases = statuses.flatMap(([name, tuple, ecr]) =>
    (['light', 'dark'] as const).map((scheme) => [name, scheme, tuple, ecr] as const),
  );

  /** Page "surfaces" on which the button sits. */
  const pages = ['ground', 'surface', 'sunken', 'raised'] as const;

  it.each(cases)('«%s», схема «%s»: текст — статусний відтінок, не `[0]`', (name, scheme, tuple, ecr) => {
    const vars = mergedVars(scheme);
    const text = deref(vars, `--mantine-color-${name}-light-color`);

    expect(text, `${scheme}: ${name} light-color`).not.toBe(tuple[0].toLowerCase());
    expect(text, `${scheme}: ${name} light-color ≠ ${ecr}`).toBe(deref(vars, ecr));
  });

  it.each(cases)('«%s», схема «%s»: «subtle» читається на кожній поверхні', (name, scheme) => {
    const vars = mergedVars(scheme);
    const text = deref(vars, `--mantine-color-${name}-light-color`);

    // `subtle` — a transparent background, i.e. the text lies directly on the surface.
    for (const page of pages) {
      const bg = surfaces[scheme][page];

      expect(contrast(text, bg), `${scheme}: ${name} на ${page}`).toBeGreaterThanOrEqual(AA.text);
    }
  });

  /*
   * ⚠ The composite of `-light` (the `variant="light"` background) and `-light-hover` (the hover background of
   * `subtle`) — dark scheme only. In the light one the same composite on `sunken`
   * (`#eef0f5`) gives error 4.11/3.99 and success 4.50/4.36 — this is a different defect
   * (the background, not the text; the text index is correct there), and it is named in the
   * PR report, not silently closed here.
   *
   * ✎ 2026-09-22: closed — `statusLightBackground` in `cssVariables.ts`;
   * the light scheme check is in the test right below.
   */
  it.each(statuses)('«%s», темна схема: «light»/hover-тло не зʼїдає текст', (name) => {
    const vars = mergedVars('dark');
    const text = deref(vars, `--mantine-color-${name}-light-color`);

    for (const page of pages) {
      const bg = surfaces.dark[page];

      for (const layer of ['light', 'light-hover'] as const) {
        const tint = flatten(deref(vars, `--mantine-color-${name}-${layer}`), bg);

        expect(contrast(text, tint), `dark: ${name} на ${layer} поверх ${page}`).toBeGreaterThanOrEqual(
          AA.text,
        );
      }
    }
  });

  /*
   * Light scheme: the `light` background and the `subtle` hover — text `[6]` is readable on
   * every surface, INCLUDING `sunken`, and the background stays status-tinted: not
   * transparent-almost-nothing and not gray. "Status" is measured here like this: in a background
   * laid on a surface, the same channel dominates as in the status `[6]`
   * (R — error/warning, G — success), with a margin of ≥ 8 units. The surfaces
   * themselves are bluish (`#eef0f5`: B dominates), so a gray background fails this check.
   */
  function dominant(hex: string): string {
    const { r, g, b } = parseColor(hex);
    const sorted = [
      ['r', r],
      ['g', g],
      ['b', b],
    ] as const;
    const [top, second] = [...sorted].sort((x, y) => y[1] - x[1]);

    return top![1] - second![1] >= 8 ? top![0] : 'сіре';
  }

  it.each(statuses)('«%s», світла схема: «light»/hover-тло не зʼїдає текст `[6]`', (name, tuple) => {
    const vars = mergedVars('light');
    const text = deref(vars, `--mantine-color-${name}-light-color`);

    expect(text).toBe(tuple[6].toLowerCase());

    for (const page of pages) {
      const bg = surfaces.light[page];

      for (const layer of ['light', 'light-hover'] as const) {
        const tint = flatten(deref(vars, `--mantine-color-${name}-${layer}`), bg);

        expect(contrast(text, tint), `light: ${name} на ${layer} поверх ${page}`).toBeGreaterThanOrEqual(
          AA.text,
        );
        expect(tint, `light: ${name} ${layer} поверх ${page} — не сама поверхня`).not.toBe(bg);
        expect(dominant(tint), `light: ${name} ${layer} поверх ${page} — тло статусне, не сіре`).toBe(
          dominant(tuple[6]),
        );
      }
    }
  });

  /*
   * `variant="outline"`: text and border — `--mantine-color-<c>-outline`, hover
   * background — `-outline-hover` (`getCSSColorVariables`). In the dark scheme
   * Mantine takes `[1]` — almost white; it must be the status `--ecr-*`.
   */
  it.each(cases)('«%s», схема «%s»: «outline» — статусний відтінок, AA на кожній поверхні', (name, scheme, tuple, ecr) => {
    const vars = mergedVars(scheme);
    const outline = deref(vars, `--mantine-color-${name}-outline`);

    expect(outline, `${scheme}: ${name} outline`).not.toBe(tuple[0].toLowerCase());
    expect(outline, `${scheme}: ${name} outline`).not.toBe(tuple[1].toLowerCase());
    expect(outline, `${scheme}: ${name} outline ≠ ${ecr}`).toBe(deref(vars, ecr));

    // Dark: hover — the same shade as the border (Mantine computes it from
    // the same index). Light: opaque `[0]` — `statusLightBackground`.
    const hover = parseColor(deref(vars, `--mantine-color-${name}-outline-hover`));
    const base = parseColor(scheme === 'dark' ? outline : tuple[0]);
    expect([hover.r, hover.g, hover.b], `${scheme}: ${name} outline-hover`).toEqual([base.r, base.g, base.b]);

    for (const page of pages) {
      const bg = surfaces[scheme][page];
      const hovered = flatten(deref(vars, `--mantine-color-${name}-outline-hover`), bg);

      expect(contrast(outline, bg), `${scheme}: ${name} outline на ${page}`).toBeGreaterThanOrEqual(AA.text);
      expect(contrast(outline, hovered), `${scheme}: ${name} outline на hover поверх ${page}`).toBeGreaterThanOrEqual(
        AA.text,
      );
    }
  });

  /*
   * `brand` (2026-09-22, "at the team's discretion"): text/links ≥ 4.5, border and
   * focus ring ≥ 3, white on a fill ≥ 4.5 — both schemes. Text is not
   * `[0]`/`[1]` and of the same hue as `brand[6]` (±5° HSL).
   */
  const allSurfaces = (scheme: Scheme): string[] => [
    ...pages.map((p) => surfaces[scheme][p]),
    surfaces[scheme].accentSoft,
    surfaces[scheme].select,
    surfaces[scheme].hover,
    surfaces[scheme].calcBg,
    surfaces[scheme].hatch,
  ];

  function hue(hex: string): number {
    const { r, g, b } = parseColor(hex);
    const [R, G, B] = [r / 255, g / 255, b / 255];
    const max = Math.max(R, G, B);
    const d = max - Math.min(R, G, B);
    if (d === 0) return NaN;
    const h = max === R ? ((G - B) / d) % 6 : max === G ? (B - R) / d + 2 : (R - G) / d + 4;

    return (h * 60 + 360) % 360;
  }

  it.each(['light', 'dark'] as const)('brand, схема «%s»: текст, посилання, межа — фірмовий відтінок, AA', (scheme) => {
    const vars = mergedVars(scheme);
    const textVars = [
      '--mantine-color-brand-light-color',
      '--mantine-color-brand-text',
      '--mantine-color-anchor',
      '--ecr-accent-text',
    ];

    for (const v of [...textVars, '--mantine-color-brand-outline']) {
      const color = deref(vars, v);

      expect(color, `${scheme}: ${v}`).not.toBe(brand[0]);
      expect(color, `${scheme}: ${v}`).not.toBe(brand[1]);
      expect(Math.abs(hue(color) - hue(brand[6])), `${scheme}: ${v} — відтінок brand[6]`).toBeLessThanOrEqual(5);

      const threshold = textVars.includes(v) ? AA.text : AA.nonText;
      for (const bg of allSurfaces(scheme)) {
        expect(contrast(color, bg), `${scheme}: ${v} на ${bg}`).toBeGreaterThanOrEqual(threshold);
      }
    }

    // Text `light`/`subtle` on its own background and hover background over each surface;
    // `outline` (text TOO) — on its own hover background.
    const text = deref(vars, '--mantine-color-brand-light-color');
    const outline = deref(vars, '--mantine-color-brand-outline');

    // Dark: ONE value for everything — otherwise replacing `brandTextOnDark` per the
    // brand book would shift only part of the variables. The `outline` hover background is
    // of the same shade as the border.
    if (scheme === 'dark') {
      for (const v of [...textVars, '--mantine-color-brand-outline']) {
        expect(deref(vars, v), `dark: ${v} = brandTextOnDark`).toBe(brandTextOnDark);
      }
      const hoverRgb = parseColor(deref(vars, '--mantine-color-brand-outline-hover'));
      const baseRgb = parseColor(brandTextOnDark);
      expect([hoverRgb.r, hoverRgb.g, hoverRgb.b], 'dark: brand outline-hover').toEqual([
        baseRgb.r,
        baseRgb.g,
        baseRgb.b,
      ]);
    }
    for (const page of pages) {
      const bg = surfaces[scheme][page];
      for (const layer of ['light', 'light-hover'] as const) {
        const tint = flatten(deref(vars, `--mantine-color-brand-${layer}`), bg);
        expect(contrast(text, tint), `${scheme}: brand на ${layer} поверх ${page}`).toBeGreaterThanOrEqual(AA.text);
      }
      const hovered = flatten(deref(vars, '--mantine-color-brand-outline-hover'), bg);
      expect(contrast(outline, bg), `${scheme}: brand outline на ${page}`).toBeGreaterThanOrEqual(AA.text);
      expect(contrast(outline, hovered), `${scheme}: brand outline hover ${page}`).toBeGreaterThanOrEqual(AA.text);
    }
  });

  it.each(['light', 'dark'] as const)('brand, схема «%s»: кільце фокуса ≥ 3 і білий на заливці ≥ 4.5', (scheme) => {
    const vars = mergedVars(scheme);
    // The ring — `motion.css`: `brand-6` in light, `brand-4` in dark.
    const focus = deref(vars, scheme === 'light' ? '--mantine-color-brand-6' : '--mantine-color-brand-4');
    const filled = deref(vars, '--mantine-color-brand-filled');
    const hover = deref(vars, '--mantine-color-brand-filled-hover');

    for (const bg of allSurfaces(scheme)) {
      expect(contrast(focus, bg), `${scheme}: фокус на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
    }
    expect(contrast('#ffffff', filled), `${scheme}: білий на filled`).toBeGreaterThanOrEqual(AA.text);
    expect(contrast('#ffffff', hover), `${scheme}: білий на filled-hover`).toBeGreaterThanOrEqual(AA.text);
  });

  it('лінійка: `deref` падає на відсутній змінній, а не повертає `undefined`', () => {
    expect(() => deref({}, '--mantine-color-statusError-light-color')).toThrow(/не розгортається/);
  });
});

describe('theme.ts і cell-states.css не розходяться', () => {
  it.each(names)('ФВ-14.11: значення стану «%s» однакові у двох джерелах', (name) => {
    const token = cellState[name];
    const slug = kebab(name);

    // ⛔ CSS does not read TypeScript, so the values are duplicated. Duplication without
    // cross-checking is two sources of truth: a color tweaked in one place
    // would silently diverge from the other, and the contrast test would check not what
    // the user sees.
    expect(cssVar(`--ecr-cell-${slug}-bg`, 'light')).toBe(token.light.bg);
    expect(cssVar(`--ecr-cell-${slug}-line`, 'light')).toBe(token.light.line);
    expect(cssVar(`--ecr-cell-${slug}-bg`, 'dark')).toBe(token.dark.bg);
    expect(cssVar(`--ecr-cell-${slug}-line`, 'dark')).toBe(token.dark.line);
  });

  /**
   * ⛔ The grid surface and text are duplicated in CSS for the same reason as the
   * state fills: CSS does not read TypeScript. But the cost of divergence is higher here —
   * these very variables override the light default CSS of RevoGrid
   * (`cell-states.css`, the block "RevoGrid: light package values versus the dark
   * theme"). Should they diverge from `themeSurface`, the cell contrast check
   * would compute contrast against a background that is not on the screen — i.e. exactly the
   * defect it is meant to catch.
   */
  it.each(['light', 'dark'] as const)(
    'ФВ-14.11: поверхня і текст сітки збігаються з `themeSurface` (%s)',
    (scheme) => {
      expect(cssVar('--ecr-grid-surface', scheme)).toBe(themeSurface[scheme].body);
      expect(cssVar('--ecr-grid-text', scheme)).toBe(themeSurface[scheme].text);
    },
  );

  it('кожен стан має власний клас у CSS', () => {
    for (const name of names) {
      expect(css).toContain(`.ecr-cell--${kebab(name)}`);
    }
  });

  it('кожен стан несе другий носій, а не самий лише фон (ФВ-14.18)', () => {
    for (const name of names) {
      const rule = css.slice(css.indexOf(`.ecr-cell--${kebab(name)}`));
      const body = rule.slice(0, rule.indexOf('}'));
      const marker = css.includes(`.ecr-cell--${kebab(name)}::`);

      // ⛔ Either its own border, or hatching, or a marker in a pseudo-element.
      // A state that has only `background` violates FR-14.18 — and that is exactly how
      // `.ecr-cell-readonly` looked before this stage.
      const hasShape =
        body.includes('border-left') || body.includes('repeating-linear-gradient') || marker;

      expect(hasShape, `стан ${name} не має другого носія`).toBe(true);
    }
  });
});

/** fx-source-changed-cells-in-grid: the frame carries information, so 3:1 against everything it can stand on, in each theme. */
describe('cellSinceSubmission', () => {
  it.each(['light', 'dark'] as const)('%s: visible on every state fill and on the surface, one value in both files', (scheme) => {
    for (const fill of [themeSurface[scheme].body, ...names.map((name) => cellState[name][scheme].bg)]) {
      expect(contrast(cellSinceSubmission[scheme], fill), fill).toBeGreaterThanOrEqual(3);
    }
    expect(cssVar('--ecr-cell-since-submission', scheme)).toBe(cellSinceSubmission[scheme]);
  });
});

/**
 * ✎ DOCUX L2 (AC L2-4, BUG-12): "a value is needed here" — the color of the WORD «Required» in an empty cell, its borders and the header asterisk.
 * The threshold is text 4.5:1 against EVERY state fill and the grid surface, separately in each theme; the values in
 * `theme.ts` and `cell-states.css` are identical; the former marker literals are gone.
 */
describe('cellRequired: контраст і синхронність (DOCUX L2)', () => {
  const levels = Object.keys(cellRequired) as (keyof typeof cellRequired)[];

  it.each(levels.flatMap((level) => (['light', 'dark'] as const).map((scheme) => [level, scheme] as const)))(
    '«%s» (%s) — ≥ 4.5:1 на всіх заливках станів і на поверхні сітки',
    (level, scheme) => {
      const ink = cellRequired[level][scheme];
      const fills = [themeSurface[scheme].body, ...names.map((name) => cellState[name][scheme].bg)];
      for (const fill of fills) {
        expect(contrast(ink, fill), `${level}/${scheme} на ${fill}`).toBeGreaterThanOrEqual(AA.text);
      }
    },
  );

  it.each(levels)('ФВ-14.11: «%s» однаковий у theme.ts і cell-states.css', (level) => {
    expect(cssVar(`--ecr-cell-required-${level}`, 'light')).toBe(cellRequired[level].light);
    expect(cssVar(`--ecr-cell-required-${level}`, 'dark')).toBe(cellRequired[level].dark);
  });

  it('маркери «потрібне значення» й помилки збереження — лише токенами, без літералів кольору', () => {
    const rules = [...css.matchAll(/\.ecr-cell-(?:needs-input|save-error)[^{]*\{([^}]*)\}/g)].map((match) => match[1] ?? '');
    expect(rules.length).toBeGreaterThan(3);
    for (const body of rules) expect(body).not.toMatch(/#[0-9a-f]{3,8}/i);
    expect(css).not.toContain('.ecr-cell-required-input-');
  });
});

/**
 * ✎ policy-calendar (12.12): fills of the policy calendar strip phases («Manage policies»). In a screenshot of the owner's draft in the
 * dark theme the pale 10–15 % tones almost vanished — hence solid fills, and this gate: every phase ≥ 3:1 (non-text
 * element) against every background the dialog sits on, in both themes; adjacent phases on the strip also differ in lightness.
 */
describe('календар політики: заливки фаз (policy-calendar)', () => {
  const backgrounds = {
    light: [surfaces.light.ground, surfaces.light.surface, surfaces.light.raised, surfaces.light.sunken, themeSurface.light.body],
    dark: [surfaces.dark.ground, surfaces.dark.surface, surfaces.dark.raised, surfaces.dark.sunken, themeSurface.dark.body],
  } as const;
  const phases = ['notOpen', 'onTime', 'late', 'locked'] as const;

  for (const scheme of ['light', 'dark'] as const) {
    it.each(phases)(`${scheme}: фаза «%s» видна на кожному тлі`, (phase) => {
      for (const background of backgrounds[scheme]) {
        expect(contrast(policyCalendarPalette[scheme][phase], background)).toBeGreaterThanOrEqual(AA.nonText);
      }
    });

    it(`${scheme}: сусідні фази «вчасно → пізні → заблоковано» розведені світлотою`, () => {
      const palette = policyCalendarPalette[scheme];
      expect(contrast(palette.onTime, palette.late)).toBeGreaterThanOrEqual(1.5);
      expect(contrast(palette.late, palette.locked)).toBeGreaterThanOrEqual(1.5);
    });
  }

  it('світла тема: «ще не відкрито» розведене з «вчасно» і світлотою (у темній його несе порожній контур)', () => {
    expect(contrast(policyCalendarPalette.light.notOpen, policyCalendarPalette.light.onTime)).toBeGreaterThanOrEqual(1.5);
  });
});
