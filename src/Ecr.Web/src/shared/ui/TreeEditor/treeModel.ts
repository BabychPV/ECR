/**
 * Model of the general tree editor (NAE plan N1/N2, mockup "NAE structure").
 *
 * ⚠ Pure functions without React and without network: the component (`TreeEditor`) only draws what is computed here, and the rules
 * (visible rows, search, where a node can be moved, which levels are allowed for a child) are verified without DOM.
 *
 * ⛔ The node type does NOT depend on the server DTO: the connection to the contract is a thin adapter
 * (`features/registries/tree`), so the editor can be used for any hierarchical reference.
 */

export type TreeNodeId = number | string;

/** Tree node in a flat list; the tree is assembled by `parentId`. */
export interface TreeNode {
  readonly id: TreeNodeId;
  /** `null` - root. A parent that is not in the list (filtered out) is considered absent: the node becomes a root. */
  readonly parentId: TreeNodeId | null;
  /** Name in the reader's language. */
  readonly label: string;
  /** Node code (monospaced next to the name). */
  readonly code?: string | undefined;
  /** Level code; `null`/absent - no level yet (then level rules are not checked). */
  readonly levelCode?: string | null | undefined;
  /** Position among siblings. */
  readonly ordinal: number;
  /** Node retired (softly): shown muted and with a text label. */
  readonly retired?: boolean | undefined;
  /** How many direct live children exist in the source (may be more than in the list when searching). */
  readonly childCount?: number | undefined;
  /** The node itself matches the search (ancestors of matches stay unmarked). */
  readonly isMatch?: boolean | undefined;
}

/** Hierarchy level. */
export interface TreeLevel {
  readonly code: string;
  /** 1 - topmost. */
  readonly ordinal: number;
  readonly name: string;
  /** The node may skip this level. */
  readonly isOptional: boolean;
  /** A node of this level may stand directly under a node of the same level (NAE: site within site). */
  readonly allowsSelfNesting?: boolean | undefined;
}

/** Row of the visible (expanded) tree. */
export interface TreeRow {
  readonly node: TreeNode;
  /** 1-based depth (aria-level). */
  readonly level: number;
  /** 1-based position among siblings (aria-posinset). */
  readonly posInSet: number;
  readonly setSize: number;
  readonly hasChildren: boolean;
  readonly expanded: boolean;
}

export interface TreeIndex {
  readonly byId: ReadonlyMap<TreeNodeId, TreeNode>;
  /** Children by parent (`null` - roots), in `ordinal` order, then in insertion order. */
  readonly children: ReadonlyMap<TreeNodeId | null, readonly TreeNode[]>;
}

/** Builds the index; O(n log n) due to sorting siblings. */
export function buildTreeIndex(nodes: readonly TreeNode[]): TreeIndex {
  const byId = new Map<TreeNodeId, TreeNode>();
  for (const node of nodes) byId.set(node.id, node);

  const children = new Map<TreeNodeId | null, TreeNode[]>();
  for (const node of nodes) {
    // ⚠ Parent outside the list (or node being its own parent) - root: search returns ancestors, but the safeguard is cheap.
    const parent = node.parentId !== null && node.parentId !== node.id && byId.has(node.parentId) ? node.parentId : null;
    const siblings = children.get(parent);
    if (siblings === undefined) children.set(parent, [node]);
    else siblings.push(node);
  }

  // Array.prototype.sort is stable: equal `ordinal` values stay in source order (the server already gives (parent, ordinal, code)).
  for (const siblings of children.values()) siblings.sort((a, b) => a.ordinal - b.ordinal);

  return { byId, children };
}

/** Tree roots. */
export function rootsOf(index: TreeIndex): readonly TreeNode[] {
  return index.children.get(null) ?? [];
}

/** Rows of the visible tree in depth-first order. `expandAll` - search: everything expanded. */
export function visibleRows(index: TreeIndex, expanded: ReadonlySet<TreeNodeId>, expandAll: boolean): TreeRow[] {
  const rows: TreeRow[] = [];
  // Iterative traversal: the tree may be deep, and recursion is not needed.
  const stack: { siblings: readonly TreeNode[]; at: number; level: number }[] = [
    { siblings: rootsOf(index), at: 0, level: 1 },
  ];

  while (stack.length > 0) {
    const frame = stack[stack.length - 1];
    if (frame === undefined) break;
    const node = frame.siblings[frame.at];
    if (node === undefined) {
      stack.pop();
      continue;
    }
    frame.at += 1;

    const kids = index.children.get(node.id) ?? [];
    const hasChildren = kids.length > 0;
    const open = hasChildren && (expandAll || expanded.has(node.id));
    rows.push({
      node,
      level: frame.level,
      posInSet: frame.at,
      setSize: frame.siblings.length,
      hasChildren,
      expanded: open,
    });
    if (open) stack.push({ siblings: kids, at: 0, level: frame.level + 1 });
  }

  return rows;
}

/** Ancestors of the node from root to parent (without the node itself). */
export function ancestorsOf(index: TreeIndex, id: TreeNodeId): TreeNode[] {
  const chain: TreeNode[] = [];
  const seen = new Set<TreeNodeId>([id]);
  let current = index.byId.get(id);
  while (current !== undefined && current.parentId !== null && !seen.has(current.parentId)) {
    const parent = index.byId.get(current.parentId);
    if (parent === undefined) break;
    seen.add(parent.id);
    chain.unshift(parent);
    current = parent;
  }

  return chain;
}

/** All descendants of the node (without it). */
export function descendantIds(index: TreeIndex, id: TreeNodeId): Set<TreeNodeId> {
  const out = new Set<TreeNodeId>();
  const stack: TreeNodeId[] = [id];
  while (stack.length > 0) {
    const next = stack.pop();
    if (next === undefined) break;
    for (const kid of index.children.get(next) ?? []) {
      if (!out.has(kid.id)) {
        out.add(kid.id);
        stack.push(kid.id);
      }
    }
  }

  return out;
}

const PathSeparator = ' › ';

/** Path "Region › Zone › Site" including the node itself. */
export function pathLabel(index: TreeIndex, id: TreeNodeId): string {
  const node = index.byId.get(id);
  if (node === undefined) return '';

  return [...ancestorsOf(index, id), node].map((item) => item.label).join(PathSeparator);
}

/** Splitting text by match (case-insensitive) for highlighting. */
export function splitMatch(text: string, query: string): readonly { readonly text: string; readonly match: boolean }[] {
  const needle = query.trim().toLocaleLowerCase();
  if (needle === '' || text === '') return [{ text, match: false }];

  const haystack = text.toLocaleLowerCase();
  // ⚠ toLocaleLowerCase may change length (e.g. 'İ'): then positions do not match - highlighting is skipped, text stays whole.
  if (haystack.length !== text.length) return [{ text, match: false }];

  const parts: { text: string; match: boolean }[] = [];
  let from = 0;
  for (;;) {
    const at = haystack.indexOf(needle, from);
    if (at < 0) break;
    if (at > from) parts.push({ text: text.slice(from, at), match: false });
    parts.push({ text: text.slice(at, at + needle.length), match: true });
    from = at + needle.length;
  }
  if (from < text.length) parts.push({ text: text.slice(from), match: false });

  return parts.length === 0 ? [{ text, match: false }] : parts;
}

/* ───────────────────────────── level rules ───────────────────────────── */

function ordinalOf(levels: readonly TreeLevel[], code: string | null | undefined): number | null {
  if (code === null || code === undefined) return null;

  return levels.find((level) => level.code === code)?.ordinal ?? null;
}

/**
 * Whether a node of level `nodeLevel` may stand under a parent of level `parentLevel` (`null` - root).
 * A node stands only deeper than its parent; skipped levels must be optional.
 * An unknown level (not in the list) does not block: the server has the final say (422).
 */
export function canPlace(
  levels: readonly TreeLevel[],
  parentLevel: string | null | undefined,
  nodeLevel: string | null | undefined,
): boolean {
  const node = ordinalOf(levels, nodeLevel);
  if (node === null) return true;

  const parent = parentLevel === null || parentLevel === undefined ? 0 : ordinalOf(levels, parentLevel);
  if (parent === null) return true;
  if (parent === node && node > 0 && levels.find((level) => level.code === nodeLevel)?.allowsSelfNesting === true) return true;
  if (parent >= node) return false;

  return levels.filter((level) => level.ordinal > parent && level.ordinal < node).every((level) => level.isOptional);
}

/** Levels at which a child can be added to a parent (`null` - root): the nearest ones, up to and including the first mandatory one. */
export function childLevelsFor(levels: readonly TreeLevel[], parentLevel: string | null | undefined): TreeLevel[] {
  const parent = parentLevel === null || parentLevel === undefined ? 0 : ordinalOf(levels, parentLevel);
  if (parent === null) return [];

  const sorted = [...levels].sort((a, b) => a.ordinal - b.ordinal).filter((level) => level.ordinal > parent);
  const out: TreeLevel[] = [];
  for (const level of sorted) {
    out.push(level);
    if (!level.isOptional) break;
  }

  // Nesting a level into itself goes last in the list: the main ("next") action stays first.
  const own = levels.find((level) => level.ordinal === parent);
  if (own !== undefined && own.allowsSelfNesting === true) out.push(own);

  return out;
}

export interface MoveTarget {
  readonly node: TreeNode;
  readonly path: string;
}

export interface MoveTargets {
  /** Whether a node can be made a root. */
  readonly rootAllowed: boolean;
  readonly items: readonly MoveTarget[];
  /** How many places matched in total (items truncated to `limit`). */
  readonly total: number;
}

/**
 * Where a node can be moved: not itself, not its descendants, not an already subtracted (retired) parent,
 * and the level allows it (`canPlace`). Search - by code and name of the parent node.
 */
export function moveTargets(
  index: TreeIndex,
  levels: readonly TreeLevel[],
  node: TreeNode,
  query: string,
  limit: number,
): MoveTargets {
  const banned = descendantIds(index, node.id);
  banned.add(node.id);
  const needle = query.trim().toLocaleLowerCase();

  const matches: MoveTarget[] = [];
  for (const candidate of index.byId.values()) {
    if (banned.has(candidate.id) || candidate.retired === true) continue;
    if (!canPlace(levels, candidate.levelCode, node.levelCode)) continue;
    if (needle !== '' && !`${candidate.label} ${candidate.code ?? ''}`.toLocaleLowerCase().includes(needle)) continue;
    matches.push({ node: candidate, path: pathLabel(index, candidate.id) });
  }
  matches.sort((a, b) => a.path.localeCompare(b.path, 'en'));

  return {
    rootAllowed: canPlace(levels, null, node.levelCode),
    items: matches.slice(0, limit),
    total: matches.length,
  };
}

/* ───────────────────────────── keyboard ───────────────────────────── */

export interface TreeKeyInput {
  readonly key: string;
  readonly altKey?: boolean | undefined;
  readonly ctrlKey?: boolean | undefined;
  readonly metaKey?: boolean | undefined;
}

export type TreeKeyAction =
  | { readonly type: 'focus'; readonly id: TreeNodeId }
  | { readonly type: 'expand'; readonly id: TreeNodeId }
  | { readonly type: 'collapse'; readonly id: TreeNodeId }
  | { readonly type: 'select'; readonly id: TreeNodeId }
  | { readonly type: 'retire'; readonly id: TreeNodeId }
  | { readonly type: 'move'; readonly id: TreeNodeId }
  | { readonly type: 'add'; readonly id: TreeNodeId }
  | {
      readonly type: 'reorder';
      readonly id: TreeNodeId;
      readonly parentId: TreeNodeId | null;
      readonly beforeId: TreeNodeId | null;
      readonly position: number;
      readonly total: number;
    }
  | { readonly type: 'none' };

const None: TreeKeyAction = { type: 'none' };

/** Whether this is a character for type-ahead search. */
export function isTypeaheadKey(input: TreeKeyInput): boolean {
  return input.key.length === 1 && input.key !== ' ' && input.altKey !== true && input.ctrlKey !== true && input.metaKey !== true;
}

/**
 * First visible row after `from` whose name starts with the typed text (cyclically).
 * The same character pressed repeatedly cycles through rows with that letter.
 */
export function typeaheadTarget(rows: readonly TreeRow[], from: number, buffer: string): TreeRow | undefined {
  const needle = buffer.toLocaleLowerCase();
  if (needle === '' || rows.length === 0) return undefined;

  const repeated = [...needle].every((char) => char === needle[0]);
  const text = repeated ? (needle[0] ?? '') : needle;
  const start = repeated || needle.length === 1 ? from + 1 : from;
  for (let step = 0; step < rows.length; step += 1) {
    const row = rows[(((start + step) % rows.length) + rows.length) % rows.length];
    if (row !== undefined && row.node.label.toLocaleLowerCase().startsWith(text)) return row;
  }

  return undefined;
}

/**
 * Key → action (WAI-ARIA tree pattern + node management).
 *
 * ↑/↓/Home/End - movement; → expands or goes to the first child; ← collapses or goes to the parent;
 * Enter/Space - select; Delete - retire; Alt+M - "Move to..."; Insert - add a child;
 * Alt+↑/Alt+↓ - order among siblings. `canEdit=false` disables only changes.
 */
export function resolveTreeKey(
  rows: readonly TreeRow[],
  index: TreeIndex,
  at: number,
  input: TreeKeyInput,
  options: { readonly canEdit: boolean; readonly reorderable: boolean },
): TreeKeyAction {
  const row = rows[at];
  if (row === undefined) return None;
  const focus = (target: TreeRow | undefined): TreeKeyAction =>
    target === undefined ? None : { type: 'focus', id: target.node.id };

  if (input.ctrlKey === true || input.metaKey === true) return None;

  if (input.altKey === true) {
    if (!options.canEdit) return None;
    if (input.key === 'm' || input.key === 'M') return { type: 'move', id: row.node.id };
    if (input.key === 'ArrowUp' || input.key === 'ArrowDown') {
      if (!options.reorderable || row.node.retired === true) return None;
      const parent = row.node.parentId !== null && index.byId.has(row.node.parentId) ? row.node.parentId : null;
      const siblings = index.children.get(parent) ?? [];
      const position = siblings.findIndex((item) => item.id === row.node.id);
      const delta = input.key === 'ArrowUp' ? -1 : 1;
      const target = position + delta;
      if (position < 0 || target < 0 || target >= siblings.length) return None;
      // Before whom to stand: up - before the sibling above; down - before the sibling that follows the next one (or at the end).
      const beforeId = delta < 0 ? (siblings[target]?.id ?? null) : (siblings[target + 1]?.id ?? null);

      return { type: 'reorder', id: row.node.id, parentId: parent, beforeId, position: target + 1, total: siblings.length };
    }

    return None;
  }

  switch (input.key) {
    case 'ArrowDown':
      return focus(rows[at + 1]);
    case 'ArrowUp':
      return focus(rows[at - 1]);
    case 'Home':
      return focus(rows[0]);
    case 'End':
      return focus(rows[rows.length - 1]);
    case 'ArrowRight':
      if (!row.hasChildren) return None;

      return row.expanded ? focus(rows[at + 1]) : { type: 'expand', id: row.node.id };
    case 'ArrowLeft': {
      if (row.hasChildren && row.expanded) return { type: 'collapse', id: row.node.id };
      const parent = rows.slice(0, at).reverse().find((candidate) => candidate.level === row.level - 1);

      return focus(parent);
    }
    case 'Enter':
    case ' ':
      return { type: 'select', id: row.node.id };
    case 'Delete':
      return options.canEdit && row.node.retired !== true ? { type: 'retire', id: row.node.id } : None;
    case 'Insert':
      return options.canEdit ? { type: 'add', id: row.node.id } : None;
    default:
      return None;
  }
}
