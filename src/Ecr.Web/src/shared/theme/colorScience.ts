/**
 * Colour measurement: CIEDE2000 and dichromacy simulations.
 *
 * ⛔ Needed because `FR-14.18` cannot be checked by eye. A person with
 * normal vision **does not see what an operator with deuteranopia sees** — and
 * that is about 6 % of men. Directive No. 04 §6 showed this with a number: the `calculated` and `rounded`
 * borders in the original palette differed by ΔE00 = 24.1 for
 * normal vision and by **5.9** for deuteranopia, i.e. were almost identical
 * for every sixteenth user.
 *
 * ⚠ Both algorithms are standard and verified by a test on known
 * values: without such calibration they would show their own error, and all the
 * gates above them would be green on any palette.
 */

/** Colour in linear RGB, 0…1. */
type Linear = readonly [number, number, number];

/** Colour in CIELAB. */
export interface Lab {
  L: number;
  a: number;
  b: number;
}

/** Kind of dichromacy. */
export type Dichromacy = 'protanopia' | 'deuteranopia' | 'tritanopia';

/** Parses `#rrggbb` into components 0…1. */
function channels(hex: string): [number, number, number] {
  const clean = hex.replace('#', '');
  const full =
    clean.length === 3
      ? clean
          .split('')
          .map((c) => c + c)
          .join('')
      : clean;

  return [0, 2, 4].map((i) => parseInt(full.slice(i, i + 2), 16) / 255) as [
    number,
    number,
    number,
  ];
}

/** Removes the sRGB gamma. */
function linearize(value: number): number {
  return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
}

/** Applies the sRGB gamma back. */
function encode(value: number): number {
  const clamped = Math.min(1, Math.max(0, value));

  return clamped <= 0.0031308 ? clamped * 12.92 : 1.055 * clamped ** (1 / 2.4) - 0.055;
}

function toLinear(hex: string): Linear {
  const [r, g, b] = channels(hex);

  return [linearize(r), linearize(g), linearize(b)];
}

function toHex(linear: Linear): string {
  return (
    '#' +
    linear
      .map((c) => Math.round(encode(c) * 255).toString(16).padStart(2, '0'))
      .join('')
  );
}

/**
 * Dichromacy simulation per Viénot–Brettel–Mollon (1999).
 *
 * ⚠ Works on LINEAR RGB. Applying the matrices to gamma-encoded values is a typical
 * mistake, and it gives plausible but wrong colours: the check
 * stays green where the user sees two identical states.
 *
 * ⚠ This is a model, not the truth: dichromacy can be partial, and monitors differ.
 * The number from it is not "exactly how much a person sees", but a comparable metric by
 * which one palette can be put next to another.
 */
export function simulate(hex: string, kind: Dichromacy): string {
  const [r, g, b] = toLinear(hex);

  // Hunt–Pointer–Estévez matrices in VBM normalisation.
  const l = 17.8824 * r + 43.5161 * g + 4.11935 * b;
  const m = 3.45565 * r + 27.1554 * g + 3.86714 * b;
  const s = 0.0299566 * r + 0.184309 * g + 1.46709 * b;

  // Projection onto the plane available to a dichromat: the lost channel is recovered from
  // the other two.
  let [ls, ms, ss] = [l, m, s];
  if (kind === 'protanopia') ls = 2.02344 * m - 2.52581 * s;
  if (kind === 'deuteranopia') ms = 0.494207 * l + 1.24827 * s;
  if (kind === 'tritanopia') ss = -0.395913 * l + 0.801109 * m;

  return toHex([
    0.080944478 * ls - 0.130504409 * ms + 0.116721066 * ss,
    -0.0102485335 * ls + 0.0540193266 * ms - 0.113614708 * ss,
    -0.000365296938 * ls - 0.00412161469 * ms + 0.693511405 * ss,
  ]);
}

/** Converts to CIELAB for the D65 white point. */
export function toLab(hex: string): Lab {
  const [r, g, b] = toLinear(hex);

  // sRGB → XYZ (D65).
  const x = 0.4124564 * r + 0.3575761 * g + 0.1804375 * b;
  const y = 0.2126729 * r + 0.7151522 * g + 0.072175 * b;
  const z = 0.0193339 * r + 0.119192 * g + 0.9503041 * b;

  const white = { x: 0.95047, y: 1.0, z: 1.08883 };
  const f = (t: number): number => (t > 216 / 24389 ? Math.cbrt(t) : (841 / 108) * t + 4 / 29);

  const fx = f(x / white.x);
  const fy = f(y / white.y);
  const fz = f(z / white.z);

  return { L: 116 * fy - 16, a: 500 * (fx - fy), b: 200 * (fy - fz) };
}

/**
 * CIEDE2000 — a perception-aligned distance between colours.
 *
 * ⚠ Not the Euclidean distance in Lab: it overestimates the difference in saturated yellows and
 * underestimates it in blues. That is why ΔE00 is used for thresholds, not ΔE76.
 */
export function deltaE00(first: string, second: string): number {
  const one = toLab(first);
  const two = toLab(second);

  const kL = 1;
  const kC = 1;
  const kH = 1;

  const c1 = Math.hypot(one.a, one.b);
  const c2 = Math.hypot(two.a, two.b);
  const meanC = (c1 + c2) / 2;

  const g = 0.5 * (1 - Math.sqrt(meanC ** 7 / (meanC ** 7 + 25 ** 7)));

  const a1 = (1 + g) * one.a;
  const a2 = (1 + g) * two.a;

  const cp1 = Math.hypot(a1, one.b);
  const cp2 = Math.hypot(a2, two.b);

  const hp1 = angle(one.b, a1);
  const hp2 = angle(two.b, a2);

  const dL = two.L - one.L;
  const dC = cp2 - cp1;

  let dhp = 0;
  if (cp1 * cp2 !== 0) {
    dhp = hp2 - hp1;
    if (dhp > 180) dhp -= 360;
    if (dhp < -180) dhp += 360;
  }

  const dH = 2 * Math.sqrt(cp1 * cp2) * Math.sin(rad(dhp) / 2);

  const meanL = (one.L + two.L) / 2;
  const meanCp = (cp1 + cp2) / 2;

  let meanHp = hp1 + hp2;
  if (cp1 * cp2 !== 0) {
    if (Math.abs(hp1 - hp2) > 180) meanHp += hp1 + hp2 < 360 ? 360 : -360;
    meanHp /= 2;
  }

  const t =
    1 -
    0.17 * Math.cos(rad(meanHp - 30)) +
    0.24 * Math.cos(rad(2 * meanHp)) +
    0.32 * Math.cos(rad(3 * meanHp + 6)) -
    0.2 * Math.cos(rad(4 * meanHp - 63));

  const sL = 1 + (0.015 * (meanL - 50) ** 2) / Math.sqrt(20 + (meanL - 50) ** 2);
  const sC = 1 + 0.045 * meanCp;
  const sH = 1 + 0.015 * meanCp * t;

  const rt =
    -2 *
    Math.sqrt(meanCp ** 7 / (meanCp ** 7 + 25 ** 7)) *
    Math.sin(rad(60 * Math.exp(-(((meanHp - 275) / 25) ** 2))));

  return Math.sqrt(
    (dL / (kL * sL)) ** 2 +
      (dC / (kC * sC)) ** 2 +
      (dH / (kH * sH)) ** 2 +
      rt * (dC / (kC * sC)) * (dH / (kH * sH)),
  );
}

/** Angle in degrees 0…360. */
function angle(b: number, a: number): number {
  if (a === 0 && b === 0) return 0;

  const degrees = (Math.atan2(b, a) * 180) / Math.PI;

  return degrees >= 0 ? degrees : degrees + 360;
}

function rad(degrees: number): number {
  return (degrees * Math.PI) / 180;
}
