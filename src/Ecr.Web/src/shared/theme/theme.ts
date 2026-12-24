import { createTheme, rem, type MantineColorsTuple } from '@mantine/core';
import { closeModalButtonProps, closeNotificationButtonProps } from '@/shared/ui/a11yLabels';
import { menuDefaults } from './menuDefaults';
import { dialogComponents } from './dialogDefaults';

/** `z-index` of the drawers: below Mantine's `Modal` (200), above the page panels (≤ 150). */
export const DrawerZIndex = 190;

/**
 * Primary colour — the mockup tuple `--brand-50…900`
 * (`docs/design/hybrid/index.html:9`), step `UI-01` of directive no. 15.
 *
 * ⛔ **This is the ONLY place where the brand hue lives.** The customer's colours are a fact
 * we do not know (`Q15-01b` in `CUSTOMER-QUESTIONS.md`, unanswered), so
 * this is a neutral-by-origin indigo from the mockup, and `brand[6]`
 * (`#3b3fa8`) is deliberately taken ≈ the previous `#383ca8`: if the customer names their own
 * colour, replacing it costs exactly the ten lines below. Everything else — `defaultGradient`,
 * the focus ring (`motion.css`), `--ecr-accent*` and `--ecr-focus`
 * (`cssVariables.ts`) — is derived from this tuple, not duplicated from it.
 *
 * ⚠ The values were verified by COMPUTATION, not by eye; measured on the new surfaces
 * (`surfaces` below):
 *   `brand[6]` on white             8.53  (focus ring, light theme; need ≥3)
 *   `brand[6]` on `--ecr-ground`    7.96  (same on the page background; need ≥3)
 *   `brand[4]` on `#242424`         4.48  (focus ring, dark theme;  need ≥3)
 *   `brand[4]` on dark `ground`     5.31  (same on the page background; need ≥3)
 *   white text on `brand[6]`        8.53  (button fill, light;      need ≥4.5)
 *   white text on `brand[5]`        5.81  (button fill, dark;       need ≥4.5)
 * The thresholds are guarded by `__tests__/contrast.test.ts` (first and last two rows) and
 * `__tests__/cssVariables.test.ts` (pairs with surfaces).
 */
export const brand: MantineColorsTuple = [
  '#f4f4fc',
  '#e7e8f8',
  '#cfd1f1',
  '#a9ace3',
  '#7f82d6',
  '#5558c8',
  '#3b3fa8',
  '#2f3290',
  '#24276f',
  '#1a1c50',
];

/**
 * `brand` as TEXT, border and link in the dark theme — ONE value.
 *
 * ✎ 2026-09-22, human decision "at the team's discretion" (`docs/tz/10-decisions.md`).
 * In the dark scheme Mantine took `light`/`subtle` text from `brand[0]` (`#f4f4fc`),
 * and `outline` from `brand[1]` (`#e7e8f8`): almost white, with no brand hue.
 *
 * ⚠ The value is the same hue and saturation as `brand[6]` (HSL 238°, 48 %),
 * lightened to L = 78 %: the smallest step that gives ≥ 4.5 on EVERY dark
 * surface (`surfaces.dark.*`) and on the `light`/hover composites over
 * `ground`/`surface`/`sunken`/`raised`. Measured: `ground` 8.67, `surface`
 * 8.01, `sunken` 8.36, `raised` 7.08, `accentSoft` 6.34; the worst — text on
 * `light-hover` over `raised`, 4.72 (L = 73 %, `#999cdb`, fails: 4.40 on
 * `light-hover` over `surface`).
 * When a brand book arrives, replace this line; `contrast.test.ts` will check the new one.
 */
export const brandTextOnDark = '#acaee2';

/**
 * Status colours — `error` and `warning` (`W4.2`).
 *
 * ⛔ This is not a repaint. `primaryShade: { light: 6, dark: 5 }` (below)
 * applies to EVERY theme colour, not only `brand` — confirmed by reading
 * `getPrimaryShade` in `@mantine/core`: the `filled`/`light`/`outline` variants
 * of any colour take the shade at THIS index. The standard Mantine
 * `red`/`orange` scale is tuned for a typical `primaryShade.dark` (8), not
 * for 5, so a bare `color="red"` in the dark theme still rendered as white
 * text on light red — contrast ~2.2–2.8:1, far below AA. This
 * defect was in the app BEFORE this change, no test simply saw it:
 * `contrast.test.ts` only checked `cellState` and the focus ring.
 *
 * ⚠ The values were chosen by computation (not by eye), by the same method as
 * `cellState`: the checked pairs are `filled` (white label on fill, both
 * schemes), `light` (text on a 10%/15% fill, both schemes) and `outline`
 * (text/border on the page background, both schemes). The calculation is not in the repository
 * (a one-off script), the result is in `contrast.test.ts`, which is the gate.
 */
export const statusError: MantineColorsTuple = [
  '#fff5f5',
  '#ffe3e3',
  '#ffc9c9',
  '#ffa8a8',
  '#ff8787',
  '#c92a2a',
  '#c92a2a',
  '#a61e1e',
  '#a61e1e',
  '#a61e1e',
];

export const statusWarning: MantineColorsTuple = [
  '#fff4e6',
  '#ffe8cc',
  '#ffd8a8',
  '#ffc078',
  '#ffa94d',
  '#a83c0b',
  '#a83c0b',
  '#8a3008',
  '#8a3008',
  '#8a3008',
];

/**
 * Status colour — `success` (`Q-262`, merge of `T7-02`+`T7-03`).
 *
 * ⛔ The same defect as `error`/`warning` above, found by a live measurement:
 * `<Badge color="green">` (default `filled`) gave white text on a fill with
 * a contrast of **2.36:1** (light theme) and **2.01:1** (dark) — both far
 * below AA. `<Alert color="green" variant="light">` in the light theme gave
 * **2.36:1** for the text on its own 10% background. The cause is the same: the standard
 * Mantine `green` scale is tuned for a typical `primaryShade` (8), not for `6`/
 * `5`, which this theme sets via `primaryShade: { light: 6, dark: 5 }`.
 *
 * ⚠ The derivation method is IDENTICAL to `statusWarning`/`statusError` above, not
 * invented anew: indices 0–4 are left at defaults (not used by any
 * current usage), indices 5 and 6 are the same colour found by search
 * (one for both, because both pass the same AA.text=4.5 threshold),
 * indices 7–9 are a darker variant for consistency with the scale. The checked pairs
 * are the same three as for `error`/`warning`: `filled` (white label on fill,
 * both schemes), `light` (text on a 10%/15% fill, both schemes) and `outline`
 * (text/border on the page background, both schemes). The measured numbers are in
 * `contrast.test.ts`.
 */
export const statusSuccess: MantineColorsTuple = [
  '#ebfbee',
  '#d3f9d8',
  '#b2f2bb',
  '#8ce99a',
  '#69db7c',
  '#1a7431',
  '#1a7431',
  '#124f21',
  '#124f21',
  '#124f21',
];

/**
 * Cell states: colour and SHAPE (`FR-14.18`, `D-128`, `D-144`).
 *
 * ⛔ Colour here is the **second** carrier, not the first, and this is not rhetoric but a measured
 * fact. Directive no. 04 §6 counted the original palette, and it turned out:
 * `calculated` and `rounded` differed by ΔE00 = 24.1 for normal vision and by
 * **5.9** for deuteranopia. That is, for every sixteenth man two
 * states, both meaning "the system changed the number", were almost identical.
 *
 * ⚠ `ПК1-03` proved more: **five states cannot in principle be separated by colour
 * alone** for a dichromat — a search of the whole cube gives a ceiling of about 14.7.
 * Therefore the gate rests on `shape`, not on colour.
 *
 * ⛔ The values below were NOT chosen by eye. Each went through a search with three
 * constraints (contrast ≥ 3:1 against its own fill and against the background, hue
 * semantics, ΔE00 ≥ 20 in normal vision) and was measured in three simulations
 * of dichromacy. The measured numbers are in `cellState.test.ts`, which are also the gates.
 *
 * What changed under `D-144` and why:
 *
 * | State | Was | Now | Reason |
 * |---|---|---|---|
 * | `calculated` light | `#1a5aa8` | `#0a4a98` | the pair with `rounded` gave ΔE00 18.2 < 20 |
 * | `rounded` light | `#6b3fb0` | `#8844ff` | deuteranopia: 1.3 → 11.7 (`ПК1-02`) |
 * | `orphaned` light | `#b3170c` | `#7a0f08` | the pair with `dirty` under deuteranopia: 2.7 → 11.7 |
 * | `dirty` dark | `#f0b429` | `#ffd24d` | raise the pair with `orphaned` |
 * | `readOnly` dark | `#9e9e9e` | `#9a9a9a` | separate from `calculated` |
 * | `calculated` dark | `#6faae0` | `#9fd0ff` | the pair with `rounded`: 2.0 → 13.7 |
 * | `orphaned` dark | `#f07369` | `#e85c48` | same |
 * | `rounded` dark | `#b48ae8` | `#a855f7` | same |
 *
 * ⚠ The fills stay pale on purpose (`ПК1-03`): a table of saturated
 * cells is unfit for eight hours of work. The distinction is carried by shape.
 */
export const cellState = {
  /** Unsaved edit. */
  dirty: {
    light: { bg: '#fff8e1', line: '#8a6100' },
    dark: { bg: '#3a3320', line: '#ffd24d' },
    marker: 'corner',
    shape: 'solid-bar-corner',
  },

  /** Read-only by the template description or permissions. */
  readOnly: {
    light: { bg: '#f5f5f5', line: '#616161' },
    dark: { bg: '#2a2a2a', line: '#9a9a9a' },
    // ✎ UAT 08.11 (human: "remove the hatching, keep the lock"): the shape is a lock in the corner, not hatching.
    marker: 'lock',
    shape: 'lock',
  },

  /** Calculated by the system: the value will change on the next recalculation. */
  calculated: {
    light: { bg: '#eef6ff', line: '#0a4a98' },
    dark: { bg: '#1e2a38', line: '#9fd0ff' },
    marker: 'formula',
    shape: 'dashed-bar-formula',
  },

  /** The row lost its reference to the registry (`FR-8.13`). */
  orphaned: {
    light: { bg: '#fdecea', line: '#7a0f08' },
    dark: { bg: '#3a2422', line: '#e85c48' },
    marker: 'warning',
    shape: 'double-bar-warning',
  },

  /** The value was rounded on paste (`D-116`). */
  rounded: {
    light: { bg: '#f3e8fd', line: '#8844ff' },
    dark: { bg: '#2e2438', line: '#a855f7' },
    marker: 'dot',
    shape: 'dotted-bar-dot',
  },
} as const;

/**
 * ✎ DOCUX L2 (plan `docs/build/UX-REVIEW-document-screen.md` §4.2): "a value is required here" — the word "Required" in an
 * empty cell, its inner border and the header asterisk. `block` — the sheet cannot be submitted without a value; `warn` — the row will not
 * be calculated. The mirror is `--ecr-cell-required-*` in `cell-states.css`.
 *
 * ⛔ The colour carries TEXT (the word in the cell), so the threshold is 4.5:1 against EVERY state fill (`cellState.*.bg`) and the grid
 * surface (`themeSurface.*.body`) in both themes (`contrast.test.ts`). The worst pairs: light `block` 5.84 (on `rounded`),
 * `warn` 4.69 (on `rounded`); dark `block` 6.13 (on `dirty`), `warn` 8.71 (on `dirty`). The former dark `#f07369`
 * gave 4.40:1 on "dirty" (BUG-12).
 */
export const cellRequired = {
  block: { light: '#b3170c', dark: '#ff9a8f' },
  warn: { light: '#8a6100', dark: '#ffd24d' },
} as const;

/**
 * The frame of a cell whose value isn't the submitted one any more: at least 3:1 against every state fill and the grid surface
 * (`contrast.test.ts`). The shape, a whole frame, tells the state; no other state has it.
 */
export const cellSinceSubmission = { light: '#0b7285', dark: '#3bc9db' } as const;

/**
 * Surfaces and text of the mockup (`UI-01`, directive no. 15 §1, rows `--ground…--hatch`).
 *
 * ⛔ Why a separate object and not a set of fields in `createTheme`: Mantine has no
 * notion of "four surface levels". `--mantine-color-body` is one, and it
 * equals `ground`; the rest (`surface` — a panel, `sunken` — a recess,
 * `raised` — what pops up) exist only as `--ecr-*`, which
 * `cssVariables.ts` emits. The values live HERE, not in `tokens.css`, because otherwise
 * a second source of truth would appear, as already happened with `cell-states.css`
 * (`ФВ-14.11`).
 *
 * ⚠ Two values are NOT taken from the mockup verbatim, and both for the same reason:
 * the mockup value fails the threshold (the directive §1 states the rule directly — "the right one is the one
 * that passes `contrast.test.ts`").
 *
 * 1. `light.faint`: the mockup gives `#8b91a5`, and it fails even the soft threshold
 *    3:1 on the page background — 2.93 on `ground`, 2.75 on `sunken`, 2.75 on
 *    `select`, 2.58 on `accentSoft` (it passes only on pure white — 3.14).
 *    Here `#7d8496`: 3.49 / 3.28 / 3.27 / 3.08 respectively. The dark `faint`
 *    (`#727a92`) is taken from the mockup unchanged — it passes 3:1 on all dark
 *    surfaces (minimum 3.14 on `accentSoft`).
 * 2. `borderStrong` — the border of an input field, i.e. the border of a CONTROL, not a divider
 *    (`--mantine-color-default-border` takes its output from here, not from `border`).
 *    ✎ 2026-09-19: the mockup `#b9becd`/`#4a516b` were replaced. The previous wording
 *    of this paragraph named the defect directly and left it open — "both
 *    are below 3:1, closing it requires a colour that is not in the mockup". Human
 *    decision: make it darker until it passes 3:1 in BOTH themes, without
 *    touching the threshold. Measured on all eight surfaces (`Backdrops` in
 *    `cssVariables.test.ts`):
 *
 *      mockup light `#b9becd` — 1.53…1.86 (worst on `accentSoft`);
 *      mockup dark  `#4a516b` — 1.71…2.35 (same place);
 *      here light `#7b8294` — 3.17…3.84;
 *      here dark  `#767e97` — 3.33…4.55.
 *
 *    ⚠ Honestly about the choice: "slightly darker" does not exist. The 3:1 threshold on the tightest
 *    surface (`accentSoft`) puts the border exactly where `faint` already stands
 *    (the contrast between them is 1.03 light / 1.06 dark, i.e. indistinguishable to the eye).
 *    The mockup border was twice as light as needed, not one step.
 *    ⛔ The tokens are NOT merged into one despite the matching values: `faint` is dividers and
 *    placeholder, `borderStrong` is controls. A shared value today does not
 *    mean a shared fate tomorrow, and merging would make any change to one
 *    a silent change to the other.
 */
export const surfaces = {
  light: {
    ground: '#f6f7fa',
    surface: '#ffffff',
    sunken: '#eef0f5',
    raised: '#ffffff',
    border: '#dadde6',
    borderStrong: '#7b8294',
    gridLine: '#e3e5ec',
    text: '#1b1e2b',
    muted: '#5b6175',
    faint: '#7d8496',
    accentSoft: '#e7e8f8',
    // Badge background for "attention" / "problem" (`UI-27`, mockup `--warning-soft`/`--danger-soft`, values verbatim).
    warningSoft: '#fbf2dc',
    dangerSoft: '#fceae8',
    select: '#eeeffb',
    hover: '#f1f2f7',
    calcBg: '#f3f4f8',
    hatch: '#e6e8ef',
  },
  dark: {
    ground: '#12141c',
    surface: '#191c27',
    sunken: '#151822',
    raised: '#222636',
    border: '#2e3346',
    borderStrong: '#767e97',
    gridLine: '#272b3b',
    text: '#e6e8f0',
    muted: '#9aa1b5',
    faint: '#727a92',
    accentSoft: '#272b55',
    warningSoft: '#2d2610',
    dangerSoft: '#36191a',
    select: '#22264a',
    hover: '#202432',
    calcBg: '#1e2230',
    hatch: '#262a3a',
  },
} as const;

/**
 * Surface and text of the **document grid** — what the cell contrast
 * is computed against (`FR-14.17`).
 *
 * ⛔ This is NOT the page background. Since `UI-01` the page background is set by `surfaces.*.ground`
 * (`--mantine-color-body`), and these two values were left unchanged on purpose:
 * they are duplicated in `cell-states.css` (`--ecr-grid-surface`,
 * `--ecr-grid-text`), and exactly this pair is read by `contrast.test.ts`,
 * `cellStateMeasured.test.ts` and `gridCellContrast.test.ts`. Moving them here without
 * moving `cell-states.css` would mean the gate measures a colour that is not
 * on screen — exactly the defect these gates catch.
 *
 * ⚠ The divergence is named, not hidden: in the dark theme the grid stays on
 * `#242424`, while the page becomes `#12141c`. The direction of the divergence is safe — the real
 * contrast is HIGHER than the measured one (`#c9c9c9` on `#12141c` — 9.9 versus 7.2), so
 * there will be no false green. Merging both sources is a separate PR, owned by
 * `cell-states.css` (steps `UI-03`/`UI-08`).
 */
export const themeSurface = {
  light: { body: '#ffffff', text: '#000000' },
  dark: { body: '#242424', text: '#c9c9c9' },
} as const;

/**
 * The theme is the **single source** of all visual values (`FR-14.11`, `D-126`).
 *
 * ⛔ Components never contain a literal: no `#1a73e8`, no `padding: 12px`,
 * no `font-size: 13px`. The reason is not tidiness: fifteen areas were written at
 * different times, and without a single source they would drift into five shades of grey,
 * and bringing them back would cost more than writing them anew.
 */
export const theme = createTheme({
  colors: { brand, statusError, statusWarning, statusSuccess },
  primaryColor: 'brand',
  primaryShade: { light: 6, dark: 5 },

  /**
   * The "gradient" itself — from deep blue to lilac.
   *
   * ⚠ Declared HERE, not in components: `variant="gradient"` in Mantine without
   * `defaultGradient` forces every place to write its own colour pair, and within
   * half a year there are five different ones. The same rule as for the rest of the theme
   * (`ФВ-14.11`).
   *
   * ⛔ The gradient is decoration, not a carrier of meaning: it fits a header or an
   * empty state, but NOT what must be read. Text over a
   * gradient has no guaranteed contrast — its end points
   * (`brand[8]`/`brand[5]`) give white 13.17 and 5.81, but any
   * intermediate point is not measured, and grid cell states have their own
   * tokens measured by ΔE00 (`cellState`) and are not painted with the gradient.
   */
  defaultGradient: { from: 'brand.8', to: 'brand.5', deg: 135 },

  /**
   * ✎ 2026-09-19, `Q15-01a` CLOSED. The previous wording of this paragraph stood
   * on the system stack **without** `IBM Plex` for a direct reason: "adding it
   * is `Q15-01a`, which the customer has not answered, and the customer's font
   * must not be invented". The answer arrived: IBM Plex is allowed, **self-hosting only**.
   *
   * ⛔ Self-hosting is not an implementation detail but the condition itself. The `@fontsource/*` packages
   * put `.woff2` into our own build; there is no request to `fonts.googleapis.com`
   * or any other external host. Otherwise every operator login would tell
   * a third party when and from where they logged in, and on a network without external
   * access the app would render in the system font — i.e. differently from the
   * acceptance screenshots.
   *
   * ⚠ The system stack stays BEHIND, it does not go away, and `system-ui` in it is
   * also a condition of the answer. This is not a formality: `font-display: swap` means that the
   * first frame is drawn with exactly this stack while `.woff2` travels over the network.
   *
   * ⚠ What changes visibly: **everything**. The interface typeface is different on every
   * screen, and the e2e snapshots will shift — this is expected, not a regression.
   *
   * ⚠ `fontFamilyMonospace`: `IBM Plex Mono` in front of the same system
   * monospace fonts that stood here before (`Cascadia Mono`, `Consolas`,
   * `SFMono-Regular`, `Menlo`) — they remain as a safeguard while loading
   * and for the case when `.woff2` did not arrive.
   */
  fontFamily:
    '"IBM Plex Sans", "Segoe UI", system-ui, -apple-system, "Helvetica Neue", Arial, sans-serif',
  fontFamilyMonospace:
    '"IBM Plex Mono", "Cascadia Mono", Consolas, "SFMono-Regular", Menlo, "Courier New", monospace',

  /**
   * ⛔ `rem(N)`, not `'Npx'`: Mantine puts the string into `--mantine-font-size-*` VERBATIM, so bare px are
   * not multiplied by `--mantine-scale` and A+/A++ would not enlarge any font (e2e `textSize.spec.ts`).
   * `rem(N)` = `calc(N/16 rem * var(--mantine-scale))`; at size A (scale 1) the look is the same.
   */
  fontSizes: { xs: rem(11), sm: rem(13), md: rem(15), lg: rem(17), xl: rem(20) },
  lineHeights: { xs: '1.3', sm: '1.45', md: '1.5', lg: '1.5', xl: '1.5' },

  /**
   * The scale is a multiple of 4 (`FR-14.12`). There are deliberately no intermediate values: the eye does not
   * see the difference between 13 and 14 pixels, but does see the inconsistency of two
   * neighbouring panels.
   */
  spacing: { xs: '4px', sm: '8px', md: '12px', lg: '16px', xl: '24px' },

  /**
   * Mockup radii (`--r1: 4px`, `--r2: 6px`; directive no. 15 §1).
   *
   * ⚠ `sm` was 3 px — the mockup has no such value at all, and `defaultRadius:
   * 'sm'` handed it to EVERY component. The scale is shifted entirely, not only
   * in one position: otherwise `sm` (4) would coincide with the current `md` (4), and the choice between
   * the two steps would stop meaning anything — the same flaw that
   * `tokens.test.ts` already gates for `spacing`.
   */
  radius: { xs: '2px', sm: '4px', md: '6px', lg: '8px', xl: '12px' },
  defaultRadius: 'sm',

  /**
   * Headings (`--fs-h3: 18px`, `--fs-h2: 22px`; directive no. 15 §1).
   *
   * ⚠ Only h2 and h3: the mockup sets no other sizes, and inventing h1/h4/h5/h6
   * "to make the scale complete" would put into the theme numbers nobody
   * has seen. Mantine keeps its own defaults for them.
   */
  headings: {
    sizes: {
      h2: { fontSize: rem(22) },
      h3: { fontSize: rem(18) },
    },
  },

  other: {
    /**
     * Motion ≤ 150 ms (`FR-14.27`, `D-129`). There are NO longer values in the theme, so that there
     * are none in components either: an operator changes route two hundred times a day, and
     * 300 ms of animation is five minutes of waiting per week.
     */
    motionFast: '80ms',
    motionBase: '150ms',

    /**
     * Motion curve (`PR nav-arch #7`, directive B6: "durations AND easing —
     * are also tokens... not random numbers on every component"). Before this
     * card the duration (above) was already a token, but the curve was not: all existing
     * places (`Modal`/`Drawer`/`Tooltip` below) simply passed no curve of their own
     * (Mantine uses its default), so there was no divergence YET, but
     * the very first new transition (this card's route fade, `routeTransition
     * .css`) would have set its own number had there been no named one to take
     * it from. `ease-out` is deliberately NOT a custom cubic-bezier: motion is already
     * ≤150 ms (`FR-14.27`), and inventing a curve for an interval a person
     * barely has time to see is invented precision with no invented benefit.
     */
    motionEasing: 'ease-out',

    /**
     * Two densities (`FR-14.14`, `D-131`). `compact` by default is not
     * a saving but an answer to "how many rows do I see without scrolling".
     */
    rowHeightCompact: 28,
    rowHeightComfortable: 36,
  },

  components: {
    Button: { defaultProps: { size: 'sm' } },
    TextInput: { defaultProps: { size: 'sm' } },
    // a11y: Mantine arrows (data-direction, tabindex=-1) have no name; keyboard arrows and input remain.
    // D10: explicit `withKeyboardEvents` — ↑/↓ is the only value step without arrows (numberInputControls.test).
    NumberInput: { defaultProps: { size: 'sm', hideControls: true, withKeyboardEvents: true } },
    // a11y: highlight of the row under the mouse — the mockup `hover` token, not Mantine's `dark-5`
    // (#3b3b3b): on it `muted` gave 4.34 < 4.5 in the dark theme (axe, row under the cursor).
    Table: { defaultProps: { verticalSpacing: 'xs', horizontalSpacing: 'sm', highlightOnHoverColor: 'var(--ecr-hover)' } },

    // ⚠ The transition duration is set HERE, not in every dialog: otherwise the very first
    // new screen would set its own.
    // ⛔ Audit pass 5: the modal close button had no `aria-label`
    // (Mantine sets no default) — the screen reader announced only "button",
    // with no hint of the action. The string is static, not via `t()`:
    // `theme` is created EXACTLY ONCE at module load (FR-14.11,
    // `App.tsx`), long before the string catalogue is loaded from the
    // server — a substitution here would freeze forever as `⟦common.close⟧`.
    // The same compromise already accepted for `Breadcrumbs.tsx`
    // (`aria-label="Show all breadcrumbs"`) — the text is for the screen reader only,
    // not a visible UI label.
    // ✎ P3-N6: this is now the getter `closeModalButtonProps` (catalogue `common.close`, English fallback):
    // read at modal render time, not at theme import, so ru/kz do not hear "Close".
    Modal: {
      defaultProps: { transitionProps: { duration: 150 }, closeButtonProps: closeModalButtonProps },
    },
    // ⛔ The same as in `Modal` above, and for the same reason — but for notifications,
    // and this was found by walking the interface as a user
    // (`docs/build/UI-WALKTHROUGH.md`, F8). Mantine draws the toast cross via
    // `<CloseButton>` without text and without `aria-label`, so the reader announces
    // "button" — and this is the ONLY action that removes a notification from the screen.
    //
    // ⚠ Here, and not only in `shared/ui/notify.ts`: eleven places call
    // `notifications.show(...)` bypassing that wrapper (`SheetActions.tsx`,
    // `DocumentPage.tsx`, `ExportButton.tsx`, `UserAccessEditor.tsx`,
    // `CreateMappingModal.tsx`, `SourcesPage.tsx`, `PeriodsPage.tsx`,
    // `SnapshotsPage.tsx`, `GrantsPanel.tsx`). A fix only in the wrapper
    // would close two calls out of thirteen and would read as "F8 closed".
    //
    // ✎ `X-26`: the label comes from the catalogue, with an English fallback (`a11yLabels.ts`);
    // the getter reads the catalogue at toast render time, not at theme import.
    Notification: { defaultProps: { closeButtonProps: closeNotificationButtonProps } },
    /*
     * ⛔ The drawer sits BELOW `Modal` (200): a dialog opened from a drawer ("Cancel job" on `/admin/jobs`) must
     * be on top. With equal `z-index` the order is decided by portal order, and the `Modal` portal of the page mounts
     * earlier than the drawer, so the drawer covered the confirmation (live defect 16.12, 1024 and 1600 px).
     */
    Drawer: { defaultProps: { transitionProps: { duration: 150 }, zIndex: DrawerZIndex } },
    Tooltip: { defaultProps: { transitionProps: { duration: 80 } } },
    // G3 (A-09, C-06, C-07): lists and menus close on scroll, Enter/Esc in search — `menuDefaults.ts`.
    ...menuDefaults,
    ...dialogComponents,
  },
});
