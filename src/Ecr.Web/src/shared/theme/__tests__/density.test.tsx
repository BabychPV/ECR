import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { render, cleanup } from '@testing-library/react';
import { MantineProvider, Table } from '@mantine/core';
import {
  applyDensity,
  measuredRowHeight,
  rowHeight,
  RowHeightVar,
  type Density,
} from '../preferences';

/**
 * `UI-03`: density that someone READS.
 *
 * ⛔ Why this file exists. `UI-01` declared `--ecr-row-height`,
 * `--ecr-ctl-height` and `--ecr-rail-item` — and that was all:
 * the variables had no consumers, the switch in the profile menu wrote to
 * `localStorage` and set an attribute, but nothing changed on screen. A test that
 * checked "the class was set" or "the variable is declared" would be green even then —
 * that is why below the VALUE computed by the cascade is measured.
 *
 * ### What jsdom can and cannot do — verbatim, because reading depends on it
 *
 * Measured on this machine (`vitest@5`, jsdom):
 *
 *   getComputedStyle(root).getPropertyValue('--ecr-row-height')
 *     → "28px" | "36px"      ← THE CASCADE WORKS: the selector `:root[data-…]` matches
 *   getComputedStyle(td).height
 *     → "var(--ecr-row-height)"  ← THERE IS NO var() SUBSTITUTION
 *
 * ⚠ Therefore the cell height is checked in two steps: (1) the rule really
 * reached the REAL Mantine `<td>` — this is decided by jsdom's selector engine, not
 * by our retelling; (2) the variable this height is taken from gives different numbers on
 * the two densities. What stays manual is exactly the substitution — the one thing the
 * environment does not do. Saying "getComputedStyle(td).height === '36px'" here is
 * impossible in principle, and keeping silent about it would leave behind a guard
 * that is read as stronger than it is.
 *
 * ### The second trap this file closes on purpose
 *
 * ⛔ "There is no variable" must not read as "the height is right". An empty string from
 * `getPropertyValue` and `parseFloat` of it (`NaN`) are compared with each other
 * without any complaint — exactly how `expectFocusRing` was silent ("difference
 * 0.00 %"). So any number here goes through {@link rowHeightVarPx},
 * which FIRST demands the format `\d+px`, and there is a separate test for that.
 */

const TokensCss = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/tokens.css'),
  'utf8',
);

/** Puts `tokens.css` into the document — the way `main.tsx` does. */
function loadTokens(): void {
  const style = document.createElement('style');
  style.dataset['ecrTestTokens'] = 'true';
  style.textContent = TokensCss;
  document.head.append(style);
}

/**
 * The variable's value as the cascade computed it.
 *
 * ⛔ The format check is not cosmetics but the very point (see the header): without it
 * a missing variable would give `NaN`, and `NaN === NaN` in `toBe` fails too, whereas
 * `toBe('')` against `''` does not. An explicit assertion about the format names the cause
 * in words instead of relying on chance.
 */
function rowHeightVarPx(): number {
  const raw = getComputedStyle(document.documentElement).getPropertyValue(RowHeightVar).trim();

  expect(
    raw,
    `${RowHeightVar} не оголошена в каскаді: «змінної немає» тихо прочиталося б як «висота правильна».`,
  ).toMatch(/^\d+(?:\.\d+)?px$/);

  return Number.parseFloat(raw);
}

/** The value of an arbitrary density variable — by the same strict rule. */
function densityVarPx(name: string): number {
  const raw = getComputedStyle(document.documentElement).getPropertyValue(name).trim();

  expect(raw, `${name} не оголошена в каскаді.`).toMatch(/^\d+(?:\.\d+)?px$/);

  return Number.parseFloat(raw);
}

function showTable(): HTMLTableCellElement {
  render(
    <MantineProvider>
      <Table>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Показник</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          <Table.Tr>
            <Table.Td>12,4</Table.Td>
          </Table.Tr>
        </Table.Tbody>
      </Table>
    </MantineProvider>,
  );

  const cell = document.querySelector('tbody td');

  expect(cell, 'таблиця Mantine не намалювала жодної комірки').not.toBeNull();

  return cell as HTMLTableCellElement;
}

afterEach(() => {
  cleanup();

  for (const style of document.querySelectorAll('style[data-ecr-test-tokens]')) style.remove();
  delete document.documentElement.dataset['ecrDensity'];
});

describe('UI-03: висоту рядка таблиці задає щільність', () => {
  it('перемикання змінює ОБЧИСЛЕНУ висоту рядка таблиці', () => {
    loadTokens();

    const cell = showTable();

    // (1) The rule reached the real Mantine `<td>`. This is an assertion about the
    // SELECTOR: rename the static class and this becomes `''`.
    expect(
      getComputedStyle(cell).height,
      'висота комірки таблиці не береться з --ecr-row-height: правило не застосувалося до <td> Mantine',
    ).toBe(`var(${RowHeightVar})`);

    // (2) …and the variable itself gives DIFFERENT numbers on the two densities.
    applyDensity('compact');
    const compact = rowHeightVarPx();

    applyDensity('comfortable');
    const comfortable = rowHeightVarPx();

    expect(compact).toBe(28);
    expect(comfortable).toBe(36);

    // ⚠ As a separate assertion, not "28 ≠ 36": the numbers will change some day together with
    // the mockup, but "more spacious means taller" will never change.
    expect(comfortable).toBeGreaterThan(compact);
  });

  it('усі три змінні макета перемикаються разом — 28/28/32 → 36/36/40', () => {
    loadTokens();

    applyDensity('compact');
    expect([
      densityVarPx(RowHeightVar),
      densityVarPx('--ecr-ctl-height'),
      densityVarPx('--ecr-rail-item'),
    ]).toEqual([28, 28, 32]);

    applyDensity('comfortable');

    // ⛔ The numbers of the mockup (`docs/design/hybrid/index.html:22`), not of directive no. 15
    // §1 ("36 / 32 / 36"). The discrepancy between them is not ours: the directive
    // refers to this mockup as the reference. `UI-01` took the mockup, `UI-03` is
    // aligned with it; the discrepancy is named in the PR description.
    expect([
      densityVarPx(RowHeightVar),
      densityVarPx('--ecr-ctl-height'),
      densityVarPx('--ecr-rail-item'),
    ]).toEqual([36, 36, 40]);
  });

  it('редактор комірки сітки бере висоту з --ecr-ctl-height', () => {
    loadTokens();

    // ⚠ The RevoGrid editor markup, assembled by hand: the web component itself is not defined
    // in jsdom, and what is checked here is the SELECTOR, i.e. whether the
    // rule reaches the input field inside the grid.
    const grid = document.createElement('revo-grid');
    grid.setAttribute('theme', 'compact');

    const editor = document.createElement('revogr-edit');
    const input = document.createElement('input');

    editor.append(input);
    grid.append(editor);
    document.body.append(grid);

    expect(getComputedStyle(input).height).toBe('var(--ecr-ctl-height)');

    applyDensity('compact');
    expect(densityVarPx('--ecr-ctl-height')).toBe(28);

    applyDensity('comfortable');
    expect(densityVarPx('--ecr-ctl-height')).toBe(36);

    grid.remove();
  });
});

describe('UI-03: вимірювання не зеленіє на порожнечі', () => {
  it('без tokens.css змінної НЕМАЄ, і вимірювання каже саме це, а не число', () => {
    // ⛔ The other side of the proof. `applyDensity()` no longer writes `--ecr-row-height`
    // inline: the single source is the stylesheet. Remove it (or the declaration in
    // it) — and the reading must return `null`, not a "reasonable default" that
    // would coincide by chance with the correct answer.
    applyDensity('comfortable');

    expect(measuredRowHeight()).toBeNull();
  });

  it('сторож самого виміру: без змінної твердження ПАДАЄ', () => {
    // ⛔ This is a check of the check. Without it "there is no variable" and "the height is right"
    // would remain indistinguishable for the tests above — exactly the trap that already
    // fired in `expectFocusRing` and in the token resolver.
    expect(() => rowHeightVarPx()).toThrow();
  });
});

describe('UI-03: два написання одного числа не розходяться', () => {
  it.each<Density>(['compact', 'comfortable'])(
    '%s: tokens.css і запасне число theme.ts дають те саме',
    (value) => {
      loadTokens();
      applyDensity(value);

      // ⛔ `theme.other.rowHeight*` stays a FALLBACK value for
      // an environment without this stylesheet (a unit test without `main.tsx`).
      // A fallback value that diverged from the primary one is worse than its absence:
      // the grid would silently live in a different density than the rest of the screen.
      expect(rowHeightVarPx()).toBe(rowHeight(value));
    },
  );
});
