import type { CSSProperties } from 'react';
import type { CellStyleDto } from '@/api/types';
import { AA, contrast } from '@/shared/theme/contrast';
import { themeSurface } from '@/shared/theme/theme';

/**
 * Column styling in the live grid — directive
 * `docs/build/directive-registry-lookup-and-cell-style.md`, Part B, PR
 * B2: the style set by the template author (`ColumnDef.StyleId`) is ADDED to
 * the cell's look and does not replace the five semantic states (`cellState.ts`).
 *
 * ✎ `X-10`. The author's text colour and fill go not as inline `color`/
 * `backgroundColor` properties but as VARIABLES (`--ecr-cell-*`), which the
 * `cellEditors.css` rules apply. There are two reasons, both measured on the stand:
 *
 *  1. The author's text colour was chosen for light Excel. Inline `color:
 *     rgb(26,26,26)` stayed the same in the dark theme too — on a `#242424` surface,
 *     i.e. the text was invisible (contrast ~1.1:1). Now the colour is computed
 *     TWICE — for the light and for the dark surface — and where the author's colour does not
 *     give `AA.text` contrast (4.5:1), it is replaced by the theme text colour.
 *  2. The author's fill was not visible at all: inline `backgroundColor` always
 *     beats a CSS class, and all five states signal exactly by background — so it
 *     was deliberately not carried over. Now it is applied by the rule
 *     `:not([data-cell-state])`: a cell without a state has the author's fill, and as soon as
 *     a state appears (unsaved, read-only, computed…) — the background again
 *     belongs to the state, and the indicator is not hidden under the author's colour.
 *
 * ⚠ On a fill the text is computed separately (`--ecr-cell-fill-fg`): the fill is the same
 * in both themes, and the theme text (light in dark) on a yellow fill would be the same
 * invisible text, only the other way round.
 *
 * ⚠ `verticalAlign` is not carried over: a RevoGrid cell is an ordinary `<div>`, and
 * `vertical-align` does nothing on it without `display: table-cell`/flex.
 */
export function cellAppearanceOf(style: CellStyleDto | null | undefined): CSSProperties | undefined {
  if (style === null || style === undefined) return undefined;

  const css: CSSProperties & Record<`--${string}`, string> = {};

  if (style.isBold) css.fontWeight = 'bold';
  if (style.isItalic) css.fontStyle = 'italic';

  const foreground = style.foregroundArgb === null ? null : hexOfArgb(style.foregroundArgb);
  const fill = style.backgroundArgb === null ? null : hexOfArgb(style.backgroundArgb);

  if (foreground !== null) {
    const onLight = readableOn(foreground, LightSurface);
    const onDark = readableOn(foreground, DarkSurface);

    // ⚠ A colour unreadable on the surface is not set at all: the CSS rule then
    // takes the theme text colour (`--ecr-grid-text`) rather than guessing a third.
    if (onLight !== null) css['--ecr-cell-fg-light'] = onLight;
    if (onDark !== null) css['--ecr-cell-fg-dark'] = onDark;
  }

  if (fill !== null) {
    css['--ecr-cell-fill'] = fill;
    css['--ecr-cell-fill-fg'] = (foreground === null ? null : readableOn(foreground, fill)) ?? bestTextOn(fill);
  }

  if (style.wrapText) {
    css.whiteSpace = 'normal';
    css.wordBreak = 'break-word';
  }

  const align = textAlignOf(style.horizontalAlign);
  if (align !== undefined) css.textAlign = align;

  return Object.keys(css).length === 0 ? undefined : css;
}

/**
 * An EXPLICIT text colour the person chose in the toolbar ("Text colour") — applies WITHOUT a contrast check.
 *
 * ⛔ P1 (Land, 29.10): "text colour is not applied". The cause — `cellAppearanceOf` discards a colour that does not give `AA.text`
 * (4.5:1) on the light/dark surface, and ON A FILLED cell replaces it with `bestTextOn(fill)`: on an orange fill
 * almost no palette colour passes 4.5:1, so any choice was silently cancelled (measured on the stand: the chosen
 * `#c00000` on `#ffc000` gave `rgb(0, 0, 0)`). This check rescues the TEMPLATE AUTHOR's COLOURS (chosen for light Excel);
 * it has no right to ignore the person's own choice — as in Excel, "Auto" (reset) remains the way to return the theme
 * colour. The conditional-format colour is still stronger (Audit decision 12.10) — then we change nothing.
 */
export function withExplicitTextColour(
  appearance: CSSProperties | undefined,
  hex: string | null | undefined,
  conditionalHex: string | null | undefined,
): CSSProperties | undefined {
  if (hex === null || hex === undefined || hex === '' || (conditionalHex !== null && conditionalHex !== undefined && conditionalHex !== '')) {
    return appearance;
  }

  return { ...(appearance ?? {}), '--ecr-cell-fg-light': hex, '--ecr-cell-fg-dark': hex, '--ecr-cell-fill-fg': hex } as CSSProperties;
}

/**
 * Classes by which `cellEditors.css` applies the `cellAppearanceOf` variables (`X-10`).
 *
 * @returns `null` — the author set neither colour nor fill.
 */
export function cellAppearanceClassOf(style: CellStyleDto | null | undefined): string | null {
  if (style === null || style === undefined) return null;

  const classes = [
    style.foregroundArgb === null ? null : 'ecr-cell-styled',
    style.backgroundArgb === null ? null : 'ecr-cell-filled',
  ].filter((part): part is string => part !== null);

  return classes.length === 0 ? null : classes.join(' ');
}

/**
 * The grid surface in light and dark theme — what the text of a cell
 * without a fill stands on. Values are from the theme (`themeSurface`), not its own: in dark it is
 * exactly `#242424`, measured on a live grid (`X-10`).
 */
const LightSurface = themeSurface.light.body;
export const DarkSurface = themeSurface.dark.body;

/** The colour, if it is readable on `surface` (`AA.text`); otherwise `null`. */
function readableOn(color: string, surface: string): string | null {
  return contrast(color, surface) >= AA.text ? color : null;
}

/**
 * The theme text — light (dark theme) or dark (light theme), — whichever gives more
 * contrast with the author's fill.
 */
function bestTextOn(fill: string): string {
  const dark = themeSurface.light.text;
  const light = themeSurface.light.body;

  return contrast(dark, fill) >= contrast(light, fill) ? dark : light;
}

/** `0` Left, `1` Center, `2` Right, `3` Justify — the same code as `StyleMapper.Horizontal`. */
function textAlignOf(horizontalAlign: number | null): CSSProperties['textAlign'] {
  switch (horizontalAlign) {
    case 1:
      return 'center';
    case 2:
      return 'right';
    case 3:
      return 'justify';
    case 0:
      return 'left';
    default:
      return undefined;
  }
}

/** ARGB (`StyleDef.ForegroundArgb`, .NET `int` sign) → `#rrggbb`; alpha is ignored. */
function hexOfArgb(argb: number): string {
  const rgb = argb & 0x00ffffff;

  return `#${rgb.toString(16).padStart(6, '0')}`;
}
