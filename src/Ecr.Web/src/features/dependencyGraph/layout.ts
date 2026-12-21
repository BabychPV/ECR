/**
 * Layout of the "Dependency graph" diagram (mockup A, P-1208-DEPGRAPH-A): columns — levels of calculation order, nodes — templates,
 * arrows — "source → consumer".
 *
 * ⚠ Deterministic: the same input gives the same coordinates (the order in a column — barycenter with ties broken by
 * input order, no randomness), so snapshots and tests are stable.
 *
 * ⛔ Arrows do not cross nodes. An edge between adjacent columns is a Bézier curve with horizontal tangents, and all of
 * it lies in the gap between the columns (x is monotonic). An edge across several levels goes through "waypoints" — separate
 * slots in the columns that do not overlap with nodes (classic Sugiyama dummy vertices). A back edge (a cycle) goes around the
 * diagram above, in a band over all nodes.
 */

export interface LayoutNodeInput {
  readonly id: number;
  /** Server level (`TemplateGraphOrder`); columns — sorted distinct levels. */
  readonly level: number;
  readonly height: number;
}

export interface LayoutEdgeInput {
  readonly key: string;
  readonly from: number;
  readonly to: number;
}

export interface LayoutOptions {
  readonly nodeWidth: number;
  readonly columnGap: number;
  readonly rowGap: number;
  /** Height of a long edge's waypoint slot. */
  readonly waypointHeight: number;
  /** Canvas padding on all sides. */
  readonly padding: number;
  /** Height of the band above the nodes for back edges (if there are any). */
  readonly backLane: number;
}

export const DefaultLayoutOptions: LayoutOptions = {
  nodeWidth: 264,
  columnGap: 112,
  rowGap: 12,
  waypointHeight: 12,
  padding: 16,
  backLane: 28,
};

export interface PlacedNode {
  readonly id: number;
  readonly column: number;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

export interface PlacedEdge {
  readonly key: string;
  readonly from: number;
  readonly to: number;
  /** SVG path (`d`). */
  readonly path: string;
  /** A back edge or one within a level — only in a cycle. */
  readonly back: boolean;
}

export interface PlacedColumn {
  readonly level: number;
  readonly x: number;
}

export interface Layout {
  readonly nodes: ReadonlyMap<number, PlacedNode>;
  readonly edges: readonly PlacedEdge[];
  readonly columns: readonly PlacedColumn[];
  readonly width: number;
  readonly height: number;
  /** Order of nodes in each column top to bottom (for Tab and text). */
  readonly order: readonly (readonly number[])[];
}

/** A column item: a node or a waypoint of a long edge. */
interface Item {
  readonly key: string;
  readonly node: number | null;
  readonly height: number;
  y: number;
}

/** A segment between adjacent columns (item keys). */
interface Segment {
  readonly from: string;
  readonly to: string;
}

const nodeKey = (id: number): string => `n${String(id)}`;
const waypointKey = (edge: string, column: number): string => `w${edge}@${String(column)}`;

/** Number of segment crossings between columns `c` and `c + 1` for the current order. */
function crossings(segments: readonly Segment[], position: ReadonlyMap<string, number>): number {
  let count = 0;

  for (let i = 0; i < segments.length; i += 1) {
    const a = segments[i] as Segment;
    const a1 = position.get(a.from) ?? 0;
    const a2 = position.get(a.to) ?? 0;

    for (let j = i + 1; j < segments.length; j += 1) {
      const b = segments[j] as Segment;
      const b1 = position.get(b.from) ?? 0;
      const b2 = position.get(b.to) ?? 0;
      if ((a1 - b1) * (a2 - b2) < 0) count += 1;
    }
  }

  return count;
}

/** Reordering a column by the average position of neighbours (barycenter); without neighbours — stays in place. */
function reorder(
  column: Item[],
  neighbours: ReadonlyMap<string, readonly string[]>,
  position: ReadonlyMap<string, number>,
): Item[] {
  const keyed = column.map((item, index) => {
    const around = (neighbours.get(item.key) ?? []).map((k) => position.get(k)).filter((p): p is number => p !== undefined);
    const bary = around.length === 0 ? index : around.reduce((s, p) => s + p, 0) / around.length;

    return { item, bary, index };
  });

  keyed.sort((a, b) => a.bary - b.bary || a.index - b.index);

  return keyed.map((k) => k.item);
}

/**
 * Layout: `nodes` — in the desired initial order (usually by code), `edges` — "source → consumer".
 *
 * Edges whose end is not among the nodes are skipped.
 */
export function layoutGraph(
  nodes: readonly LayoutNodeInput[],
  edges: readonly LayoutEdgeInput[],
  options: LayoutOptions = DefaultLayoutOptions,
): Layout {
  const { nodeWidth, columnGap, rowGap, waypointHeight, padding, backLane } = options;
  const levels = [...new Set(nodes.map((n) => n.level))].sort((a, b) => a - b);
  const columnOf = new Map(levels.map((level, index) => [level, index] as const));
  const nodeById = new Map(nodes.map((n) => [n.id, n] as const));

  const columns: Item[][] = levels.map(() => []);
  for (const node of nodes) {
    columns[columnOf.get(node.level) as number]?.push({ key: nodeKey(node.id), node: node.id, height: node.height, y: 0 });
  }

  // Chains of items for each forward edge; back edges — separately.
  const known = edges.filter((e) => nodeById.has(e.from) && nodeById.has(e.to) && e.from !== e.to);
  const chains = new Map<string, string[]>();
  const back: LayoutEdgeInput[] = [];

  for (const edge of known) {
    const c1 = columnOf.get((nodeById.get(edge.from) as LayoutNodeInput).level) as number;
    const c2 = columnOf.get((nodeById.get(edge.to) as LayoutNodeInput).level) as number;

    if (c2 <= c1) {
      back.push(edge);
      continue;
    }

    const chain = [nodeKey(edge.from)];
    for (let c = c1 + 1; c < c2; c += 1) {
      const key = waypointKey(edge.key, c);
      columns[c]?.push({ key, node: null, height: waypointHeight, y: 0 });
      chain.push(key);
    }
    chain.push(nodeKey(edge.to));
    chains.set(edge.key, chain);
  }

  // Segments between adjacent columns and the neighbours of each item on the left/right.
  const between: Segment[][] = levels.map(() => []);
  const left = new Map<string, string[]>();
  const right = new Map<string, string[]>();
  const columnOfItem = new Map<string, number>();
  columns.forEach((column, c) => column.forEach((item) => columnOfItem.set(item.key, c)));

  for (const chain of chains.values()) {
    for (let i = 0; i + 1 < chain.length; i += 1) {
      const from = chain[i] as string;
      const to = chain[i + 1] as string;
      between[columnOfItem.get(from) as number]?.push({ from, to });
      right.set(from, [...(right.get(from) ?? []), to]);
      left.set(to, [...(left.get(to) ?? []), from]);
    }
  }

  const positions = (): Map<string, number> => {
    const map = new Map<string, number>();
    columns.forEach((column) => column.forEach((item, index) => map.set(item.key, index)));

    return map;
  };
  const totalCrossings = (): number => {
    const position = positions();

    return between.reduce((n, segments) => n + crossings(segments, position), 0);
  };

  // Order in columns: barycenter passes down and up, after each — local swaps of neighbours (transpose);
  // the order best by the number of crossings is kept (on a tie — the earlier one, so the result is stable).
  let best = columns.map((column) => [...column]);
  let bestCrossings = totalCrossings();
  const keepIfBetter = (): void => {
    const now = totalCrossings();
    if (now < bestCrossings) {
      bestCrossings = now;
      best = columns.map((column) => [...column]);
    }
  };

  /**
   * Adjacent pairs in a column swap while this reduces crossings. The pair cost is computed only over the edges of the two
   * items (the neighbours on the left and right stay in place), so a pass is O(edges²) per column, not per attempt.
   */
  const transpose = (): void => {
    const position = positions();
    const cost = (upper: string, lower: string): number => {
      let n = 0;
      for (const side of [left, right]) {
        for (const a of side.get(upper) ?? []) {
          for (const b of side.get(lower) ?? []) if ((position.get(a) ?? 0) > (position.get(b) ?? 0)) n += 1;
        }
      }
      return n;
    };

    for (let round = 0; round < 6; round += 1) {
      let improved = false;
      for (const column of columns) {
        for (let i = 0; i + 1 < column.length; i += 1) {
          const u = column[i] as Item;
          const v = column[i + 1] as Item;
          if (cost(v.key, u.key) < cost(u.key, v.key)) {
            column[i] = v;
            column[i + 1] = u;
            position.set(v.key, i);
            position.set(u.key, i + 1);
            improved = true;
          }
        }
      }
      if (!improved) return;
    }
  };

  for (let sweep = 0; sweep < 12 && bestCrossings > 0; sweep += 1) {
    if (sweep % 2 === 0) {
      for (let c = 1; c < columns.length; c += 1) columns[c] = reorder(columns[c] as Item[], left, positions());
    } else {
      for (let c = columns.length - 2; c >= 0; c -= 1) columns[c] = reorder(columns[c] as Item[], right, positions());
    }
    transpose();
    keepIfBetter();
  }

  for (let c = 0; c < columns.length; c += 1) columns[c] = best[c] as Item[];

  // Vertical: the first column — a stack; then each item is pulled to the middle of its left neighbours, without overlaps.
  const top = padding + (back.length > 0 ? backLane : 0);
  const centre = new Map<string, number>();

  columns.forEach((column, c) => {
    let cursor = top;
    const desired = column.map((item) => {
      const around = (left.get(item.key) ?? []).map((k) => centre.get(k)).filter((v): v is number => v !== undefined);

      return c === 0 || around.length === 0 ? null : around.reduce((s, v) => s + v, 0) / around.length - item.height / 2;
    });

    for (let i = 0; i < column.length; i += 1) {
      const item = column[i] as Item;
      item.y = Math.max(desired[i] ?? cursor, cursor);
      cursor = item.y + item.height + rowGap;
    }

    // A column that was pushed down is raised by the average deviation from the desired (not above the canvas top).
    const deviations = column
      .map((item, i) => (desired[i] === null ? null : (desired[i] as number) - item.y))
      .filter((d): d is number => d !== null);
    const shift = deviations.length === 0 ? 0 : deviations.reduce((s, d) => s + d, 0) / deviations.length;
    const lift = Math.max(Math.min(shift, 0), top - (column[0]?.y ?? top));
    for (const item of column) {
      item.y = Math.round(item.y + lift);
      centre.set(item.key, item.y + item.height / 2);
    }
  });

  const columnX = (c: number): number => padding + c * (nodeWidth + columnGap);
  const itemByKey = new Map<string, { item: Item; column: number }>();
  columns.forEach((column, c) => column.forEach((item) => itemByKey.set(item.key, { item, column: c })));

  const placed = new Map<number, PlacedNode>();
  for (const { item, column } of itemByKey.values()) {
    if (item.node === null) continue;
    placed.set(item.node, { id: item.node, column, x: columnX(column), y: item.y, width: nodeWidth, height: item.height });
  }

  // Ports: a node's outgoing segments — along the right side by target height; incoming — along the left by source height.
  const portY = (key: string, side: 'in' | 'out', other: string): number => {
    const { item } = itemByKey.get(key) as { item: Item };
    if (item.node === null) return item.y + item.height / 2;

    const peers = [...((side === 'out' ? right : left).get(key) ?? [])].sort(
      (a, b) => (centre.get(a) ?? 0) - (centre.get(b) ?? 0) || a.localeCompare(b),
    );
    const index = peers.indexOf(other);
    const inset = Math.min(16, item.height / 4);

    return item.y + inset + ((item.height - inset * 2) * (index + 1)) / (peers.length + 1);
  };

  const curve = (x1: number, y1: number, x2: number, y2: number): string => {
    const dx = (x2 - x1) / 2;

    return `C ${fmt(x1 + dx)} ${fmt(y1)} ${fmt(x2 - dx)} ${fmt(y2)} ${fmt(x2)} ${fmt(y2)}`;
  };

  const placedEdges: PlacedEdge[] = [];

  for (const edge of known) {
    const chain = chains.get(edge.key);
    if (chain === undefined) continue;

    const parts: string[] = [];
    for (let i = 0; i + 1 < chain.length; i += 1) {
      const from = chain[i] as string;
      const to = chain[i + 1] as string;
      const a = itemByKey.get(from) as { item: Item; column: number };
      const b = itemByKey.get(to) as { item: Item; column: number };
      const x1 = columnX(a.column) + nodeWidth;
      const y1 = portY(from, 'out', to);
      const x2 = columnX(b.column);
      const y2 = portY(to, 'in', from);

      if (i === 0) parts.push(`M ${fmt(x1)} ${fmt(y1)}`);
      else parts.push(`L ${fmt(x1)} ${fmt(y1)}`);
      parts.push(curve(x1, y1, x2, y2));
    }

    placedEdges.push({ key: edge.key, from: edge.from, to: edge.to, path: parts.join(' '), back: false });
  }

  // Back edges: up in the gap to the right of the source, in a band over the nodes, down in the gap to the left of the consumer.
  back.forEach((edge, index) => {
    const a = placed.get(edge.from) as PlacedNode;
    const b = placed.get(edge.to) as PlacedNode;
    const lane = padding + ((index % 3) + 1) * (backLane / 4);
    const x1 = a.x + nodeWidth;
    const y1 = a.y + a.height / 2;
    const x2 = b.x;
    const y2 = b.y + b.height / 2;
    const out = x1 + columnGap / 3;
    const into = x2 - columnGap / 3;
    const path = [
      `M ${fmt(x1)} ${fmt(y1)}`,
      `C ${fmt(out)} ${fmt(y1)} ${fmt(out)} ${fmt(lane)} ${fmt(out - columnGap / 6)} ${fmt(lane)}`,
      `L ${fmt(into + columnGap / 6)} ${fmt(lane)}`,
      `C ${fmt(into)} ${fmt(lane)} ${fmt(into)} ${fmt(y2)} ${fmt(x2)} ${fmt(y2)}`,
    ].join(' ');

    placedEdges.push({ key: edge.key, from: edge.from, to: edge.to, path, back: true });
  });

  const bottom = Math.max(top, ...[...itemByKey.values()].map(({ item }) => item.y + item.height));
  const width =
    columns.length === 0 ? 0 : columnX(columns.length - 1) + nodeWidth + padding + (back.length > 0 ? columnGap / 3 : 0);

  return {
    nodes: placed,
    edges: placedEdges,
    columns: levels.map((level, c) => ({ level, x: columnX(c) })),
    width,
    height: bottom + padding,
    order: columns.map((column) => column.filter((item) => item.node !== null).map((item) => item.node as number)),
  };
}

function fmt(value: number): string {
  return String(Math.round(value * 10) / 10);
}
