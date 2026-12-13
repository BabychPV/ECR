import type { components } from '@/api/schema';

/** Граф залежностей документів (`GET /api/v1/dependency-graph`, `B179 L4`). */
export type DependencyGraph = components['schemas']['DependencyGraphDto'];

/** Ребро графа з доказами. */
export type DependencyEdge = components['schemas']['DependencyEdgeDto'];

/** Доказ ребра. */
export type DependencyEvidence = components['schemas']['DependencyEvidenceDto'];

/** Згорнуте ребро «документ-джерело → документ-споживач» зі зв'язкою. */
export type TemplateLink = components['schemas']['DependencyTemplateLinkDto'];

/** Зауваження побудови графа. */
export type DependencyDiagnostic = components['schemas']['DependencyDiagnosticDto'];

/**
 * Методологія, через яку споживач читає дані джерела.
 *
 * `direct` — методологія сама читає документ-джерело напряму (`DOCVALUE`); інакше вона читає РЕЗУЛЬТАТИ іншої методології
 * (`via` — її код), яка читає документ-джерело, — транзитивно.
 */
export interface MethodologyVia {
  readonly code: string;
  readonly direct: boolean;
  readonly via: string | null;
  /** Коди формул/скрипта методології, що читають документ-джерело (докази ребра documentReference). */
  readonly formulas: readonly string[];
}

/** Один споживач документа-джерела: звідки читає, як це доведено. */
export interface ReadLink {
  readonly link: TemplateLink;
  readonly sourceCode: string;
  /** Докази читання формулами шаблону (з обмеженням сервера; скільки всього — `formulaTotal`). */
  readonly formulaEvidence: readonly DependencyEvidence[];
  readonly formulaTotal: number;
  readonly methodologies: readonly MethodologyVia[];
}

/**
 * PI-FLOW-B (`D-600`): сутність збору, що пише в таблиці шаблону (ребро `collects`), з джерелом і доказами (мапінги:
 * «таблиця.колонка ← поле», мапи подій).
 */
export interface CollectedFrom {
  readonly entityId: number;
  readonly sourceCode: string;
  readonly entityKind: string | null;
  readonly ownerCode: string | null;
  readonly entityCode: string;
  readonly details: readonly string[];
}

/** Шаблон на рівні графа. */
export interface TemplateView {
  readonly id: number;
  readonly code: string;
  readonly level: number;
  readonly onCycle: boolean;
  /** Коди шаблонів-споживачів, що читають цей шаблон напряму (`DOCVALUE`). */
  readonly consumerCodes: readonly string[];
  readonly reads: readonly ReadLink[];
  /** PI-FLOW-B: сутності збору, що пишуть у таблиці шаблону. */
  readonly collectedFrom: readonly CollectedFrom[];
}

/** Рівень порядку обчислення. */
export interface LevelView {
  readonly level: number;
  readonly templates: readonly TemplateView[];
}

/** Цикл шаблонів кодами. */
export interface CycleView {
  readonly codes: readonly string[];
}

/** Модель екрана «Граф залежностей». */
export interface GraphView {
  readonly levels: readonly LevelView[];
  readonly cycles: readonly CycleView[];
  readonly diagnostics: readonly DependencyDiagnostic[];
  readonly templateCount: number;
  readonly linkCount: number;
  readonly truncated: boolean;
}

/**
 * ✎ hse400-direct-ref P2: «довідник» споживача, що читає документ-джерело напряму, — довідника немає, є функція `DOCVALUE`
 * (те саме написання, що `SourceDocumentForms.Name` сервера).
 */
export const DIRECT_REFERENCE = 'DOCVALUE';

const byCode = (a: { readonly code: string }, b: { readonly code: string }): number =>
  a.code.localeCompare(b.code, 'en', { sensitivity: 'base' });

/**
 * Методології, через які шаблон `consumerId` читає документ-джерело: прямі (читають документ) і транзитивні
 * (читають результати методології, що читає документ). Обхід ребер `documentReference → methodology` і
 * `methodology → methodology` (читання результатів) вшир; доказ прямого читання — коди формул ребра.
 */
function methodologiesInto(
  graph: DependencyGraph,
  methodologyCodes: ReadonlyMap<number, string>,
  link: TemplateLink,
  consumerId: number,
): MethodologyVia[] {
  const direct = new Map<number, string[]>();
  for (const edge of graph.edges) {
    // ✎ hse400-direct-ref P2: методологія читає документ шаблону-джерела напряму (`DOCVALUE`).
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
 * PI-FLOW-B (`D-600`): сутності збору, що пишуть у шаблон, — функція за `templateId`. ✎ fx-low-followups-1312 (огляд #1092 LOW):
 * мапи вузлів і джерел будуються ОДИН раз на граф, а не на кожен шаблон (раніше `buildGraphView` перебирав усі вузли й ребра N разів).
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

/** PI-FLOW-B (`D-600`): сутності збору, що пишуть у шаблон `templateId` (ребра `collects` сутність → шаблон). */
export function collectedInto(graph: DependencyGraph, templateId: number): CollectedFrom[] {
  return collectedIndex(graph)(templateId);
}

/**
 * Модель екрана з відповіді сервера.
 *
 * ⚠ Рівні — рівно ті, що віддав сервер (`TemplateGraphOrder`): клієнт порядку не переобчислює. Шаблон, якого немає в
 * жодному рівні (граф урізано), на екран не потрапляє — урізання показує окремий рядок (`truncated`).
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
              // ✎ hse400-direct-ref P2: докази формул — пряме читання документа (`DOCVALUE`).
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
