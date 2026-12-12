import type { DocumentSource } from './api';
import type { GraphView, ReadLink, TemplateView } from './graphView';

/**
 * Модель схеми (макет A): які шаблони стоять у колонках, які — у компактній групі «Без зв'язків», стрілки й шляхи для
 * підсвічування.
 */

/** Зв'язок «джерело → споживач» на схемі. */
export interface DiagramLink {
  readonly key: string;
  readonly sourceId: number;
  readonly consumerId: number;
  readonly read: ReadLink;
}

export interface DiagramModel {
  /** Шаблони зі зв'язками — у колонках за рівнем. */
  readonly linked: readonly TemplateView[];
  /** Шаблони без жодного зв'язку — компактною групою. */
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

/** Шлях через вузол: усі його предки й нащадки (транзитивно) і ребра між ними. */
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

  // Униз (споживачі) і вгору (джерела) окремо: брати «сусідів сусідів» в обидва боки означало б підсвітити пів схеми.
  walk(true);
  walk(false);

  return { nodes, links: keys };
}

/** Шлях через стрілку: її кінці й саме ребро. */
export function pathOfLink(link: DiagramLink): PathHighlight {
  return { nodes: new Set([link.sourceId, link.consumerId]), links: new Set([link.key]) };
}

/** Що показують пігулки вузла. */
export interface NodeFacts {
  readonly isSource: boolean;
  readonly isConsumer: boolean;
  readonly source: DocumentSource | undefined;
  /** Унікальні обсяги читання споживача (`ReadLink.link`). */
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

/** Рядки пігулок вузла: джерело (1–2) і споживач (0–1). */
export function pillRows(facts: NodeFacts): number {
  const sourceRows = facts.isSource ? (facts.source === undefined ? 1 : 2) : 0;

  return sourceRows + (facts.isConsumer ? 1 : 0);
}
