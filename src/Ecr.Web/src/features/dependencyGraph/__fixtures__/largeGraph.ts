import type { DocumentSource } from '../api';
import type { DependencyGraph } from '../graphView';

/**
 * A large diagram for checking the layout (P-1208-DEPGRAPH-A, AC-2): 40 templates, 60 links, 5 levels, several
 * templates without links and links across 2–3 levels (waypoints). Deterministic: a generator with a fixed seed.
 *
 * ⚠ Levels are computed here the same way as on the server (`TemplateGraphOrder`): the consumer's level = 1 + the highest level of its
 * sources. The generator builds links only "downward" by predefined levels, so this invariant holds.
 */
export const LargeTemplateCount = 40;
export const LargeLinkCount = 60;

/** Distribution of templates by level: 14 / 11 / 8 / 5 / 2 = 40. */
const PerLevel = [14, 11, 8, 5, 2] as const;

/** The first `Unlinked` templates of level 0 have no link at all (the compact group). */
const Unlinked = 4;

function rng(seed: number): () => number {
  let state = seed >>> 0;

  return () => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;

    return state / 2 ** 32;
  };
}

interface Built {
  readonly graph: DependencyGraph;
  readonly sources: DocumentSource[];
}

function build(): Built {
  const random = rng(20261208);
  const ids: number[][] = [];
  let next = 100;
  for (const count of PerLevel) {
    ids.push(Array.from({ length: count }, () => (next += 1)));
  }

  const code = (id: number): string => `T${String(id).padStart(3, '0')}`;
  const pairs = new Set<string>();
  const links: { source: number; consumer: number; level: number }[] = [];
  const add = (source: number, consumer: number, level: number): void => {
    const key = `${String(source)}-${String(consumer)}`;
    if (pairs.has(key) || links.length >= LargeLinkCount) return;
    pairs.add(key);
    links.push({ source, consumer, level });
  };
  const pick = <T,>(list: readonly T[]): T => list[Math.floor(random() * list.length)] as T;
  const linkable0 = (ids[0] as number[]).slice(Unlinked);

  // Each template of level L > 0 reads at least one source of level L − 1 (otherwise it would not be at level L).
  for (let level = 1; level < PerLevel.length; level += 1) {
    const below = level === 1 ? linkable0 : (ids[level - 1] as number[]);
    for (const consumer of ids[level] as number[]) add(pick(below), consumer, level);
  }

  // The rest up to 60: second sources from any lower level (including across 2–3 levels).
  while (links.length < LargeLinkCount) {
    const level = 1 + Math.floor(random() * (PerLevel.length - 1));
    const from = Math.floor(random() * level);
    const pool = from === 0 ? linkable0 : (ids[from] as number[]);
    add(pick(pool), pick(ids[level] as number[]), level);
  }

  const all = ids.flat();
  const sourceIds = [...new Set(links.map((l) => l.source))].sort((a, b) => a - b);

  const graph: DependencyGraph = {
    revision: 'fixture-40-60',
    truncated: false,
    nodes: all.map((id) => ({ kind: 'template', id, code: code(id) })),
    edges: links.map((l, index) => ({
      kind: 'documentReference',
      fromKind: 'template',
      fromId: l.source,
      toKind: 'template',
      toId: l.consumer,
      scope: index % 3 === 0 ? 'year' : 'month',
      monthMask: 0,
      evidenceTotal: 1,
      evidence: [{ source: 'ast', id: index + 1, versionId: 1000 + index, detail: `${code(l.consumer)}_T1/C1: DOCVALUE(${code(l.source)})` }],
    })),
    templateDependencies: links.map((l, index) => ({
      sourceTemplateId: l.source,
      consumerTemplateId: l.consumer,
      direct: true,
      scope: index % 3 === 0 ? 'year' : 'month',
      monthMask: 0,
      viaTemplateFormula: index % 5 !== 0,
      viaMethodology: index % 5 === 0 || index % 7 === 0,
    })),
    levels: ids.map((templateIds, level) => ({ level, templateIds })),
    cycles: [],
    diagnostics: [],
  } as DependencyGraph;

  const sources: DocumentSource[] = sourceIds.filter((_, i) => i % 2 === 0).map((id, i) => ({
    templateId: id,
    templateCode: code(id),
    sourceState: i % 3 === 0 ? 'approvedOnly' : 'any',
    policy: 'ConfirmWithReason',
    recalculateDependents: i % 4 !== 1,
    consumerTemplateCodes: links.filter((l) => l.source === id).map((l) => code(l.consumer)),
    stateChangedAt: null,
  })) as DocumentSource[];

  return { graph, sources };
}

const built = build();

/** A 40/60 graph in the shape of the `GET /api/v1/dependency-graph` response. */
export const largeGraph: DependencyGraph = built.graph;

/** Direct-reference sources for some of the source templates (`GET /api/v1/document-sources`). */
export const largeSources: readonly DocumentSource[] = built.sources;
