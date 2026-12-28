import type { Page } from '@playwright/test';

/** Invented templates and one link for the pictures of the dependency graph in the guide: only reading answers are replaced, the stand is not changed. */
const Source = 900_101;
const Consumer = 900_102;

const template = (id: number, code: string): Record<string, unknown> => ({ kind: 'template', id, code });
const proof = (id: number, column: string): Record<string, unknown> => ({
  source: 'ast', id, versionId: 1, detail: `FUEL_GAS/${column}: DOCVALUE("HSE400")`,
});

export const GuideGraphPanel = `l-${String(Source)}-${String(Consumer)}`;

export async function serveGuideGraph(page: Page): Promise<void> {
  const graph = {
    revision: 'guide', truncated: false, cycles: [], diagnostics: [],
    nodes: [template(Source, 'HSE400'), template(Consumer, 'LAND_UI'), template(900_103, 'HSE401'), template(900_104, 'TEST_FORM')],
    levels: [{ level: 0, templateIds: [Source, 900_103, 900_104] }, { level: 1, templateIds: [Consumer] }],
    edges: [{
      kind: 'documentReference', fromKind: 'template', fromId: Source, toKind: 'template', toId: Consumer, scope: 'month', monthMask: 0,
      evidenceTotal: 3, evidence: [proof(1, 'METHANE'), proof(2, 'ETHANE'), proof(3, 'HEATING_VALUE')],
    }],
    templateDependencies: [{
      sourceTemplateId: Source, consumerTemplateId: Consumer, direct: true, scope: 'month', monthMask: 0, viaTemplateFormula: true, viaMethodology: false,
    }],
  };
  const sources = [{
    templateId: Source, templateCode: 'HSE400', sourceState: 'approvedOnly', policy: 'ConfirmWithReason', recalculateDependents: true,
    consumerTemplateCodes: ['LAND_UI'], stateChangedAt: null,
  }];

  await page.route(/\/api\/v1\/dependency-graph(\?|$)/, (route) => route.fulfill({ json: graph }));
  await page.route(/\/api\/v1\/document-sources(\?|$)/, (route) => route.fulfill({ json: sources }));
}
