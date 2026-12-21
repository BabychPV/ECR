import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';
import { surfaces } from '../theme';

/**
 * `U-12`: the table header merged with the data rows.
 *
 * Measured on `/admin/security`: `<th>` - `rgb(246,247,250)`, the first `<td>` -
 * **the same** `rgb(246,247,250)` (this is `surfaces.light.ground`, i.e.
 * `--mantine-color-body`), and the header had no bottom border. The same in dark.
 *
 * ⛔ The class `.ecr-sticky-head` is SHARED: it is worn by fourteen tables
 * (the permissions matrix, the set `DataTable`, import, mapping, notification deliveries,
 * version diffs…). So the check stands on the rule itself, not on the security
 * screen: all of them were fixed at once, and all of them can be broken at once too.
 *
 * ⚠ jsdom does not apply external styles, so "measure the colour on screen" in
 * a component test is impossible - computed style would return emptiness and would be
 * green under any CSS. The file itself is read, as `motion.test.tsx` already does
 * for `prefers-reduced-motion`.
 */

const css = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/motion.css'),
  'utf8',
).replace(/\/\*[\s\S]*?\*\//g, '');

/** The body of a rule with the given selector. */
function ruleBody(selector: string): string {
  const start = css.indexOf(`${selector} {`);

  // ⚠ We throw, not `expect`: the rule is looked up while the suite is assembled, and
  // a silently empty body would make green checks that have nothing to look at.
  if (start < 0) throw new Error(`У motion.css немає правила ${selector}`);

  const open = css.indexOf('{', start);
  const close = css.indexOf('}', open);

  return css.slice(open + 1, close);
}

/** The value of a property in the rule body. */
function declaration(body: string, property: string): string {
  const match = new RegExp(`(?:^|;|\\n)\\s*${property}\\s*:([^;]+)`).exec(body);

  return (match?.[1] ?? '').trim();
}

describe('Шапка таблиці відрізняється від рядків даних (U-12)', () => {
  const head = ruleBody('.ecr-sticky-head thead th');
  const firstCell = ruleBody('.ecr-sticky-first tbody td:first-child');
  const corner = ruleBody('.ecr-sticky-first thead th:first-child');

  it('заливка шапки — НЕ та сама змінна, якою залито сторінку і прилиплу колонку', () => {
    const headBackground = declaration(head, 'background');

    // ⛔ This was exactly the defect: both rows read `--mantine-color-body`.
    expect(headBackground).not.toContain('--mantine-color-body');
    expect(declaration(firstCell, 'background')).toContain('--mantine-color-body');
    expect(headBackground).not.toBe(declaration(firstCell, 'background'));
  });

  it('кут перетину лишається шапкою, а не поверхнею рядків', () => {
    expect(declaration(corner, 'background')).toBe(declaration(head, 'background'));
  });

  it('у шапки є нижня межа — інакше смугастий рядок зіллється з нею на другому', () => {
    const border = declaration(head, 'border-bottom');

    // ⚠ One background is NOT enough: `striped` paints every other row with its own
    // Mantine value, and "the header is unlike the first row" does not yet mean
    // "the header is unlike any".
    expect(border).not.toBe('');
    expect(border).toContain('var(--ecr-');
    expect(border).toMatch(/[1-9]px/);
  });

  it('обидві теми лишаються різними — значення беруться з токенів, не з літералів', () => {
    // ⛔ A literal colour would make readable exactly one scheme.
    expect(declaration(head, 'background')).toMatch(/^var\(--ecr-[a-z-]+\)$/);

    // The header token (`sunken`) and the page token (`ground`) are really different -
    // in both light and dark.
    expect(surfaces.light.sunken).not.toBe(surfaces.light.ground);
    expect(surfaces.dark.sunken).not.toBe(surfaces.dark.ground);
  });
});
