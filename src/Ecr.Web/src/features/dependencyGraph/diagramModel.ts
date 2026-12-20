import type { DocumentSource } from './api';
import type { GraphView, ReadLink, TemplateView } from './graphView';

/**
 * Diagram model (mockup A): which templates stand in the columns, which in the compact "No links" group, arrows and paths for
 * highlighting.
 */

/** A "source → consumer" link on the diagram. */
export interface DiagramLink {
  readonly key: string;
  readonly sourceId: number;
  readonly consumerId: number;
  readonly read: ReadLink;
}

export interface DiagramModel {
  /** Templates with links — in columns by level. */
  readonly linked: readonly TemplateView[];
  /** Templates without any link — a compact group. */
  readonly unlinked: readonly TemplateView[];
  readonly links: readonly DiagramLink[];
  readonly byId: ReadonlyMap<number, TemplateView>;
}

export const linkKey = (sourceId: number, consumerId: number): string => `${String(sourceId)}-${String(consumerId)}`;

export function buildDiagramModel(view: GraphView): DiagramModel {
  const all = view.levels.flatMap((level) => level.templates);
  const byId = new Map(all.map((t) => [t.id, t] as const));
  const links: DiagramLink[] = [];

  for (const template of all) {
    for (const read of template.reads) {
      if (!byId.has(read.link.sourceTemplateId)) continue;
      links.push({
        key: linkKey(read.link.sourceTemplateId, template.id),
        sourceId: read.link.sourceTemplateId,
        consumerId: template.id,
        read,
      });
    }
  }

  const touched = new Set(links.flatMap((l) => [l.sourceId, l.consumerId]));

  return {
    linked: all.filter((t) => touched.has(t.id)),
    unlinked: all.filter((t) => !touched.has(t.id)),
    links,
    byId,
  };
}

/** Path through a node: all its ancestors and descendants (transitively) and the edges between them. */
export interface PathHighlight {
  readonly nodes: ReadonlySet<number>;
  readonly links: ReadonlySet<string>;
}

export function pathThrough(links: readonly DiagramLink[], id: number): PathHighlight {
  const nodes = new Set<number>([id]);
  const keys = new Set<string>();

  const walk = (downstream: boolean): void => {
    const queue = [id];
    const seen = new Set<number>([id]);

    for (let at = 0; at < queue.length; at += 1) {
      const current = queue[at] as number;
      for (const link of links) {
        if ((downstream ? link.sourceId : link.consumerId) !== current) continue;
        const other = downstream ? link.consumerId : link.sourceId;
        keys.add(link.key);
        nodes.add(other);
        if (!seen.has(other)) {
          seen.add(other);
          queue.push(other);
        }
      }
    }
  };

  // Downward (consumers) and upward (sources) separately: taking "neighbours of neighbours" both ways would highlight half the diagram.
  walk(true);
  walk(false);

  return { nodes, links: keys };
}

/** Path through an arrow: its ends and the edge itself. */
export function pathOfLink(link: DiagramLink): PathHighlight {
  return { nodes: new Set([link.sourceId, link.consumerId]), links: new Set([link.key]) };
}

/** What the node pills show. */
export interface NodeFacts {
  readonly isSource: boolean;
  readonly isConsumer: boolean;
  readonly source: DocumentSource | undefined;
  /** Unique read scopes of the consumer (`ReadLink.link`). */
  readonly scopes: readonly ReadLink['link'][];
  readonly viaFormula: boolean;
  readonly viaMethodology: boolean;
}

export function nodeFacts(template: TemplateView, source: DocumentSource | undefined): NodeFacts {
  const seen = new Set<string>();
  const scopes: ReadLink['link'][] = [];

  for (const read of template.reads) {
    const id = `${read.link.scope}:${String(read.link.monthMask)}`;
    if (seen.has(id)) continue;
    seen.add(id);
    scopes.push(read.link);
  }

  return {
    isSource: template.consumerCodes.length > 0 || source !== undefined,
    isConsumer: template.reads.length > 0,
    source,
    scopes,
    viaFormula: template.reads.some((r) => r.link.viaTemplateFormula),
    viaMethodology: template.reads.some((r) => r.link.viaMethodology),
  };
}

/** Node pill rows: source (1–2) and consumer (0–1). */
export function pillRows(facts: NodeFacts): number {
  const sourceRows = facts.isSource ? (facts.source === undefined ? 1 : 2) : 0;

  return sourceRows + (facts.isConsumer ? 1 : 0);
}
