import type { DocumentSource } from '../api';
import type { DependencyGraph } from '../graphView';

/**
 * Масштабна схема для перевірки розкладки (P-1208-DEPGRAPH-A, AC-2): 40 шаблонів, 60 зв'язків, 5 рівнів, кілька
 * шаблонів без зв'язків і зв'язки через 2–3 рівні (проміжні точки). Детермінована: генератор із фіксованим зерном.
 *
 * ⚠ Рівні рахуються тут так само, як на сервері (`TemplateGraphOrder`): рівень споживача = 1 + найбільший рівень його
 * джерел. Генератор будує зв'язки лише «вниз» за наперед заданими рівнями, тож цей інваріант виконано.
 */
export const LargeTemplateCount = 40;
export const LargeLinkCount = 60;

/** Розподіл шаблонів за рівнями: 14 / 11 / 8 / 5 / 2 = 40. */
const PerLevel = [14, 11, 8, 5, 2] as const;

/** Перші `Unlinked` шаблонів рівня 0 — без жодного зв'язку (компактна група). */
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

  // Кожен шаблон рівня L > 0 читає щонайменше одне джерело рівня L − 1 (інакше він не був би на рівні L).
  for (let level = 1; level < PerLevel.length; level += 1) {
    const below = level === 1 ? linkable0 : (ids[level - 1] as number[]);
    for (const consumer of ids[level] as number[]) add(pick(below), consumer, level);
  }

  // Решта до 60: другі джерела з будь-якого нижчого рівня (зокрема через 2–3 рівні).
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

/** Граф 40/60 у формі відповіді `GET /api/v1/dependency-graph`. */
export const largeGraph: DependencyGraph = built.graph;

/** Джерела прямого посилання для частини шаблонів-джерел (`GET /api/v1/document-sources`). */
export const largeSources: readonly DocumentSource[] = built.sources;
