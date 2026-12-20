import { DEFAULT_THEME, mergeMantineTheme } from '@mantine/core';
import { describe, it, expect } from 'vitest';
import { AA, contrast } from '../contrast';
import { cssVariablesResolver } from '../cssVariables';
import { brand, cellState, surfaces, theme } from '../theme';

/**
 * Layout tokens reach the CSS, and reach it READABLE (`UI-01`, `ФВ-14.17`).
 *
 * ⛔ Why a separate suite when `contrast.test.ts` already exists. That one computes
 * contrast over the VALUES from `theme.ts`, i.e. proves that good numbers lie in the
 * object. It stays green if the resolver does not emit a variable at all,
 * emits it for only one scheme or mixes up light and dark: the screen
 * would show the Mantine default while the gate is green. Here the resolver's OUTPUT is checked, and
 * pairs are taken by variable NAMES, not by values from the theme.
 *
 * ⚠ Both sides, and the second matters more than the first. First side: a corrupted token
 * (the dark theme surface made light) must fail the contrast check.
 * Second side: a MISSING variable must fail it too, not "pass because nothing
 * is violated". This very trap just cost us `expectFocusRing`: the probe
 * did not find the element and returned "no violations". So access to a variable goes
 * through `readVar()`, which THROWS on a missing name rather than returning
 * `undefined`; its behaviour is checked separately, below.
 */

const Schemes = ['light', 'dark'] as const;
type Scheme = (typeof Schemes)[number];

/** The resolver's real output for one scheme, as the browser will see it. */
function resolve(scheme: Scheme): Record<string, string> {
  const full = mergeMantineTheme(DEFAULT_THEME, theme);
  const out = cssVariablesResolver(full);

  // Same order as in Mantine: shared variables, the scheme on top of them.
  return { ...out.variables, ...out[scheme] };
}

/**
 * Variable value; a missing variable is a FAILURE, not `undefined`.
 *
 * ⛔ This is the second side of the proof. Returning `undefined` would mean any
 * check below silently turns into `expect(undefined)`: it would either fail with an
 * unclear message or (like `expectFocusRing`) count the
 * absence of the carrier as the absence of a problem.
 */
function readVar(vars: Record<string, string>, name: string): string {
  const value = vars[name];

  if (value === undefined || value.trim().length === 0) {
    throw new Error(
      `резолвер не віддав «${name}» — це порушення, а не «нема чого перевіряти». ` +
        `Є: ${Object.keys(vars).sort().join(', ')}`,
    );
  }

  return value;
}

/** All names the resolver must emit for EVERY scheme. */
const Required = [
  // Mantine's own overrides.
  '--mantine-color-body',
  '--mantine-color-text',
  '--mantine-color-dimmed',
  '--mantine-color-default-border',

  // Surfaces.
  '--ecr-ground',
  '--ecr-surface',
  '--ecr-sunken',
  '--ecr-raised',

  // Lines.
  '--ecr-border',
  '--ecr-border-strong',
  '--ecr-grid-line',

  // Text.
  '--ecr-text',
  '--ecr-muted',
  '--ecr-faint',

  // Accent and highlight.
  '--ecr-accent',
  '--ecr-accent-text',
  '--ecr-accent-soft',
  '--ecr-select',
  '--ecr-hover',
  '--ecr-focus',

  // Statuses.
  '--ecr-success',
  '--ecr-warning',
  '--ecr-danger',
  '--ecr-warning-soft',
  '--ecr-danger-soft',

  // Grid.
  '--ecr-calc-bg',
  '--ecr-hatch',
] as const;

/** Surfaces on which text may end up in the application. */
const Backdrops = [
  '--ecr-ground',
  '--ecr-surface',
  '--ecr-sunken',
  '--ecr-raised',
  '--ecr-select',
  '--ecr-hover',
  '--ecr-calc-bg',
  '--ecr-accent-soft',
  // UI-27: background of the "attention" / "problem" badges; the state label sits on it.
  '--ecr-warning-soft',
  '--ecr-danger-soft',
] as const;

/** "Page" surfaces: content text and statuses sit on them. */
const Pages = ['--ecr-ground', '--ecr-surface', '--ecr-sunken', '--ecr-raised'] as const;

describe('UI-01: резолвер віддає токени макета обом схемам', () => {
  it.each(Schemes)('схема «%s»: жодна змінна не загубилася', (scheme) => {
    const vars = resolve(scheme);

    // ⛔ Exactly `readVar`, not `toHaveProperty`: the same function through which
    // all the measurements below go, otherwise the list and the measurements could diverge.
    for (const name of Required) {
      expect(() => readVar(vars, name), name).not.toThrow();
    }
  });

  it.each(Schemes)('схема «%s»: кожне значення — розбірний колір', (scheme) => {
    const vars = resolve(scheme);

    for (const name of Required) {
      // `contrast` throws on an unparseable and on a semi-transparent value, and both are
      // a defect here: a semi-transparent surface would make all the measurements below fiction.
      expect(() => contrast(readVar(vars, name), '#ffffff'), name).not.toThrow();
    }
  });

  it.each(Schemes)('схема «%s»: контентний текст читається на кожній поверхні', (scheme) => {
    const vars = resolve(scheme);

    for (const bg of Backdrops) {
      for (const fg of ['--ecr-text', '--ecr-muted'] as const) {
        const value = contrast(readVar(vars, fg), readVar(vars, bg));

        expect(value, `${scheme}: ${fg} на ${bg}`).toBeGreaterThanOrEqual(AA.text);
      }
    }
  });

  it.each(Schemes)('схема «%s»: `faint` тримає поріг неконтентного на кожній поверхні', (scheme) => {
    const vars = resolve(scheme);

    // ⚠ `AA.nonText`, not `AA.text`, and this is not a loosening to get a pass:
    // `faint` by the convention of directive №15 §1 is only separators and
    // placeholder, i.e. non-content. That is exactly why the mockup's `#8b91a5` is NOT
    // accepted here: it fails even this threshold (2.58–2.93 on all light
    // surfaces except pure white).
    for (const bg of Backdrops) {
      const value = contrast(readVar(vars, '--ecr-faint'), readVar(vars, bg));

      expect(value, `${scheme}: --ecr-faint на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
    }
  });

  it.each(Schemes)('схема «%s»: межу поля вводу видно на кожній поверхні', (scheme) => {
    const vars = resolve(scheme);

    /*
     * ⛔ This check appeared after `theme.ts` carried a measured
     * defect in its OWN comment ("both below 3:1") and none of the 1200+
     * tests saw it: the suite measured `faint`, `focus`, state lines and
     * text, everything except the CONTROL border. A defect named in a comment that
     * nobody measures lives exactly as long as nobody stops reading the comment.
     *
     * ⚠ What is measured is `--mantine-color-default-border`, not `--ecr-border-strong`:
     * on screen the field border is drawn by the former, and if the resolver ever stopped
     * deriving it from `borderStrong`, a check on `--ecr-*` would stay green
     * with an invisible border. That they are equal today is guarded by a separate `it`
     * below ("Mantine's own variables are overridden by ours").
     *
     * ⚠ `AA.nonText` (3:1) is the threshold for a graphical control element (WCAG 1.4.11),
     * not a loosening to get a pass: the field border carries no text.
     */
    for (const bg of Backdrops) {
      const value = contrast(readVar(vars, '--mantine-color-default-border'), readVar(vars, bg));

      expect(value, `${scheme}: межа поля вводу на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
    }
  });

  it.each(Schemes)('схема «%s»: піктограма бейджа видна на власному м\'якому тлі (UI-27)', (scheme) => {
    const vars = resolve(scheme);

    // ⚠ `AA.nonText`: the icon is a graphical sign next to a label, the text
    // is carried by the label itself (its contrast on these backgrounds is measured by `Backdrops` above).
    for (const [icon, bg] of [
      ['--ecr-warning', '--ecr-warning-soft'],
      ['--ecr-danger', '--ecr-danger-soft'],
      ['--ecr-accent-text', '--ecr-accent-soft'],
    ] as const) {
      const value = contrast(readVar(vars, icon), readVar(vars, bg));

      expect(value, `${scheme}: ${icon} на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
    }
  });

  it.each(Schemes)('схема «%s»: акцентний текст і статуси читаються на сторінці', (scheme) => {
    const vars = resolve(scheme);

    for (const bg of Pages) {
      for (const fg of ['--ecr-accent-text', '--ecr-success', '--ecr-warning', '--ecr-danger'] as const) {
        const value = contrast(readVar(vars, fg), readVar(vars, bg));

        expect(value, `${scheme}: ${fg} на ${bg}`).toBeGreaterThanOrEqual(AA.text);
      }
    }
  });

  it.each(Schemes)('схема «%s»: кільце фокуса видно на кожній поверхні', (scheme) => {
    const vars = resolve(scheme);

    for (const bg of Pages) {
      const value = contrast(readVar(vars, '--ecr-focus'), readVar(vars, bg));

      expect(value, `${scheme}: --ecr-focus на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
    }
  });

  it.each(Schemes)('схема «%s»: напис на заливці акценту читається', (scheme) => {
    const vars = resolve(scheme);

    // White label on `variant="filled"`: the same pair already gated in
    // `contrast.test.ts` via `brand[6]`/`brand[5]`; here it is checked from the
    // OUTPUT side, i.e. it also catches the resolver picking the wrong shade.
    expect(
      contrast('#ffffff', readVar(vars, '--ecr-accent')),
      `${scheme}: білий напис на --ecr-accent`,
    ).toBeGreaterThanOrEqual(AA.text);
  });
});

describe('UI-01: вивід не розходиться з `theme.ts`', () => {
  it.each(Schemes)('схема «%s»: поверхні — рівно ті, що в `surfaces`', (scheme) => {
    const vars = resolve(scheme);
    const s = surfaces[scheme];

    // ⛔ Not cosmetics: a resolver that emits LIGHT values into the dark block
    // passes all the contrast checks above (a light pair is contrasty on its
    // own) and still turns the dark theme white.
    expect(readVar(vars, '--ecr-ground')).toBe(s.ground);
    expect(readVar(vars, '--ecr-surface')).toBe(s.surface);
    expect(readVar(vars, '--ecr-sunken')).toBe(s.sunken);
    expect(readVar(vars, '--ecr-raised')).toBe(s.raised);
    expect(readVar(vars, '--ecr-text')).toBe(s.text);
    expect(readVar(vars, '--ecr-muted')).toBe(s.muted);
    expect(readVar(vars, '--ecr-faint')).toBe(s.faint);
    expect(readVar(vars, '--ecr-grid-line')).toBe(s.gridLine);
    expect(readVar(vars, '--ecr-hatch')).toBe(s.hatch);
    expect(readVar(vars, '--ecr-warning-soft')).toBe(s.warningSoft);
    expect(readVar(vars, '--ecr-danger-soft')).toBe(s.dangerSoft);
  });

  it.each(Schemes)('схема «%s»: власні змінні Mantine перебиті нашими', (scheme) => {
    const vars = resolve(scheme);

    // Without these four lines the layout would apply only where someone explicitly wrote
    // `var(--ecr-*)`, and the rest of the page would stay on Mantine defaults.
    expect(readVar(vars, '--mantine-color-body')).toBe(readVar(vars, '--ecr-ground'));
    expect(readVar(vars, '--mantine-color-text')).toBe(readVar(vars, '--ecr-text'));
    expect(readVar(vars, '--mantine-color-dimmed')).toBe(readVar(vars, '--ecr-muted'));
    expect(readVar(vars, '--mantine-color-default-border')).toBe(
      readVar(vars, '--ecr-border-strong'),
    );
  });

  it('акцент виводиться з `brand`, а не дублює його літералом', () => {
    // ⛔ Condition `Q15-01b`: the brand colour must be replaceable in ONE place.
    // If the resolver carried its own copy of the indigo, the customer's answer would cost
    // two edits, and the second would inevitably lag behind.
    expect(readVar(resolve('light'), '--ecr-accent')).toBe(brand[6]);
    expect(readVar(resolve('dark'), '--ecr-accent')).toBe(brand[5]);
    expect(readVar(resolve('light'), '--ecr-focus')).toBe(brand[6]);
    expect(readVar(resolve('dark'), '--ecr-focus')).toBe(brand[4]);
  });

  it('схеми не збігаються: темний блок не є копією світлого', () => {
    const light = resolve('light');
    const dark = resolve('dark');

    // ⚠ The cheapest way to break the resolver is to return `light` in both fields.
    // All the contrast measurements stay green in that case.
    for (const name of ['--ecr-ground', '--ecr-surface', '--ecr-text', '--ecr-muted'] as const) {
      expect(readVar(light, name), name).not.toBe(readVar(dark, name));
    }
  });
});

describe('UI-01: нове тло сторінки не зіпсувало сітку', () => {
  /**
   * ⛔ `--mantine-color-body` moved from `#ffffff`/`#242424` to `ground`, and
   * cell state borders are gated (`cellStateMeasured.test.ts`, gate 3) against
   * `themeSurface`, i.e. against the OLD background. This check closes the gap:
   * the lines must stay visible on the background that is now really on screen.
   */
  it.each(Schemes)('схема «%s»: межі станів видно на новому тлі', (scheme) => {
    const vars = resolve(scheme);
    const names = Object.keys(cellState) as (keyof typeof cellState)[];

    for (const name of names) {
      for (const bg of ['--ecr-ground', '--ecr-surface'] as const) {
        const value = contrast(cellState[name][scheme].line, readVar(vars, bg));

        expect(value, `${scheme}: межа «${name}» на ${bg}`).toBeGreaterThanOrEqual(AA.nonText);
      }
    }
  });
});

describe('UI-01: сама перевірка ловить обидва боки', () => {
  /**
   * ⚠ Calibration without which everything above could be green for the wrong
   * reason. What is checked is not the product but the ruler: that `readVar` fails on a
   * missing variable and that the measurement fails on a corrupted value.
   */
  it('зникла змінна — падіння, а не «порушень немає»', () => {
    const vars = resolve('dark');
    const without = { ...vars };
    delete without['--ecr-surface'];

    expect(() => readVar(without, '--ecr-surface')).toThrow(/не віддав/);
  });

  it('порожнє значення — теж падіння', () => {
    expect(() => readVar({ '--ecr-surface': '   ' }, '--ecr-surface')).toThrow(/не віддав/);
  });

  it('зіпсована поверхня темної теми валить вимір контрасту', () => {
    const vars = { ...resolve('dark'), '--ecr-surface': '#ffffff' };

    // Exactly the mutation named in the PR description: make the dark surface light.
    // Dark theme text (`#e6e8f0`) on white gives ~1.2:1.
    expect(contrast(readVar(vars, '--ecr-text'), readVar(vars, '--ecr-surface'))).toBeLessThan(
      AA.text,
    );
  });

  it('обчислення контрасту дає відомі значення', () => {
    // The ruler itself: a function that always returns 21 would make everything
    // above green.
    expect(contrast('#000000', '#ffffff')).toBeCloseTo(21, 5);
    expect(contrast('#ffffff', '#ffffff')).toBeCloseTo(1, 5);
  });
});
