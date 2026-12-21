import { readFileSync } from 'node:fs';
import path from 'node:path';

/**
 * A minimal CSS cascade resolver for checking grid cell contrast.
 *
 * ⛔ Why it is needed at all, even though contrast is already checked in
 * `shared/theme/__tests__/contrast.test.ts`. That test takes a pair "state background" +
 * `themeSurface.dark.text`, and that is an ASSUMPTION, not a fact. In reality the cell text
 * color is set not by our theme but by the package: `revo-grid[theme=compact]
 * revogr-data .rgCell { color: rgba(0, 0, 0, 0.87) }`. In the dark theme this gave
 * 1.35:1: the value entered by the operator was invisible, while the test stayed
 * green because it checked a color that is not on the screen.
 *
 * ⛔ Therefore this reads EXACTLY the CSS that ships (`node_modules`), not
 * a retelling of it. A retelling would diverge from the package on the first version
 * update, and the check would again prove its own assumption.
 *
 * ⚠ Why not `getComputedStyle` in jsdom: jsdom implements neither the cascade by
 * specificity for arbitrary selectors nor the layout axe needs for the
 * `color-contrast` rule (`test/a11y.ts` already records this). The resolver below is
 * deliberately narrow: exactly what occurs in these two stylesheets:
 * type, class, attribute, `:root`, descendant. A selector with a pseudo-class
 * (`:hover`, `::before`) is not applicable to the static cell state and
 * is discarded entirely, not matched "almost correctly".
 */

/** Element in the ancestor chain: type, attributes, classes. */
export interface El {
  readonly tag: string;
  readonly attrs?: Readonly<Record<string, string>>;
  readonly classes?: readonly string[];
  readonly isRoot?: boolean;
}

interface Rule {
  readonly selector: string;
  readonly decls: ReadonlyMap<string, string>;
}

/** Specificity without identifiers: [classes+attributes+pseudo-classes, types]. */
type Specificity = readonly [number, number];

const WebRoot = process.cwd();

/** RevoGrid package CSS: the same file that ends up in the application. */
export const PackageCss = readFileSync(
  path.resolve(
    WebRoot,
    'node_modules/@revolist/revogrid/dist/collection/components/revoGrid/revo-grid-style.css',
  ),
  'utf8',
);

/** Cell editor CSS: a separate file of the same package. */
export const PackageEditorCss = readFileSync(
  path.resolve(
    WebRoot,
    'node_modules/@revolist/revogrid/dist/collection/components/editors/revogr-edit-style.css',
  ),
  'utf8',
);

/**
 * Header CSS: another file of the same package.
 *
 * ⚠ It is needed in the cascade for the same reason as the two above: the look of
 * `.rgHeaderCell` is made up by BOTH package files (`revogr-header-style.css`
 * sets `display: flex` and `align-*`, `revo-grid-style.css` sets the `compact` theme),
 * and a check that our rule overrides them, without one of them, would prove
 * less than it claims.
 */
export const PackageHeaderCss = readFileSync(
  path.resolve(
    WebRoot,
    'node_modules/@revolist/revogrid/dist/collection/components/header/revogr-header-style.css',
  ),
  'utf8',
);

/** Our cell state CSS. */
export const AppCss = readFileSync(
  path.resolve(WebRoot, 'src/shared/theme/cell-states.css'),
  'utf8',
);

/** Parses a stylesheet into a flat list of rules. */
export function parseCss(css: string): Rule[] {
  const clean = css.replace(/\/\*[\s\S]*?\*\//g, '');
  const rules: Rule[] = [];

  for (const block of clean.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const decls = new Map<string, string>();

    for (const line of (block[2] ?? '').split(';')) {
      const at = line.indexOf(':');
      if (at < 0) continue;

      const prop = line.slice(0, at).trim().toLowerCase();
      if (prop.length === 0) continue;

      // ⚠ `background-color` and `background` are reduced to one key: they
      // compete for the same pixel, and separated they would give two
      // "winners" where there is exactly one winner.
      decls.set(prop === 'background' ? 'background-color' : prop, line.slice(at + 1).trim());
    }

    if (decls.size > 0) {
      for (const selector of (block[1] ?? '').split(',')) {
        if (selector.trim().length > 0) rules.push({ selector: selector.trim(), decls });
      }
    }
  }

  return rules;
}

/**
 * Cascade: PACKAGE rules go first deliberately.
 *
 * ⛔ With equal specificity the rule declared later wins, and the
 * order of Stencil style insertion into `<head>` relative to our bundle is not
 * guaranteed. So here on a tie the PACKAGE wins: a pessimistic
 * assumption; our override must win STRICTLY by specificity, not
 * rely on load order.
 */
export function gridCascade(): Rule[] {
  return [
    ...parseCss(PackageCss),
    ...parseCss(PackageEditorCss),
    ...parseCss(PackageHeaderCss),
    ...parseCss(AppCss),
  ];
}

/** Tokens of one selector compound. */
const CompoundToken = /([a-zA-Z][\w-]*)|(\.[\w-]+)|(\[[^\]]+\])|(::?[\w-]+)/g;

/** Whether one compound matches one element; `null` means the selector is unusable. */
function matchesCompound(compound: string, el: El): boolean | null {
  let ok = true;

  for (const token of compound.matchAll(CompoundToken)) {
    const [text] = token;

    if (text.startsWith('::')) return null;

    if (text.startsWith(':')) {
      // The only pseudo-class that describes a static state. The rest (`:hover`,
      // `:not`, `:focus`) are not applicable to a cell at rest, and a selector with
      // them is discarded entirely, not matched "somewhere nearby".
      if (text !== ':root') return null;
      if (el.isRoot !== true) ok = false;
      continue;
    }

    if (text.startsWith('.')) {
      if (!(el.classes ?? []).includes(text.slice(1))) ok = false;
      continue;
    }

    if (text.startsWith('[')) {
      const attr = /^\[\s*([\w-]+)\s*(?:([~^|$*]?=)\s*['"]?([^'"\]]*)['"]?\s*)?\]$/.exec(text);
      if (attr === null) return null;

      const name = attr[1] ?? '';
      const actual = el.attrs?.[name];

      if (actual === undefined) ok = false;
      else if (attr[2] === '=' && actual !== attr[3]) ok = false;
      else if (attr[2] === '^=' && !actual.startsWith(attr[3] ?? '')) ok = false;
      else if (attr[2] !== undefined && !['=', '^='].includes(attr[2])) return null;

      continue;
    }

    if (text !== el.tag) ok = false;
  }

  return ok;
}

/** Specificity of a compound. */
function specificityOf(selector: string): Specificity {
  let classes = 0;
  let types = 0;

  for (const token of selector.matchAll(CompoundToken)) {
    const [text] = token;
    if (text.startsWith('::')) types += 1;
    else if (text.startsWith(':') || text.startsWith('.') || text.startsWith('[')) classes += 1;
    else types += 1;
  }

  return [classes, types];
}

/**
 * Whether the selector matches the ancestor chain (the last element is the target).
 *
 * ⚠ `>` is reduced to descendant: in these two stylesheets there is no
 * case where the difference between a direct and indirect descendant would change the result for
 * a cell, and a full matcher here would be a separate library with its own flaws.
 */
function matches(selector: string, chain: readonly El[]): boolean {
  const compounds = selector.replace(/\s*>\s*/g, ' ').trim().split(/\s+/);

  let index = chain.length - 1;
  for (let i = compounds.length - 1; i >= 0; i -= 1) {
    const compound = compounds[i] ?? '';

    if (i === compounds.length - 1) {
      const hit = matchesCompound(compound, chain[index] as El);
      if (hit === null || !hit) return false;
      index -= 1;
      continue;
    }

    let found = false;
    while (index >= 0) {
      const hit = matchesCompound(compound, chain[index] as El);
      index -= 1;
      if (hit === null) return false;
      if (hit) {
        found = true;
        break;
      }
    }

    if (!found) return false;
  }

  return true;
}

/** Value of the property that wins the cascade; `null` means not declared anywhere. */
export function declared(
  rules: readonly Rule[],
  chain: readonly El[],
  property: string,
): string | null {
  let best: string | null = null;
  let bestSpec: Specificity = [-1, -1];

  for (const rule of rules) {
    const value = rule.decls.get(property);
    if (value === undefined) continue;
    if (!matches(rule.selector, chain)) continue;

    const spec = specificityOf(rule.selector);

    // STRICTLY greater specificity; see `gridCascade`: on a tie
    // the one already found stays, i.e. the package.
    if (spec[0] > bestSpec[0] || (spec[0] === bestSpec[0] && spec[1] > bestSpec[1])) {
      best = value;
      bestSpec = spec;
    }
  }

  return best;
}

/** Expands `var(--x)` using the values declared on the root element. */
export function resolveVar(
  rules: readonly Rule[],
  root: El,
  value: string,
  depth = 0,
): string | null {
  const use = /^var\(\s*(--[\w-]+)\s*(?:,\s*([^)]+))?\)$/.exec(value.trim());
  if (use === null) return value.trim();
  if (depth > 8) return null;

  const resolved = declared(rules, [root], use[1] ?? '');
  if (resolved === null) return use[2] === undefined ? null : resolveVar(rules, root, use[2], depth + 1);

  return resolveVar(rules, root, resolved, depth + 1);
}
