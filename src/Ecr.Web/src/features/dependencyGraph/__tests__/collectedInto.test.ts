import { describe, expect, it } from 'vitest';
import { buildGraphView, collectedInto, type DependencyGraph } from '@/features/dependencyGraph/graphView';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';

/**
 * PI-FLOW-B (`D-600`): `collects` edges "source → collection entity → template" become the template's "Collected from sources" block —
 * with the source code, the entity's kind and owner, and mapping evidence.
 *
 * ⚠ Mutation: in `collectedInto` remove the filter `e.toId === templateId` — the "only its own template" test is red; do not take
 * the source from the edge `source → sourceEntity` — the first test is red.
 */
function world(): DependencyGraph {
  return {
    revision: 'r1',
    truncated: false,
    nodes: [
      { kind: 'template', id: 1, code: 'HSE400' },
      { kind: 'template', id: 2, code: 'LAND' },
      { kind: 'source', id: 7, code: 'PI_AIR' },
      { kind: 'sourceEntity', id: 70, code: 'Volume', entityKind: 'TemplateAttribute', ownerCode: 'Flare_T' },
      { kind: 'sourceEntity', id: 71, code: '0001', entityKind: 'Element', ownerCode: null },
    ],
    edges: [
      { kind: 'collects', fromKind: 'source', fromId: 7, toKind: 'sourceEntity', toId: 70, scope: 'all', monthMask: 0, evidence: [], evidenceTotal: 1 },
      { kind: 'collects', fromKind: 'source', fromId: 7, toKind: 'sourceEntity', toId: 71, scope: 'all', monthMask: 0, evidence: [], evidenceTotal: 1 },
      {
        kind: 'collects', fromKind: 'sourceEntity', fromId: 70, toKind: 'template', toId: 1, scope: 'all', monthMask: 0, evidenceTotal: 1,
        evidence: [{ source: 'entityFieldMap', id: 5, versionId: null, detail: 'T.VOL ← Value' }],
      },
      { kind: 'collects', fromKind: 'sourceEntity', fromId: 71, toKind: 'template', toId: 2, scope: 'all', monthMask: 0, evidence: [], evidenceTotal: 1 },
    ],
    templateDependencies: [],
    levels: [{ level: 0, templateIds: [1, 2] }],
    cycles: [],
    diagnostics: [],
  };
}

describe('PI-FLOW-B: збір у графі', () => {
  it('шаблон знає сутність, її джерело, вид, власника й докази мапінгу', () => {
    expect(collectedInto(world(), 1)).toEqual([
      { entityId: 70, sourceCode: 'PI_AIR', entityKind: 'TemplateAttribute', ownerCode: 'Flare_T', entityCode: 'Volume', details: ['T.VOL ← Value'] },
    ]);
  });

  it('лише свій шаблон і модель екрана несе блок', () => {
    const view = buildGraphView(world());
    const land = view.levels[0]?.templates.find((tpl) => tpl.code === 'LAND');
    expect(land?.collectedFrom.map((c) => c.entityId)).toEqual([71]);
  });

  // fx-low-followups-1312 (review #1092 LOW): collection maps — once per graph, not per template.
  // Mutation: return `collectedInto(graph, id)` into `buildGraphView` — the `nodes` read counter grows with the number of templates.
  it('buildGraphView будує мапи збору один раз, хоч би скільки шаблонів', () => {
    const base = world();
    const templateIds = Array.from({ length: 30 }, (_, i) => 100 + i);
    let nodeReads = 0;
    const counting: DependencyGraph = {
      ...base,
      get nodes() {
        nodeReads += 1;
        return [...base.nodes, ...templateIds.map((id) => ({ kind: 'template' as const, id, code: `T${String(id)}` }))];
      },
      levels: [{ level: 0, templateIds: [1, 2, ...templateIds] }],
    };

    const view = buildGraphView(counting);

    expect(view.templateCount).toBe(32);
    expect(nodeReads).toBeLessThanOrEqual(3);
    expect(view.levels[0]?.templates.find((tpl) => tpl.code === 'HSE400')?.collectedFrom.map((c) => c.entityId)).toEqual([70]);
  });

  it('підпис сутності — «вид · власник › код», без власника — «вид · код»', () => {
    expect(sourceEntityLabel('TemplateAttribute', 'Flare_T', 'Volume')).toMatch(/ · Flare_T › Volume$/);
    expect(sourceEntityLabel('Element', null, '0001')).toMatch(/ · 0001$/);
    expect(sourceEntityLabel('Element', null, '0001')).not.toContain('›');
  });
});
