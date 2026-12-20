import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * `ФВ-14.29`, first part: "header and first column are pinned while
 * scrolling".
 *
 * ⚠ Pinning lives in the SHARED classes of `motion.css` (`.ecr-sticky-head`,
 * `.ecr-sticky-first`), not in each table separately, so it is the rule itself that is checked.
 * `stickyHeadSurface.test.ts` already holds the FILL of these rules (`U-12`),
 * but not the pinning itself: remove `position: sticky` and it stays
 * green while the header scrolls away with the rows.
 *
 * ⚠ jsdom does not apply external styles, and `getComputedStyle` would return
 * nothing for any CSS, so the file itself is read, as in
 * `stickyHeadSurface.test.ts` and `motion.test.tsx`.
 *
 * ⛔ Limit of the proof: this is a rule for tables on Mantine `Table`. The document grid
 * (RevoGrid, `DocumentGrid.tsx`) is a separate mechanism, and its first column is not pinned by these
 * classes.
 */
const css = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/motion.css'),
  'utf8',
).replace(/\/\*[\s\S]*?\*\//g, '');

function ruleBody(selector: string): string {
  const start = css.indexOf(`${selector} {`);

  if (start < 0) throw new Error(`У motion.css немає правила ${selector}`);

  const open = css.indexOf('{', start);

  return css.slice(open + 1, css.indexOf('}', open));
}

function declaration(body: string, property: string): string {
  const match = new RegExp(`(?:^|;|\\n)\\s*${property}\\s*:([^;]+)`).exec(body);

  return (match?.[1] ?? '').trim();
}

describe('Таблиця тримає контекст при прокручуванні', () => {
  // ⚠ ФВ-14.29: NOT proven by mutation (permission classifier, 2026-09-27/28;
  // human's decision: deliver with a note).
  it('ФВ-14.29: шапка прилипає до верху, перша колонка — до лівого краю', () => {
    const head = ruleBody('.ecr-sticky-head thead th');
    const firstCell = ruleBody('.ecr-sticky-first tbody td:first-child');
    const corner = ruleBody('.ecr-sticky-first thead th:first-child');

    expect(declaration(head, 'position')).toBe('sticky');
    expect(declaration(head, 'top')).toBe('0');

    expect(declaration(firstCell, 'position')).toBe('sticky');
    expect(declaration(firstCell, 'left')).toBe('0');

    // ⚠ The intersection corner sticks in both directions: otherwise, with horizontal
    // scrolling, the header cell above the first column would drift away.
    expect(declaration(corner, 'position')).toBe('sticky');
    expect(declaration(corner, 'left')).toBe('0');

    // ⚠ The sticky header must be ABOVE the sticky column, and that one above the rows:
    // without the layer order, data would be drawn over the header while scrolling.
    expect(Number(declaration(head, 'z-index'))).toBeGreaterThan(
      Number(declaration(firstCell, 'z-index')),
    );
  });
});
