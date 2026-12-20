import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';
import { deltaE00, simulate, toLab, type Dichromacy } from '@/shared/theme/colorScience';
import { contrast } from '@/shared/theme/contrast';
import { cellState, themeSurface } from '@/shared/theme/theme';

/**
 * `ФВ-14.18` is checked by MEASUREMENT (`D-140`).
 *
 * ⛔ "I looked — the states differ" is not proof: a person with normal
 * vision does not see what an operator with deuteranopia sees, and that is about
 * 6% of men. Directive #04 §6 computed the original palette and found three
 * defects, none of which is visible to the eye.
 *
 * ⚠ Four measurements are gated; two more go into the report and do not fail the build. The reason
 * is named in `ПП1-03`: the required value for simulations **does not exist for any
 * palette** — five states cannot in principle be separated by colour for a dichromat.
 * A gate on the impossible forces you either to fake the threshold or to throw the check out.
 */
const NAMES = Object.keys(cellState) as (keyof typeof cellState)[];
const KINDS: Dichromacy[] = ['protanopia', 'deuteranopia', 'tritanopia'];
const THEMES = ['light', 'dark'] as const;

/** All state pairs — the worst case is computed over them. */
function pairs(): [keyof typeof cellState, keyof typeof cellState][] {
  const out: [keyof typeof cellState, keyof typeof cellState][] = [];
  for (let i = 0; i < NAMES.length; i++) {
    for (let j = i + 1; j < NAMES.length; j++) out.push([NAMES[i]!, NAMES[j]!]);
  }

  return out;
}

describe('Гейт 1: другий носій унікальний', () => {
  it('ФВ-14.18: у кожного стану власна форма', () => {
    const shapes = NAMES.map((name) => cellState[name].shape);

    // ⛔ The most reliable part of the whole construction: deterministic, impossible
    // to get wrong, costs three lines. It, not colour, proves that the states
    // differ for EVERY user (`ПК1-03`).
    expect(new Set(shapes).size).toBe(NAMES.length);
  });

  it('форма в темі описує те, що справді малює CSS', () => {
    const css = readFileSync(
      path.resolve(process.cwd(), 'src/shared/theme/cell-states.css'),
      'utf8',
    );

    // ⚠ Without this check `shape` would be a string that commits
    // to nothing: five different words in the theme file and no difference on screen.
    for (const name of NAMES) {
      const slug = name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);
      const rule = css.slice(css.indexOf(`.ecr-cell--${slug}`));
      const body = rule.slice(0, rule.indexOf('}'));
      const marker = css.includes(`.ecr-cell--${slug}::`);

      const shape = cellState[name].shape;

      if (shape.includes('lock')) {
        // ✎ UAT 08.11: "read-only" — a lock in the corner (SVG mask in the state line colour), no hatching.
        const after = css.slice(css.indexOf(`.ecr-cell--${slug}::after`));
        const afterBody = after.slice(0, after.indexOf('}'));
        expect(afterBody, `${name}: обіцяно замок`).toContain('mask');
        expect(afterBody, `${name}: замок кольором лінії стану (контраст ≥ 3:1)`).toContain(
          `var(--ecr-cell-${slug}-line)`,
        );
        expect(body, `${name}: штрихування прибрано`).not.toContain('repeating-linear-gradient');
      }

      if (shape.includes('solid-bar')) expect(body).toContain('border-left: 3px solid');
      if (shape.includes('dashed-bar')) expect(body).toContain('border-left: 3px dashed');
      if (shape.includes('double-bar')) expect(body).toContain('border-left: 3px double');
      if (shape.includes('dotted-bar')) expect(body).toContain('border-left: 3px dotted');

      const promisesMarker = /corner|formula|warning|dot$|lock/.test(shape);
      if (promisesMarker) expect(marker, `${name}: обіцяно маркер`).toBe(true);
    }
  });

  it('UAT 08.11: штрихування немає в жодній сітці чи таблиці («про замок це стосується всіх таблиць»)', () => {
    const root = path.resolve(process.cwd(), 'src');
    const offenders: string[] = [];
    const walk = (dir: string): void => {
      for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name);
        if (entry.isDirectory()) {
          if (entry.name !== '__tests__' && entry.name !== 'node_modules') walk(full);
        } else if (/\.(css|tsx?)$/.test(entry.name) && !entry.name.endsWith('.d.ts')) {
          if (readFileSync(full, 'utf8').includes('repeating-linear-gradient')) offenders.push(path.relative(root, full));
        }
      }
    };
    walk(root);
    expect(offenders).toEqual([]);
    // The theme promises hatching to no state: "read-only" is a lock.
    expect(cellState.readOnly.shape).toBe('lock');
    expect(NAMES.filter((name) => `${cellState[name].shape} ${cellState[name].marker}`.includes('hatch'))).toEqual([]);
  });
});

describe('Гейт 2: рамки різняться в нормальному зорі', () => {
  it.each(THEMES)('ФВ-14.18: %s — ΔE00 між рамками ≥ 20', (theme) => {
    // ⚠ The threshold 20 is not made up: the measured minimum of the current palette is 22.8 in
    // light and 22.1 in dark, i.e. the requirement is achievable with margin.
    for (const [a, b] of pairs()) {
      const distance = deltaE00(cellState[a][theme].line, cellState[b][theme].line);

      expect(distance, `${a}/${b} у ${theme}`).toBeGreaterThanOrEqual(20);
    }
  });
});

describe('Гейт 3: рамка видима на обох фонах', () => {
  it.each(THEMES)('ФВ-14.17: %s — контраст рамки ≥ 3:1', (theme) => {
    // ⛔ The border adjoins TWO backgrounds: its own fill and the page background.
    // A check against only one would have let through the original `#f0b429`, which gave
    // 1.8:1 against white — i.e. the information carrier was almost invisible.
    for (const name of NAMES) {
      const token = cellState[name][theme];

      expect(contrast(token.line, token.bg), `${name} проти заливки`).toBeGreaterThanOrEqual(3);
      expect(
        contrast(token.line, themeSurface[theme].body),
        `${name} проти фону`,
      ).toBeGreaterThanOrEqual(3);
    }
  });
});

describe('Звіт без гейта: дихромазія і заливки', () => {
  it('ΔE00 між рамками у трьох симуляціях', () => {
    // ⚠ NOT a gate (`ПК1-03`): a value ≥ 20 under all three simulations does not exist
    // for any palette — the ceiling is about 14.7. The number is here so that a sharp
    // degradation between runs is visible.
    const report: string[] = [];
    let worst = Infinity;

    for (const theme of THEMES) {
      for (const [a, b] of pairs()) {
        for (const kind of KINDS) {
          const distance = deltaE00(
            simulate(cellState[a][theme].line, kind),
            simulate(cellState[b][theme].line, kind),
          );

          worst = Math.min(worst, distance);
          if (distance < 12) report.push(`${theme} ${a}/${b} ${kind}: ${distance.toFixed(1)}`);
        }
      }
    }

    // ⚠ A soft threshold: 10 is "the pair is still distinguishable", and the current palette
    // holds it (11.7 in light, 13.7 in dark). If it falls below — that is not
    // a catastrophe, but a reason to take a look.
    expect(worst, `найгірша пара: ${report.join('; ')}`).toBeGreaterThan(10);
  });

  it('ΔL* між заливками — довідково', () => {
    // ⛔ Fills can NOT carry the distinction, and this cannot be fixed: they
    // are deliberately pale, because a table of saturated cells is unfit for
    // eight-hour work. The check records a fact, not a requirement.
    let minimum = Infinity;

    for (const theme of THEMES) {
      for (const [a, b] of pairs()) {
        minimum = Math.min(
          minimum,
          Math.abs(toLab(cellState[a][theme].bg).L - toLab(cellState[b][theme].bg).L),
        );
      }
    }

    // That is why the gate stands on shape: in greyscale two fills can
    // be the same pixel.
    expect(minimum).toBeLessThan(5);
  });
});
