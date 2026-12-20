import type { components } from '@/api/schema';

/** Document dependency graph (`GET /api/v1/dependency-graph`, `B179 L4`). */
export type DependencyGraph = components['schemas']['DependencyGraphDto'];

/** A graph edge with evidence. */
export type DependencyEdge = components['schemas']['DependencyEdgeDto'];

/** Edge evidence. */
export type DependencyEvidence = components['schemas']['DependencyEvidenceDto'];

/** A collapsed "source document → consumer document" edge with its link. */
export type TemplateLink = components['schemas']['DependencyTemplateLinkDto'];

/** Graph construction remark. */
export type DependencyDiagnostic = components['schemas']['DependencyDiagnosticDto'];

/**
 * The methodology through which the consumer reads the source's data.
 *
 * `direct` — the methodology itself reads the source document directly (`DOCVALUE`); otherwise it reads the RESULTS of another methodology
 * (`via` — its code) that reads the source document — transitively.
 */
export interface MethodologyVia {
  readonly code: string;
  readonly direct: boolean;
  readonly via: string | null;
  /** Codes of the methodology's formulas/script that read the source document (evidence of the documentReference edge). */
  readonly formulas: readonly string[];
}

/** One consumer of the source document: where it reads from, how this is proven. */
export interface ReadLink {
  readonly link: TemplateLink;
  readonly sourceCode: string;
  /** Evidence of reading by template formulas (limited by the server; how many in total — `formulaTotal`). */
  readonly formulaEvidence: readonly DependencyEvidence[];
  readonly formulaTotal: number;
  readonly methodologies: readonly MethodologyVia[];
}

/**
 * PI-FLOW-B (`D-600`): a collection entity that writes into a template's tables (a `collects` edge), with a source and evidence (mappings:
 * "table.column ← field", event maps).
 */
export interface CollectedFrom {
  readonly entityId: number;
  readonly sourceCode: string;
  readonly entityKind: string | null;
  readonly ownerCode: string | null;
  readonly entityCode: string;
  readonly details: readonly string[];
}

/** A template at a graph level. */
export interface TemplateView {
  readonly id: number;
  readonly code: string;
  readonly level: number;
  readonly onCycle: boolean;
  /** Codes of consumer templates that read this template directly (`DOCVALUE`). */
  readonly consumerCodes: readonly string[];
  readonly reads: readonly ReadLink[];
  /** PI-FLOW-B: collection entities that write into the template's tables. */
  readonly collectedFrom: readonly CollectedFrom[];
}

/** Level of calculation order. */
export interface LevelView {
  readonly level: number;
  readonly templates: readonly TemplateView[];
}

/** A template cycle by codes. */
export interface CycleView {
  readonly codes: readonly string[];
}

/** Model of the "Dependency graph" screen. */
export interface GraphView {
  readonly levels: readonly LevelView[];
  readonly cycles: readonly CycleView[];
  readonly diagnostics: readonly DependencyDiagnostic[];
  readonly templateCount: number;
  readonly linkCount: number;
  readonly truncated: boolean;
}

/**
 * ✎ hse400-direct-ref P2: the consumer's "lookup" that reads the source document directly — there is no lookup, there is the `DOCVALUE` function
 * (the same spelling as the server's `SourceDocumentForms.Name`).
 */
export const DIRECT_REFERENCE = 'DOCVALUE';

const byCode = (a: { readonly code: string }, b: { readonly code: string }): number =>
  a.code.localeCompare(b.code, 'en', { sensitivity: 'base' });

/**
 * Methodologies through which template `consumerId` reads the source document: direct (read the document) and transitive
 * (read the results of a methodology that reads the document). A breadth-first walk of the edges `documentReference → methodology` and
 * `methodology → methodology` (reading results); evidence of direct reading — the codes of the edge's formulas.
 */
function methodologiesInto(
  graph: DependencyGraph,
  methodologyCodes: ReadonlyMap<number, string>,
  link: TemplateLink,
  consumerId: number,
): MethodologyVia[] {
  const direct = new Map<number, string[]>();
  for (const edge of graph.edges) {
    // ✎ hse400-direct-ref P2: a methodology reads the source template's document directly (`DOCVALUE`).
    const readsDocument =
      edge.kind === 'documentReference' &&
      edge.fromKind === 'template' &&
      edge.fromId === link.sourceTemplateId &&
      edge.toKind === 'methodology';
    if (readsDocument) {
      direct.set(
        edge.toId,
        edge.evidence.map((e) => e.detail).filter((d): d is string => typeof d === 'string' && d.length > 0),
      );
    }
  }

  const parent = new Map<number, number | null>([...direct.keys()].map((id) => [id, null]));
  const queue = [...direct.keys()];

  for (let at = 0; at < queue.length; at += 1) {
    const current = queue[at] as number;

    for (const edge of graph.edges) {
      if (
        edge.kind === 'methodologyResult' &&
        edge.fromKind === 'methodology' &&
        edge.fromId === current &&
        !parent.has(edge.toId)
      ) {
        parent.set(edge.toId, current);
        queue.push(edge.toId);
      }
    }
  }

  const writers = new Set(
    graph.edges
      .filter((e) => e.kind === 'writesInto' && e.toKind === 'template' && e.toId === consumerId && parent.has(e.fromId))
      .map((e) => e.fromId),
  );

  return [...writers]
    .map((id): MethodologyVia => {
      const from = parent.get(id) ?? null;

      return {
        code: methodologyCodes.get(id) ?? String(id),
        direct: from === null,
        via: from === null ? null : (methodologyCodes.get(from) ?? String(from)),
        formulas: direct.get(id) ?? [],
      };
    })
    .sort(byCode);
}

/**
 * PI-FLOW-B (`D-600`): collection entities that write into a template — a function by `templateId`. ✎ fx-low-followups-1312 (review #1092 LOW):
 * maps of nodes and sources are built ONCE per graph, not per template (before, `buildGraphView` iterated all nodes and edges N times).
 */
export function collectedIndex(graph: DependencyGraph): (templateId: number) => CollectedFrom[] {
  const entities = new Map(graph.nodes.filter((n) => n.kind === 'sourceEntity').map((n) => [n.id, n] as const));
  const sources = new Map(graph.nodes.filter((n) => n.kind === 'source').map((n) => [n.id, n.code] as const));
  const sourceOf = new Map(
    graph.edges
      .filter((e) => e.kind === 'collects' && e.fromKind === 'source' && e.toKind === 'sourceEntity')
      .map((e) => [e.toId, sources.get(e.fromId) ?? `#${String(e.fromId)}`] as const),
  );
  const byTemplate = new Map<number, CollectedFrom[]>();

  for (const e of graph.edges) {
    if (e.kind !== 'collects' || e.fromKind !== 'sourceEntity' || e.toKind !== 'template') continue;
    const node = entities.get(e.fromId);
    const row: CollectedFrom = {
      entityId: e.fromId,
      sourceCode: sourceOf.get(e.fromId) ?? '',
      entityKind: node?.entityKind ?? null,
      ownerCode: node?.ownerCode ?? null,
      entityCode: node?.code ?? `#${String(e.fromId)}`,
      details: e.evidence.map((v) => v.detail).filter((d): d is string => typeof d === 'string' && d.length > 0),
    };
    const list = byTemplate.get(e.toId);
    if (list === undefined) byTemplate.set(e.toId, [row]);
    else list.push(row);
  }

  for (const list of byTemplate.values()) {
    list.sort((x, y) => `${x.sourceCode} ${x.entityCode}`.localeCompare(`${y.sourceCode} ${y.entityCode}`, 'en', { sensitivity: 'base' }));
  }

  return (templateId) => byTemplate.get(templateId) ?? [];
}

/** PI-FLOW-B (`D-600`): collection entities that write into template `templateId` (`collects` edges entity → template). */
export function collectedInto(graph: DependencyGraph, templateId: number): CollectedFrom[] {
  return collectedIndex(graph)(templateId);
}

/**
 * Screen model from the server response.
 *
 * ⚠ Levels are exactly those the server returned (`TemplateGraphOrder`): the client does not recompute the order. A template that is in
 * no level (the graph was trimmed) does not reach the screen — the trimming is shown by a separate row (`truncated`).
 */
export function buildGraphView(graph: DependencyGraph): GraphView {
  const templates = new Map<number, string>();
  const methodologies = new Map<number, string>();

  for (const node of graph.nodes) {
    if (node.kind === 'template') templates.set(node.id, node.code);
    else if (node.kind === 'methodology') methodologies.set(node.id, node.code);
  }

  const collected = collectedIndex(graph);
  const cycled = new Set(graph.cycles.flatMap((c) => c.templateIds));
  const codeOf = (id: number): string => templates.get(id) ?? `#${String(id)}`;

  const levels = [...graph.levels]
    .sort((a, b) => a.level - b.level)
    .map((level): LevelView => ({
      level: level.level,
      templates: level.templateIds
        .map((id): TemplateView => {
          const reads = graph.templateDependencies
            .filter((d) => d.consumerTemplateId === id)
            .map((link): ReadLink => {
              // ✎ hse400-direct-ref P2: formula evidence — direct reading of the document (`DOCVALUE`).
              const formulaEdges = graph.edges.filter(
                (e) =>
                  e.toKind === 'template' &&
                  e.toId === id &&
                  e.kind === 'documentReference' &&
                  e.fromKind === 'template' &&
                  e.fromId === link.sourceTemplateId,
              );

              return {
                link,
                sourceCode: codeOf(link.sourceTemplateId),
                formulaEvidence: formulaEdges.flatMap((e) => e.evidence),
                formulaTotal: formulaEdges.reduce((n, e) => n + e.evidenceTotal, 0),
                methodologies: link.viaMethodology ? methodologiesInto(graph, methodologies, link, id) : [],
              };
            })
            .sort((a, b) => a.sourceCode.localeCompare(b.sourceCode, 'en', { sensitivity: 'base' }));

          const consumerCodes = graph.templateDependencies
            .filter((d) => d.sourceTemplateId === id)
            .map((d) => codeOf(d.consumerTemplateId))
            .sort((a, b) => a.localeCompare(b, 'en', { sensitivity: 'base' }));

          return {
            id,
            code: codeOf(id),
            level: level.level,
            onCycle: cycled.has(id),
            consumerCodes,
            reads,
            collectedFrom: collected(id),
          };
        })
        .sort(byCode),
    }));

  return {
    levels,
    cycles: graph.cycles.map((c) => ({ codes: c.templateIds.map(codeOf) })),
    diagnostics: graph.diagnostics,
    templateCount: levels.reduce((n, l) => n + l.templates.length, 0),
    linkCount: graph.templateDependencies.length,
    truncated: graph.truncated,
  };
}
