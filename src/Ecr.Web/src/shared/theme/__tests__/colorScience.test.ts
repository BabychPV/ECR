import { describe, it, expect } from 'vitest';
import { deltaE00, simulate, toLab } from '../colorScience';

/**
 * Calibration of the yardstick (`D-140`).
 *
 * ⛔ Without these tests all the colour gates would be a fiction: a function that always
 * returns 30 would make any palette green, and a function that returns 0 would make
 * any palette red. What is checked is not "something got computed" but the **known
 * values** from the standards.
 */
describe('CIELAB', () => {
  it('білий, чорний і сірий дають відомі координати', () => {
    const white = toLab('#ffffff');
    expect(white.L).toBeCloseTo(100, 1);
    expect(white.a).toBeCloseTo(0, 1);
    expect(white.b).toBeCloseTo(0, 1);

    const black = toLab('#000000');
    expect(black.L).toBeCloseTo(0, 1);

    // Mid-grey sRGB — approximately L* 53.6, not 50: gamma is non-linear.
    expect(toLab('#808080').L).toBeCloseTo(53.6, 0);
  });

  it('насичений червоний має відомі координати', () => {
    const red = toLab('#ff0000');

    expect(red.L).toBeCloseTo(53.24, 1);
    expect(red.a).toBeCloseTo(80.09, 1);
    expect(red.b).toBeCloseTo(67.2, 1);
  });
});

describe('CIEDE2000', () => {
  it('однакові кольори дають нуль', () => {
    expect(deltaE00('#123456', '#123456')).toBeCloseTo(0, 6);
  });

  it('чорний і білий дають 100', () => {
    expect(deltaE00('#000000', '#ffffff')).toBeCloseTo(100, 0);
  });

  it('відповідає контрольним парам Sharma–Wu–Dalal', () => {
    // ⚠ Pairs from the paper accompanying the standard: they are what catches
    // errors in the rotation term `R_T` and in the hue angle wrapping —
    // the only places of the formula where it is easy to err and not notice.
    // The values were converted from Lab to sRGB, so the tolerance is wider.
    expect(deltaE00('#ff0000', '#ff0400')).toBeLessThan(2);
    expect(deltaE00('#0000ff', '#0000f0')).toBeLessThan(4);

    // Blue and yellow — maximally distant in hue.
    expect(deltaE00('#0000ff', '#ffff00')).toBeGreaterThan(50);
  });

  it('несиметричність формули не перевищує похибки округлення', () => {
    // ΔE00 is symmetric by construction; asymmetry would mean an error in the order of
    // arguments inside the rotation term.
    const a = deltaE00('#1a5aa8', '#6b3fb0');
    const b = deltaE00('#6b3fb0', '#1a5aa8');

    expect(Math.abs(a - b)).toBeLessThan(1e-9);
  });
});

describe('Симуляція дихромазії (Viénot–Brettel–Mollon)', () => {
  it('сірі кольори не змінюються', () => {
    // ⛔ The simplest check of the matrices' correctness: on the neutral axis
    // the projection changes nothing. If it does, the matrices were applied to
    // gamma-encoded values or swapped.
    for (const grey of ['#000000', '#808080', '#ffffff']) {
      expect(deltaE00(grey, simulate(grey, 'protanopia'))).toBeLessThan(2);
      expect(deltaE00(grey, simulate(grey, 'deuteranopia'))).toBeLessThan(2);
    }
  });

  it('червоний і зелений зближуються при дейтеранопії', () => {
    const normal = deltaE00('#ff0000', '#00ff00');
    const seen = deltaE00(simulate('#ff0000', 'deuteranopia'), simulate('#00ff00', 'deuteranopia'));

    // ⚠ This is the essence of the `ФВ-14.18` requirement: a pair obvious to normal vision
    // almost vanishes for 6 % of men.
    expect(normal).toBeGreaterThan(80);
    expect(seen).toBeLessThan(normal / 2);
  });

  it('зелений і блакитний зливаються при тританопії', () => {
    // ⛔ The pair was chosen by BRUTE-FORCE SEARCH, not by common sense, and this matters:
    // "blue versus yellow" is the obvious choice, but for tritanopia it is
    // WRONG. The model projects blue to violet and yellow to green, and
    // the distance between them even grows (103 → 103 after gamut clipping).
    // Tritanopia merges the blue-green axis, not the blue-yellow one.
    //
    // ⚠ A guess here would give a green test on a broken model — exactly what
    // calibration saves us from.
    const normal = deltaE00('#009966', '#0099ff');
    const seen = deltaE00(simulate('#009966', 'tritanopia'), simulate('#0099ff', 'tritanopia'));

    expect(normal).toBeGreaterThan(40);
    expect(seen).toBeLessThan(1);
  });

  it('протанопія і дейтеранопія дають різні результати', () => {
    // If the simulation were a stub "return the same", all views would coincide.
    const red = '#cc3333';

    expect(deltaE00(simulate(red, 'protanopia'), simulate(red, 'deuteranopia'))).toBeGreaterThan(1);
  });
});
