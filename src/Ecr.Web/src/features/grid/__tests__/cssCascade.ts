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
  /** Specificity of the source selector when it differs from the expanded one (`:is()` takes its most specific argument). */
  readonly spec?: Specificity;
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
      // RevoGrid 4.35 writes theme rules as `revo-grid:is([theme=compact], [theme=darkCompact]) ...`: a plain split on
      // commas would cut such a selector in pieces, and the package rules would silently drop out of the cascade.
      for (const selector of splitTopLevel(block[1] ?? '')) {
        const variants = expandIs(selector);
        const spec = variants.map(specificityOf).reduce(maxSpecificity);
        for (const variant of variants) rules.push({ selector: variant, decls, spec });
      }
    }
  }

  return rules;
}

/** Splits a selector list on commas that are not inside parentheses. */
function splitTopLevel(list: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < list.length; i += 1) {
    const char = list[i];
    if (char === '(') depth += 1;
    else if (char === ')') depth -= 1;
    else if (char === ',' && depth === 0) {
      parts.push(list.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(list.slice(start));
  return parts.map((part) => part.replace(/\s+/g, ' ').trim()).filter((part) => part.length > 0);
}

/**
 * Expands every `:is(a, b)` into one selector per argument. `:is()` matches when any argument matches, so the
 * expanded list matches exactly the same elements; its specificity is that of its most specific argument (`spec`).
 */
function expandIs(selector: string): string[] {
  const at = selector.indexOf(':is(');
  if (at < 0) return [selector];
  let depth = 0;
  let end = at + 3;
  for (; end < selector.length; end += 1) {
    if (selector[end] === '(') depth += 1;
    else if (selector[end] === ')') {
      depth -= 1;
      if (depth === 0) break;
    }
  }
  const head = selector.slice(0, at);
  const tail = selector.slice(end + 1);
  return splitTopLevel(selector.slice(at + 4, end)).flatMap((argument) => expandIs(`${head}${argument}${tail}`));
}

function maxSpecificity(a: Specificity, b: Specificity): Specificity {
  return a[0] > b[0] || (a[0] === b[0] && a[1] >= b[1]) ? a : b;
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

    const spec = rule.spec ?? specificityOf(rule.selector);

    // STRICTLY greater specificity; see `gridCascade`: on a tie
    // the one already found stays, i.e. the package.
    if (spec[0] > bestSpec[0] || (spec[0] === bestSpec[0] && spec[1] > bestSpec[1])) {
      best = value;
      bestSpec = spec;
    }
  }

  return best;
}

/**
 * Expands `var(--x)`. With one element, the values declared on it (the root); with an ancestor chain, the value of the
 * nearest element that declares the property, as custom properties inherit (RevoGrid 4.35 declares its theme
 * variables on `revo-grid` itself, not on the root).
 */
export function resolveVar(
  rules: readonly Rule[],
  scope: El | readonly El[],
  value: string,
  depth = 0,
): string | null {
  // The fallback may span lines and hold its own parentheses (`var(--x,\n rgba(0, 0, 0, 0.07)\n)` in 4.35).
  const text = value.replace(/\s+/g, ' ').trim();
  const use = /^var\(\s*(--[\w-]+)\s*(?:,\s*(.+?))?\s*\)$/.exec(text);
  if (use === null) return text;
  if (depth > 8) return null;

  const chain: readonly El[] = Array.isArray(scope) ? scope : [scope as El];
  for (let length = chain.length; length > 0; length -= 1) {
    const owner = chain.slice(0, length);
    const resolved = declared(rules, owner, use[1] ?? '');
    // A `var()` inside a custom property is computed on the element that declares it.
    if (resolved !== null) return resolveVar(rules, owner, resolved, depth + 1);
  }

  return use[2] === undefined ? null : resolveVar(rules, chain, use[2], depth + 1);
}
