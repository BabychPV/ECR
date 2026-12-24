import type { CSSVariablesResolver, MantineTheme } from '@mantine/core';
import { flatten, parseColor } from './contrast';
import { brandTextOnDark, surfaces } from './theme';

/**
 * Layout tokens → CSS variables (`UI-01`, directive No. 15 §1).
 *
 * ⛔ Why a resolver when `theme.ts` exists. Mantine itself expands into CSS only what
 * it knows about: colours, spacing, text sizes. "Four surface levels",
 * `select`, `hover`, `hatch` are not in it at all, and CSS does not read
 * TypeScript. Without this bridge every new screen would write its own `#f6f7fa` — and
 * this is exactly what `FR-14.11` warns against.
 *
 * ⛔ **There is one source of values — `theme.ts`.** There is not a single colour literal here:
 * surfaces come from `surfaces`, accent and focus from `theme.colors.brand`,
 * statuses from `theme.colors.status*`. That is why the customer's answer to
 * `Q15-01b` (brand colours) will cost ten lines in `brand`, not a
 * rework: everything below is recomputed on its own.
 *
 * ⚠ Why the status `--ecr-*` are derived from the current tuples and not from the layout.
 * The layout `--success/--warning/--danger` do not pass what is already guarded:
 * in the dark theme `#4cc38a`/`#e3b341`/`#f97066` give white text 2.22 / 1.95
 * / 2.79 — so they cannot be used as a `filled` fill, and that is exactly how
 * Mantine applies them with `primaryShade: { dark: 5 }`. Directive §1 sets the rule
 * directly: "the right one is the one that passes `contrast.test.ts`". The measured numbers of the current
 * tuples are in the PR report and in `__tests__/cssVariables.test.ts`.
 */

/** Index of the `brand` shade from which the accent is taken in each scheme. */
const AccentShade = { light: 6, dark: 5 } as const;

/**
 * `brand` shade for accent TEXT in the light scheme. In the dark one it is not a tuple
 * index but `brandTextOnDark` (`theme.ts`): one value for text, border and
 * link, replaceable with one line.
 */
const AccentTextShade = { light: 6 } as const;

/** `brand` shade for the focus ring — the same one `motion.css` takes. */
const FocusShade = { light: 6, dark: 4 } as const;

/**
 * Status tuple shade for status text.
 *
 * ⚠ 6 in light — the same index that `variant="filled"`/`outline` takes
 * (`primaryShade.light`). In dark it is 3, not 5: on a dark background the fill
 * shade (`#c92a2a` for error) gives 2.2:1, i.e. the label disappears. Index 3 is
 * the pale end of the scale, measured against the dark `ground`: 12.46 / 11.43 / 9.99.
 */
const StatusShade = { light: 6, dark: 3 } as const;

type Scheme = keyof typeof surfaces;

/** Theme status colours whose `variant="light"`/`"subtle"` paints the text. */
const StatusColors = ['statusError', 'statusWarning', 'statusSuccess'] as const;

/**
 * Text of `variant="light"`/`"subtle"` of status colours — dark scheme.
 *
 * ⛔ Mantine takes this text at index `max(primaryShade.dark − 5, 0)`
 * (`getCSSColorVariables` in `@mantine/core`). With `primaryShade.dark = 5` that is
 * `[0]` — `#fff5f5`/`#fff4e6`/`#ebfbee`, i.e. almost white: a
 * `color="statusError" variant="subtle"` button in the dark theme read as ordinary
 * text, not as an error. The contrast was high (9–17), so no
 * AA threshold saw the defect — what broke was not contrast but the status shade itself.
 *
 * ⚠ Dark scheme only: in light Mantine takes `primaryShade.light` = 6, i.e.
 * exactly `StatusShade.light` — nothing to override.
 */
function statusLightColor(theme: MantineTheme, scheme: Scheme): Record<string, string> {
  if (scheme !== 'dark') return {};

  const out: Record<string, string> = {};
  for (const name of StatusColors) {
    const shade = theme.colors[name]?.[StatusShade.dark];
    if (shade !== undefined) out[`--mantine-color-${name}-light-color`] = shade;
  }

  return out;
}

/** `rgba(...)` from hex and opacity — the same as `alpha()` in `@mantine/core`. */
function withAlpha(hex: string, a: number): string {
  const { r, g, b } = parseColor(hex);

  return `rgba(${r}, ${g}, ${b}, ${a})`;
}

/**
 * Text and border of `variant="outline"` of status colours — dark scheme.
 *
 * ⛔ Mantine takes `--mantine-color-<c>-outline` at index
 * `max(primaryShade.dark − 4, 0)` = `[1]` — `#ffe3e3`/`#ffe8cc`/`#d3f9d8`, i.e.
 * the same almost-white as `light-color` before `statusLightColor`. The comment in
 * `contrast.test.ts` called `[1]` "pale on purpose, so as not to vanish and not to
 * hurt the eyes", but that describes the Mantine default, not a decision: `theme.ts` directly
 * says that indices 0–4 "are not used by any current use". `[3]` is
 * likewise the pale end of the scale (not the fill `[5]`), so it satisfies both reasons from
 * that comment: 8.16–12.46 on all surfaces of the dark scheme.
 *
 * ⚠ `-outline-hover` (hover background) is overridden together: Mantine computes
 * it from the same index, and leaving `[1]` would mean a hover of a different
 * shade than the border.
 */
function statusOutline(theme: MantineTheme, scheme: Scheme): Record<string, string> {
  if (scheme !== 'dark') return {};

  const out: Record<string, string> = {};
  for (const name of StatusColors) {
    const shade = theme.colors[name]?.[StatusShade.dark];
    if (shade === undefined) continue;
    out[`--mantine-color-${name}-outline`] = shade;
    out[`--mantine-color-${name}-outline-hover`] = withAlpha(shade, 0.05);
  }

  return out;
}

/**
 * Background of `variant="light"` and hover of `subtle` of status colours — light scheme.
 *
 * ⛔ Mantine puts `alpha([6], 0.1)` / `alpha([6], 0.12)` on top of the surface. On
 * `sunken` (`#eef0f5`) the `[6]` text on this composite gave error 4.11/3.99,
 * success 4.50/4.36. Alpha cannot fix this: `[6]` of error on `sunken` itself
 * gives only 4.79, so a passing alpha (< 0.03) makes the background grey, not status-coloured.
 *
 * ⚠ Therefore the background is OPAQUE: `[0]` — background, halfway between `[0]` and `[1]` — hover.
 * It does not depend on the surface, hence the contrast is the same on all four:
 * error 5.10/4.80, warning 5.83/5.57, success 5.46/5.28. A full `[1]`
 * for error hover would give 4.51 — right at the limit, which is what we avoid.
 */
function statusLightBackground(theme: MantineTheme, scheme: Scheme): Record<string, string> {
  if (scheme !== 'light') return {};

  const out: Record<string, string> = {};
  for (const name of StatusColors) {
    const tuple = theme.colors[name];
    if (tuple === undefined) continue;
    out[`--mantine-color-${name}-light`] = tuple[0];
    out[`--mantine-color-${name}-light-hover`] = flatten(withAlpha(tuple[1], 0.5), tuple[0]);
    // The same defect on `outline` hover: `alpha([6], 0.05)` on `sunken`
    // gives error 4.44. Opaque `[0]` — 5.10 on every surface.
    out[`--mantine-color-${name}-outline-hover`] = tuple[0];
  }

  return out;
}

/**
 * `brand` as text, border and link — dark scheme.
 *
 * ⛔ Mantine default with `primaryShade.dark = 5`: `light`/`subtle` text is
 * `brand[0]` (`#f4f4fc`), `outline` is `brand[1]` (`#e7e8f8`), i.e. almost white
 * without a brand tint; links and `c="brand"` are `brand[4]` (4.34 on
 * `raised`, below AA). All five variables are aligned to ONE value
 * `brandTextOnDark`. The `filled` fill (`brand[5]`, white 5.81) and the focus ring
 * (`brand[4]`, `motion.css`) are unchanged.
 */
function brandOnDark(scheme: Scheme): Record<string, string> {
  if (scheme !== 'dark') return {};

  return {
    '--mantine-color-brand-light-color': brandTextOnDark,
    '--mantine-color-brand-outline': brandTextOnDark,
    '--mantine-color-brand-outline-hover': withAlpha(brandTextOnDark, 0.05),
    '--mantine-color-brand-text': brandTextOnDark,
    '--mantine-color-anchor': brandTextOnDark,
  };
}

/** Variables of one scheme. */
function schemeVariables(theme: MantineTheme, scheme: Scheme): Record<string, string> {
  const s = surfaces[scheme];

  const brand = theme.colors['brand'] ?? [];
  const success = theme.colors['statusSuccess'] ?? [];
  const warning = theme.colors['statusWarning'] ?? [];
  const danger = theme.colors['statusError'] ?? [];

  const accent = brand[AccentShade[scheme]] ?? s.text;
  const accentText = scheme === 'dark' ? brandTextOnDark : (brand[AccentTextShade.light] ?? s.text);
  const focus = brand[FocusShade[scheme]] ?? s.text;

  return {
    /*
     * ⛔ Overrides of Mantine itself — five variables, and each has a reason:
     * without them the page background, primary and muted text and the field border would remain
     * defaults (`#fff`/`#242424`, `#000`/`#c9c9c9`, `#868e96`, `#ced4da`),
     * i.e. the layout would apply only where someone explicitly wrote `var(--ecr-*)`.
     */
    '--mantine-color-body': s.ground,
    '--mantine-color-text': s.text,
    '--mantine-color-dimmed': s.muted,

    /*
     * ⚠ `borderStrong`, not `border`: this variable paints the border of the INPUT FIELD, i.e.
     * the border of a control, not a divider. Dividers keep
     * `--ecr-border`. The numbers and limit of this change are in the comment on `surfaces`.
     */
    '--mantine-color-default-border': s.borderStrong,

    // Error text and border of every field: Mantine's own `red` has 3.3:1 on a light page, the text needs 4.5:1.
    '--mantine-color-error': 'var(--mantine-color-statusError-text)',

    // Text of `light`/`subtle` status colours — the reason is in `statusLightColor`.
    ...statusLightColor(theme, scheme),
    // Text/border of `outline` (dark) and background of `light` (light) — reasons likewise there.
    ...statusOutline(theme, scheme),
    ...statusLightBackground(theme, scheme),
    // `brand` as text/border/link in dark — the reason is in `brandOnDark`.
    ...brandOnDark(scheme),

    // Surfaces: four depth levels.
    '--ecr-ground': s.ground,
    '--ecr-surface': s.surface,
    '--ecr-sunken': s.sunken,
    '--ecr-raised': s.raised,

    // Lines.
    '--ecr-border': s.border,
    '--ecr-border-strong': s.borderStrong,
    '--ecr-grid-line': s.gridLine,

    // Text of three levels; `faint` — non-content only (see `surfaces`).
    '--ecr-text': s.text,
    '--ecr-muted': s.muted,
    '--ecr-faint': s.faint,

    // Accent and selection — derived from `brand`, do not duplicate it.
    '--ecr-accent': accent,
    '--ecr-accent-text': accentText,
    '--ecr-accent-soft': s.accentSoft,
    '--ecr-select': s.select,
    '--ecr-hover': s.hover,
    '--ecr-focus': focus,

    // Statuses — from the current tuples (reason above).
    '--ecr-success': success[StatusShade[scheme]] ?? s.text,
    '--ecr-warning': warning[StatusShade[scheme]] ?? s.text,
    '--ecr-danger': danger[StatusShade[scheme]] ?? s.text,
    // Background of the "attention" / "problem" status badge (`UI-27`, `StatusBadge`).
    '--ecr-warning-soft': s.warningSoft,
    '--ecr-danger-soft': s.dangerSoft,

    // Grid: background of a computed cell and hatching of a closed one.
    '--ecr-calc-bg': s.calcBg,
    '--ecr-hatch': s.hatch,
  };
}

/**
 * Resolver for `MantineProvider`.
 *
 * ⚠ `variables` is empty on purpose: every token below has TWO values — light
 * and dark — and none that does not depend on the scheme. Putting anything in `variables`
 * would mean it would not switch together with the theme, and this will be noticeable only
 * on screen.
 */
export const cssVariablesResolver: CSSVariablesResolver = (theme) => ({
  variables: {},
  light: schemeVariables(theme, 'light'),
  dark: schemeVariables(theme, 'dark'),
});
