import { describe as suite, it, expect, afterEach, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { describe as report, findViolations } from '@/test/a11y';
import { loadCatalog } from '@/shared/i18n';
import { routes } from '@/app/routes';
import { Catalog, FullAccessPermissions, ScanShell, Themes, createScanClient, settlePage } from '@/test/__tests__/a11yFixtures';
import { DependencyGraphPage } from '../DependencyGraphPage';

/**
 * Accessibility of the "Dependency graph" screen (`B179 L5`) in both themes: the level-based diagram, the source drawer with toggles,
 * the cycle band and the build notes.
 *
 * ⚠ Mutation proof (local): the test catches only what the `findViolations` rule set can. Removing `aria-label` on
 * `SegmentedControl` does NOT go red (radio-button groups are not covered by the rules, the options give the names), and turning off `label`
 * in `Switch` does not go red either (Mantine puts `description` in the same `<label>`); "button without a name" goes red:
 * an empty label of the confirmation button (`ConfirmModal`) is not open here, so there are no real screen mutations, and
 * accessibility is confirmed by vitest role tests (`DependencyGraphPage.test.tsx`: `switch`, `heading`, `alert`).
 */
const graph = {
  revision: 'r1',
  truncated: true,
  nodes: [
    { kind: 'template', id: 1, code: 'HSE400' },
    { kind: 'template', id: 2, code: 'LAND_UI' },
  ],
  edges: [
    {
      kind: 'documentReference', fromKind: 'template', fromId: 1, toKind: 'template', toId: 2, scope: 'month', monthMask: 0, evidenceTotal: 30,
      evidence: [{ source: 'ast', id: 7, versionId: 70, detail: 'T1.CNT' }],
    },
  ],
  templateDependencies: [
    {
      sourceTemplateId: 1, consumerTemplateId: 2, direct: true, scope: 'month', monthMask: 0,
      viaTemplateFormula: true, viaMethodology: false,
    },
  ],
  levels: [
    { level: 0, templateIds: [1] },
    { level: 1, templateIds: [2] },
  ],
  cycles: [{ templateIds: [1, 2] }],
  diagnostics: [{ key: 'astFallback', detail: 'template version 70' }],
};

const source = {
  templateId: 1,
  templateCode: 'HSE400',
  sourceState: 'any',
  policy: 'ConfirmWithReason',
  recalculateDependents: true,
  consumerTemplateCodes: ['LAND_UI'],
  stateChangedAt: null,
};

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'bootstrap',
          language: 'en',
          permissions: FullAccessPermissions,
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }
      if (url.includes('/api/v1/dependency-graph')) return json(graph);
      if (url.includes('/api/v1/document-sources')) return json([source]);

      return new Response('{}', { status: 404, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

suite.each(Themes)('Доступність екрана «Граф залежностей» (%s)', (colorScheme) => {
  /*
   * ✎ P-1208-DEPGRAPH-A (AC-3): the level-based diagram (button nodes, `aria-hidden` arrows, a text list of links) and
   * the open source detail drawer with toggles (`?panel=t-1`) — the same rule set scans both states.
   */
  it.each([
    { name: 'схема', entry: '/admin/dependency-graph', testId: 'dg-node-LAND_UI' },
    { name: 'шторка подробиць джерела', entry: '/admin/dependency-graph?panel=t-1', testId: 'template-HSE400' },
  ])('ФВ-14.16: /admin/dependency-graph ($name) не має порушень critical і serious', async ({ entry, testId }) => {
    mockServer();
    await loadCatalog('en', 'private');
    await loadCatalog('en', 'public');

    const client = createScanClient();
    const route = {
      path: routes.adminDependencyGraph.path,
      entry,
      content: () => screen.findByTestId(testId),
    };
    render(
      <ScanShell colorScheme={colorScheme} client={client} route={route}>
        <DependencyGraphPage />
      </ScanShell>,
    );

    await settlePage(client, route);
    await screen.findByTestId(testId, undefined, { timeout: 10_000 });
    expect(screen.getByTestId('dependency-graph-text-list').textContent).toContain('HSE400');
    const violations = await findViolations(document.body);

    expect(violations, report(violations)).toHaveLength(0);
  });
});
