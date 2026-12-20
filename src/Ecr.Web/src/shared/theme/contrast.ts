/**
 * Contrast per WCAG 2.1 (`ФВ-14.17`).
 *
 * ⚠ Computation, not the eye. The eye cannot tell 2.9:1 from 3.1:1, and the difference between them
 * is the difference between "the border is visible on a bad monitor" and "there is no border". The original
 * yellow border of a "dirty" cell gave **1.8:1** against white, and no review of
 * the screen would have shown that.
 */

/** A colour as four components: `r`/`g`/`b` in 0…255, `a` in 0…1. */
interface Rgba {
  readonly r: number;
  readonly g: number;
  readonly b: number;
  readonly a: number;
}

/**
 * Parses `#rgb`, `#rrggbb`, `rgb(...)` or `rgba(...)`.
 *
 * ⚠ `rgba()` is not a whim here. Originally only hex was parsed — and that is exactly why
 * the grid contrast check was impossible: RevoGrid sets the cell text colour
 * as `rgba(0, 0, 0, 0.87)` (`revo-grid-style.css`,
 * `revo-grid[theme=compact] revogr-data .rgCell`). A token that cannot be
 * parsed cannot be checked either — and in the dark theme the text entered by
 * the operator gave 1.35:1, i.e. it was unreadable, and no test saw it.
 */
export function parseColor(value: string): Rgba {
  const text = value.trim();

  const fn = /^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,/]+([\d.]+%?))?\s*\)$/i.exec(text);
  if (fn !== null) {
    const alpha = fn[4] ?? '1';

    return {
      r: Number(fn[1]),
      g: Number(fn[2]),
      b: Number(fn[3]),
      a: alpha.endsWith('%') ? Number(alpha.slice(0, -1)) / 100 : Number(alpha),
    };
  }

  const clean = text.replace('#', '');
  if (!/^[0-9a-f]{3,8}$/i.test(clean)) throw new Error(`не колір: ${value}`);

  const full =
    clean.length === 3 || clean.length === 4
      ? clean
          .split('')
          .map((c) => c + c)
          .join('')
      : clean;

  const byte = (i: number): number => parseInt(full.slice(i, i + 2), 16);

  return { r: byte(0), g: byte(2), b: byte(4), a: full.length === 8 ? byte(6) / 255 : 1 };
}

/**
 * Composites a semi-transparent colour over an opaque background and returns `#rrggbb`.
 *
 * ⛔ Without this step the contrast of semi-transparent text would be computed as if
 * there were no alpha: `rgba(0,0,0,0.87)` would give 21:1 against `#242424` instead of
 * the real 1.35:1 — i.e. the check would show exactly the opposite of what
 * the operator sees.
 */
export function flatten(color: string, background: string): string {
  const fg = parseColor(color);
  if (fg.a >= 1) return hexOf(fg);

  const bg = parseColor(background);
  const mix = (f: number, b: number): number => Math.round(f * fg.a + b * (1 - fg.a));

  return hexOf({ r: mix(fg.r, bg.r), g: mix(fg.g, bg.g), b: mix(fg.b, bg.b), a: 1 });
}

/** `#rrggbb` from three components. */
function hexOf(color: Rgba): string {
  const part = (v: number): string => Math.round(v).toString(16).padStart(2, '0');

  return `#${part(color.r)}${part(color.g)}${part(color.b)}`;
}

/** Three components 0…1 — the input for gamma correction. */
function channels(value: string): [number, number, number] {
  const { r, g, b } = parseColor(value);

  return [r / 255, g / 255, b / 255];
}

/**
 * Relative luminance.
 *
 * ⚠ Gamma correction is mandatory: the arithmetic mean of the components would give
 * saturated blue the same luminance as 50 % grey, and all
 * contrast checks would become a fiction.
 */
export function luminance(hex: string): number {
  const [r, g, b] = channels(hex).map((c) =>
    c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4,
  ) as [number, number, number];

  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

/**
 * Contrast ratio of two colours: from 1 (identical) to 21 (black/white).
 *
 * ⛔ A semi-transparent colour is rejected, not silently accepted. WCAG computes the
 * contrast of what is visible on screen, i.e. of the already composited colour; a silently
 * discarded alpha would give 21:1 for `rgba(0,0,0,0.87)` instead of 1.35:1. The caller
 * must first go through `flatten()` and thereby NAME the background over
 * which the colour lies.
 */
export function contrast(a: string, b: string): number {
  for (const value of [a, b]) {
    if (parseColor(value).a < 1) {
      throw new Error(`контраст напівпрозорого кольору не визначений: ${value} — спершу flatten()`);
    }
  }

  const first = luminance(a);
  const second = luminance(b);

  const lighter = Math.max(first, second);
  const darker = Math.min(first, second);

  return (lighter + 0.05) / (darker + 0.05);
}

/** AA thresholds: text and controls (`ФВ-14.17`). */
export const AA = { text: 4.5, nonText: 3 } as const;
