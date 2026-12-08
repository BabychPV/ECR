import { describe, expect, it } from 'vitest';
import { largeGraph, LargeLinkCount, LargeTemplateCount } from '../__fixtures__/largeGraph';
import { buildDiagramModel, nodeFacts, pathThrough, pillRows } from '../diagramModel';
import { nodeHeight } from '../DependencyDiagram';
import { buildGraphView } from '../graphView';
import { layoutGraph, type Layout, type PlacedNode } from '../layout';

/**
 * P-1208-DEPGRAPH-A, AC-2: розкладка схеми за рівнями — без накладань, стрілки не перетинають вузлів, детермінована,
 * швидка на 40 шаблонах / 60 зв'язках.
 *
 * ⚠ Мутації (локально, кожна червоніє): у `layoutGraph` прибрати проміжні точки довгих ребер (`chain.push(waypoint…)`)
 * — «стрілки не перетинають вузлів» червоний; прибрати `Math.max(desired, cursor)` (накладання дозволено) — «без
 * накладань» червоний; прибрати проходи barycenter — «перетинів менше, ніж за кодом» червоний.
 */

/** Точки шляху SVG (`M`, `L`, `C`), кубічні криві — з кроком 1/24. */
function samplePath(d: string): { x: number; y: number }[] {
  const tokens = d.split(/\s+/).filter((s) => s.length > 0);
  const points: { x: number; y: number }[] = [];
  let at = 0;
  let cx = 0;
  let cy = 0;
  const num = (): number => Number(tokens[at++]);

  while (at < tokens.length) {
    const cmd = tokens[at++];
    if (cmd === 'M' || cmd === 'L') {
      const x = num();
      const y = num();
      if (cmd === 'L') {
        for (let s = 1; s <= 24; s += 1) points.push({ x: cx + ((x - cx) * s) / 24, y: cy + ((y - cy) * s) / 24 });
      } else points.push({ x, y });
      cx = x;
      cy = y;
    } else if (cmd === 'C') {
      const [x1, y1, x2, y2, x, y] = [num(), num(), num(), num(), num(), num()];
      for (let s = 1; s <= 24; s += 1) {
        const t = s / 24;
        const u = 1 - t;
        points.push({
          x: u * u * u * cx + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x,
          y: u * u * u * cy + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y,
        });
      }
      cx = x;
      cy = y;
    } else {
      throw new Error(`невідома команда ${String(cmd)}`);
    }
  }

  return points;
}

const inside = (p: { x: number; y: number }, n: PlacedNode): boolean =>
  p.x > n.x + 0.5 && p.x < n.x + n.width - 0.5 && p.y > n.y + 0.5 && p.y < n.y + n.height - 0.5;

function layoutOf(graph = largeGraph): { layout: Layout; ms: number } {
  const view = buildGraphView(graph);
  const model = buildDiagramModel(view);
  const started = performance.now();
  const layout = layoutGraph(
    model.linked.map((tpl) => ({ id: tpl.id, level: tpl.level, height: nodeHeight(pillRows(nodeFacts(tpl, undefined))) })),
    model.links.map((l) => ({ key: l.key, from: l.sourceId, to: l.consumerId })),
  );

  return { layout, ms: performance.now() - started };
}

/** Перетини стрілок між сусідніми колонками за координатами портів (наближено — за серединами кінців). */
function crossingCount(layout: Layout): number {
  const segments = layout.edges.map((e) => {
    const a = layout.nodes.get(e.from) as PlacedNode;
    const b = layout.nodes.get(e.to) as PlacedNode;

    return { c1: a.column, c2: b.column, y1: a.y, y2: b.y };
  });
  let count = 0;
  for (let i = 0; i < segments.length; i += 1) {
    for (let j = i + 1; j < segments.length; j += 1) {
      const a = segments[i] as (typeof segments)[number];
      const b = segments[j] as (typeof segments)[number];
      if (a.c1 === b.c1 && a.c2 === b.c2 && (a.y1 - b.y1) * (a.y2 - b.y2) < 0) count += 1;
    }
  }

  return count;
}

describe('Розкладка схеми «Граф залежностей» (AC-2)', () => {
  it('фікстура: 40 шаблонів, 60 зв’язків, частина — без зв’язків', () => {
    const model = buildDiagramModel(buildGraphView(largeGraph));
    expect(model.linked.length + model.unlinked.length).toBe(LargeTemplateCount);
    expect(model.links).toHaveLength(LargeLinkCount);
    expect(model.unlinked.length).toBeGreaterThan(0);
  });

  it('вузли однієї колонки не накладаються; колонки не перекриваються', () => {
    const { layout } = layoutOf();
    const nodes = [...layout.nodes.values()];

    for (let i = 0; i < nodes.length; i += 1) {
      for (let j = i + 1; j < nodes.length; j += 1) {
        const a = nodes[i] as PlacedNode;
        const b = nodes[j] as PlacedNode;
        const overlap = a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;
        expect(overlap, `${String(a.id)} і ${String(b.id)}`).toBe(false);
      }
    }
    expect(Math.min(...nodes.map((n) => n.y))).toBeGreaterThanOrEqual(0);
    expect(Math.max(...nodes.map((n) => n.y + n.height))).toBeLessThanOrEqual(layout.height);
  });

  it('стрілки не проходять крізь вузли (ні свої кінці, ні чужі)', () => {
    const { layout } = layoutOf();
    const nodes = [...layout.nodes.values()];
    const hits: string[] = [];

    for (const edge of layout.edges) {
      for (const point of samplePath(edge.path)) {
        for (const node of nodes) {
          if (inside(point, node)) hits.push(`${edge.key} крізь ${String(node.id)}`);
        }
      }
    }

    expect([...new Set(hits)]).toEqual([]);
    // Довгі зв'язки справді є (інакше перевірка вище нічого не доводила б про проміжні точки).
    expect(layout.edges.some((e) => (layout.nodes.get(e.to) as PlacedNode).column - (layout.nodes.get(e.from) as PlacedNode).column > 1)).toBe(true);
  });

  it('детермінована: той самий вхід — ті самі координати й шляхи', () => {
    const a = layoutOf().layout;
    const b = layoutOf().layout;

    expect([...b.nodes.values()]).toEqual([...a.nodes.values()]);
    expect(b.edges).toEqual(a.edges);
  });

  it('упорядкування зменшує перетини проти порядку за кодом', () => {
    const { layout } = layoutOf();

    // Наївний стос за кодом (id зростає разом із кодом у фікстурі) — те, що було б без проходів barycenter.
    const naive = [...layout.nodes.values()].sort((x, y) => x.column - y.column || x.id - y.id);
    const cols = new Map<number, number>();
    const naiveY = new Map<number, number>();
    for (const n of naive) {
      const y = cols.get(n.column) ?? 0;
      naiveY.set(n.id, y);
      cols.set(n.column, y + n.height + 12);
    }
    const naiveLayout: Layout = {
      ...layout,
      nodes: new Map([...layout.nodes].map(([id, n]) => [id, { ...n, y: naiveY.get(id) ?? 0 }] as const)),
    };
    expect(crossingCount(layout)).toBeLessThan(crossingCount(naiveLayout));
  });

  it('швидка: розкладка 40/60 — до 100 мс', () => {
    layoutOf();
    const { ms } = layoutOf();
    expect(ms).toBeLessThan(100);
  });

  it('ребро назад (цикл) обходить вузли смугою зверху', () => {
    const layout = layoutGraph(
      [
        { id: 1, level: 0, height: 80 },
        { id: 2, level: 1, height: 80 },
        { id: 3, level: 1, height: 80 },
      ],
      [
        { key: '1-2', from: 1, to: 2 },
        { key: '2-1', from: 2, to: 1 },
      ],
    );
    const back = layout.edges.find((e) => e.key === '2-1');
    expect(back?.back).toBe(true);
    for (const point of samplePath(back?.path ?? '')) {
      for (const node of layout.nodes.values()) expect(inside(point, node)).toBe(false);
    }
  });

  it('шлях через вузол — усі джерела вгору й споживачі вниз, без «сусідів сусідів» убік', () => {
    const links = [
      { key: '1-2', sourceId: 1, consumerId: 2 },
      { key: '2-3', sourceId: 2, consumerId: 3 },
      { key: '4-3', sourceId: 4, consumerId: 3 },
    ] as unknown as Parameters<typeof pathThrough>[0];

    const path = pathThrough(links, 2);
    expect([...path.nodes].sort()).toEqual([1, 2, 3]);
    expect([...path.links].sort()).toEqual(['1-2', '2-3']);
  });
});
