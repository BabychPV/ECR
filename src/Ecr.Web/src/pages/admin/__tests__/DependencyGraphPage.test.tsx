import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DependencyGraphPage, monthsOfMask } from '@/pages/admin/DependencyGraphPage';
import { largeGraph, largeSources, LargeLinkCount } from '@/features/dependencyGraph/__fixtures__/largeGraph';
import { buildDiagramModel } from '@/features/dependencyGraph/diagramModel';
import { buildGraphView } from '@/features/dependencyGraph/graphView';

const notify = vi.hoisted(() => ({ showDone: vi.fn(), showApiError: vi.fn() }));
vi.mock('@/shared/ui/notify', () => notify);

/**
 * `B179 L5`: the "Dependency graph" screen — levels with evidence, cycles, source link toggles (gate state, "read from
 * the document", "recalculate dependents") via confirmation, the states "error / empty / no permission".
 *
 * ✎ P-1208-DEPGRAPH-A (mockup A): levels are diagram columns, templates are button nodes, links are arrows; details and
 * toggles are in the right drawer (click on a node or arrow). Endpoints and PUT bodies are the same.
 *
 * Texts are marked keys (`⟦key⟧`): the catalog is empty in tests.
 */
const graph = {
  revision: 'r1',
  truncated: false,
  nodes: [
    { kind: 'template', id: 1, code: 'HSE400' },
    { kind: 'template', id: 2, code: 'LAND' },
  ],
  edges: [
    {
      kind: 'documentReference', fromKind: 'template', fromId: 1, toKind: 'template', toId: 2, scope: 'month', monthMask: 0, evidenceTotal: 1,
      evidence: [{ source: 'ast', id: 7, versionId: 70, detail: 'LAND_T1/CNT: DOCVALUE(HSE400, FG_Internal, Density20)' }],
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
  cycles: [],
  diagnostics: [],
};

const source = {
  templateId: 1,
  templateCode: 'HSE400',
  sourceState: 'any',
  policy: 'ConfirmWithReason',
  recalculateDependents: true,
  consumerTemplateCodes: ['LAND'],
  stateChangedAt: null,
};

interface Served {
  readonly puts: { url: string; body: unknown }[];
}

function serve(options: { graph?: unknown; graphStatus?: number; sources?: unknown[]; templates?: unknown[] } = {}): Served {
  const served: Served = { puts: [] };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json' },
        });

      if (init?.method === 'PUT') {
        served.puts.push({ url, body: JSON.parse(String(init.body)) });

        return Promise.resolve(json({ source, changed: true, queuedYears: [], failedYears: [] }));
      }

      if (url.includes('/api/v1/dependency-graph')) {
        const status = options.graphStatus ?? 200;

        return Promise.resolve(
          status === 200
            ? json(options.graph ?? graph)
            : json({ title: 'x', status, detail: 'x', errorCode: 'ECR-AUTH-0403', correlationId: 'c1' }, status),
        );
      }

      // B-15: template names are a separate list (does not block the screen); without it — codes.
      if (url.includes('/api/v1/templates')) {
        return Promise.resolve(json({ items: options.templates ?? [], nextCursor: null, totalCount: null }));
      }

      return Promise.resolve(json(options.sources ?? [source]));
    }),
  );

  return served;
}

function show(entry = '/admin/dependency-graph'): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <DependencyGraphPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Open the template details by clicking a diagram node. */
async function openNode(user: ReturnType<typeof userEvent.setup>, code: string): Promise<HTMLElement> {
  await user.click(await screen.findByTestId(`dg-node-${code}`));

  return screen.findByTestId(`template-${code}`);
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

describe('B179 L5: екран «Граф залежностей»', () => {
  it('AC-0: колонки рівнів, вузли з пігулками, стрілка HSE400 → LAND; перемикачів на схемі немає', async () => {
    serve();
    show();

    expect(await screen.findByRole('heading', { level: 2, name: /⟦dependencyGraph\.level \(level=1\)⟧/ })).toBeDefined();
    expect(screen.getByRole('heading', { level: 2, name: /⟦dependencyGraph\.level \(level=2\)⟧/ })).toBeDefined();
    expect(screen.getByText('⟦dependencyGraph.level.calculatedFirst⟧')).toBeDefined();
    expect(screen.getByText('⟦dependencyGraph.level.after (level=1)⟧')).toBeDefined();

    const source = screen.getByTestId('dg-node-HSE400');
    expect(within(source).getByText('⟦dependencyGraph.pill.source⟧')).toBeDefined();
    expect(within(source).getByText('⟦dependencyGraph.state.any⟧')).toBeDefined();
    expect(within(source).getByText('⟦dependencyGraph.pill.autoRecalcOn⟧')).toBeDefined();

    const consumer = screen.getByTestId('dg-node-LAND');
    expect(within(consumer).getByText('⟦dependencyGraph.scope.month⟧')).toBeDefined();
    expect(within(consumer).getByText('⟦dependencyGraph.pill.formulas⟧')).toBeDefined();
    expect(within(consumer).queryByText('⟦dependencyGraph.pill.methodologies⟧')).toBeNull();

    expect(screen.getByTestId('dg-link-1-2')).toBeDefined();
    // Toggles are only in the details, not on the diagram.
    expect(screen.queryByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ })).toBeNull();
    // Text alternative for the screen reader.
    expect(screen.getByTestId('dependency-graph-text-list').textContent).toContain('⟦dependencyGraph.textList.item');
  });

  it('AC-1: клік по вузлу — шторка з джерелом, споживачами й доказами; Esc закриває', async () => {
    serve();
    show();
    const user = userEvent.setup();

    const details = await openNode(user, 'LAND');
    expect(within(details).getByText(/⟦dependencyGraph.reads.from/)).toBeDefined();
    // T-25: the evidence has table/column codes and the formula, not service ids.
    expect(within(details).getByText(/· LAND_T1\/CNT: DOCVALUE\(HSE400, FG_Internal, Density20\)$/)).toBeDefined();
    expect(within(details).queryByText(/table \d+ column \d+/)).toBeNull();

    const sourceDetails = await openNode(user, 'HSE400');
    expect(within(sourceDetails).getByText(/⟦dependencyGraph.source.consumers/)).toBeDefined();
    expect(within(sourceDetails).getByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ })).toBeDefined();

    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByTestId('template-HSE400')).toBeNull());
  });

  it('AC-1: клік по стрілці — подробиці зв’язку з розгорнутим «Чим доведено» і перемикачами джерела', async () => {
    serve();
    show();
    const user = userEvent.setup();

    const edge = await screen.findByTestId('dg-link-1-2');
    await user.click(edge.querySelector('.ecr-dg-edge-hit') as Element);

    const details = await screen.findByTestId('link-1-2');
    expect((details.querySelector('details') as HTMLDetailsElement).open).toBe(true);
    expect(within(details).getByText(/DOCVALUE\(HSE400/)).toBeDefined();
    expect(within(details).getByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ })).toBeDefined();
  });

  it('AC-3: Tab доходить до вузла, Enter відкриває подробиці', async () => {
    serve();
    show();
    const user = userEvent.setup();

    const node = await screen.findByTestId('dg-node-HSE400');
    for (let i = 0; i < 10 && document.activeElement !== node; i += 1) await user.tab();
    expect(document.activeElement).toBe(node);

    await user.keyboard('{Enter}');
    expect(await screen.findByTestId('template-HSE400')).toBeDefined();
  });

  it('AC-2: наведення на вузол підсвічує його шлях', async () => {
    serve({
      graph: {
        ...graph,
        nodes: [...graph.nodes, { kind: 'template', id: 3, code: 'OTHER' }],
        levels: [{ level: 0, templateIds: [1, 3] }, { level: 1, templateIds: [2] }],
        templateDependencies: [
          ...graph.templateDependencies,
          { ...graph.templateDependencies[0], sourceTemplateId: 3, consumerTemplateId: 2 },
        ],
      },
    });
    show();
    const user = userEvent.setup();

    await user.hover(await screen.findByTestId('dg-node-HSE400'));
    expect(screen.getByTestId('dg-link-1-2').getAttribute('data-active')).toBe('true');
    expect(screen.getByTestId('dg-link-3-2').getAttribute('data-dim')).toBe('true');
    expect(screen.getByTestId('dg-node-LAND').getAttribute('data-dim')).toBe('false');
    expect(screen.getByTestId('dg-node-OTHER').getAttribute('data-dim')).toBe('true');

    await user.unhover(screen.getByTestId('dg-node-HSE400'));
    expect(screen.getByTestId('dg-node-OTHER').getAttribute('data-dim')).toBe('false');
  });

  it('AC-2: пошук виділяє знайдені вузли й показує лічильник', async () => {
    serve();
    show();
    const user = userEvent.setup();

    await user.type(await screen.findByRole('textbox', { name: '⟦dependencyGraph.search.label⟧' }), 'land');
    expect(await screen.findByText('⟦dependencyGraph.search.found (count=1)⟧', undefined, { timeout: 2000 })).toBeDefined();
    expect(screen.getByTestId('dg-node-LAND').getAttribute('data-match')).toBe('true');
    expect(screen.getByTestId('dg-node-HSE400').getAttribute('data-dim')).toBe('true');
  });

  // B-15. Mutation: remove `NamesContext.Provider` or `names.get(...)` — the node is just a code again.
  it('шаблони — назвами (код поруч), без назви — код; у «читає з» — «Назва (КОД)»', async () => {
    serve({ templates: [{ id: 1, code: 'HSE400', nameL10n: { values: { en: 'Air emissions' } } }] });
    show();
    const user = userEvent.setup();

    const source = await screen.findByTestId('dg-node-HSE400');
    await waitFor(() => expect(within(source).getByText('Air emissions')).toBeDefined());
    expect(within(source).getByText('HSE400')).toBeDefined();
    // LAND has no name — stays a code.
    expect(within(screen.getByTestId('dg-node-LAND')).getAllByText('LAND').length).toBeGreaterThan(0);
    const details = await openNode(user, 'LAND');
    expect(within(details).getByText(/Air emissions \(HSE400\)/)).toBeDefined();
  });

  it('жодного зв’язку — пояснення і компактна група «Без зв’язків»; «Лише зі зв’язками» її ховає', async () => {
    serve({
      graph: { ...graph, edges: [], templateDependencies: [], levels: [{ level: 0, templateIds: [1, 2] }] },
      sources: [],
    });
    show();
    const user = userEvent.setup();

    expect(await screen.findByTestId('dependency-graph-no-links')).toBeDefined();
    const group = screen.getByTestId('dependency-graph-unlinked');
    expect(within(group).getByTestId('dg-node-HSE400')).toBeDefined();
    expect(within(group).getByTestId('dg-node-LAND')).toBeDefined();
    expect(screen.queryByTestId('dependency-diagram')).toBeNull();

    await user.click(screen.getByRole('switch', { name: '⟦dependencyGraph.onlyLinked⟧' }));
    expect(screen.queryByTestId('dependency-graph-unlinked')).toBeNull();
  });

  it('вимкнення «перераховувати залежних» — підтвердження, потім PUT /flags лише з цим бітом', async () => {
    const served = serve();
    show();
    const user = userEvent.setup();

    const details = await openNode(user, 'HSE400');
    await user.click(within(details).getByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ }));

    // Confirmation with the consequence, PUT has not gone out yet.
    expect(await screen.findByText('⟦dependencyGraph.confirm.recalcOff⟧')).toBeDefined();
    expect(served.puts).toHaveLength(0);

    await user.click(screen.getByRole('button', { name: '⟦dependencyGraph.confirm.verb⟧' }));

    await waitFor(() => expect(served.puts).toHaveLength(1));
    expect(served.puts[0]).toEqual({
      url: '/api/v1/document-sources/1/flags',
      body: { recalculateDependents: false },
    });
    await waitFor(() => expect(notify.showDone).toHaveBeenCalledWith('⟦dependencyGraph.saved⟧'));
  });

  it('скасування підтвердження нічого не надсилає; шторка лишається відкритою', async () => {
    const served = serve();
    show();
    const user = userEvent.setup();

    const details = await openNode(user, 'HSE400');
    await user.click(within(details).getByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ }));
    expect(await screen.findByText('⟦dependencyGraph.confirm.recalcOff⟧')).toBeDefined();

    await user.click(screen.getByRole('button', { name: '⟦common.cancel⟧' }));

    await waitFor(() => expect(screen.queryByText('⟦dependencyGraph.confirm.recalcOff⟧')).toBeNull());
    expect(served.puts).toHaveLength(0);
    expect(screen.getByTestId('template-HSE400')).toBeDefined();
  });

  it('F13: перемикач «перераховувати залежних» вимкнено — вмикає, PUT /flags із true', async () => {
    const served = serve({ sources: [{ ...source, recalculateDependents: false }] });
    show();
    const user = userEvent.setup();

    expect(within(await screen.findByTestId('dg-node-HSE400')).getByText('⟦dependencyGraph.pill.autoRecalcOff⟧')).toBeDefined();
    const details = await openNode(user, 'HSE400');
    const sw = within(details).getByRole('switch', { name: /dependencyGraph.flag.recalculateDependents/ });
    expect((sw as HTMLInputElement).checked).toBe(false);
    await user.click(sw);
    expect(await screen.findByText('⟦dependencyGraph.confirm.recalcOn⟧')).toBeDefined();
    await user.click(screen.getByRole('button', { name: '⟦dependencyGraph.confirm.verb⟧' }));
    await waitFor(() => expect(served.puts).toHaveLength(1));
    expect(served.puts[0]).toEqual({ url: '/api/v1/document-sources/1/flags', body: { recalculateDependents: true } });
  });

  it('стан-ворота «лише затверджені» — PUT /source-state з approvedOnly', async () => {
    const served = serve();
    show();
    const user = userEvent.setup();

    const details = await openNode(user, 'HSE400');
    await user.click(within(details).getByText('⟦dependencyGraph.state.approvedOnly⟧'));
    expect(await screen.findByText('⟦dependencyGraph.confirm.approvedOnly⟧')).toBeDefined();
    await user.click(screen.getByRole('button', { name: '⟦dependencyGraph.confirm.verb⟧' }));

    await waitFor(() => expect(served.puts).toHaveLength(1));
    expect(served.puts[0]).toEqual({
      url: '/api/v1/document-sources/1/source-state',
      body: { sourceState: 'approvedOnly' },
    });
  });

  it('цикл і зауваження показуються смугою й переліком; урізання — окремою смугою', async () => {
    serve({
      graph: {
        ...graph,
        truncated: true,
        cycles: [{ templateIds: [1, 2] }],
        diagnostics: [{ key: 'astFallback', detail: 'template version 7' }],
      },
    });
    show();

    expect(await screen.findByText('⟦dependencyGraph.cycles.title⟧')).toBeDefined();
    expect(screen.getByText('HSE400 ⇄ LAND')).toBeDefined();
    expect(screen.getByTestId('dependency-graph-truncated')).toBeDefined();
    expect(screen.getByTestId('dependency-graph-diagnostics').textContent).toContain('template version 7');
    expect(screen.getAllByText('⟦dependencyGraph.onCycle⟧').length).toBe(2);
  });

  it('AC-2: 40 шаблонів / 60 зв’язків — усі вузли на схемі або в групі, кожна стрілка намальована', async () => {
    serve({ graph: largeGraph, sources: [...largeSources] });
    const started = performance.now();
    show();

    const diagram = await screen.findByTestId('dependency-diagram');
    const elapsed = performance.now() - started;
    const model = buildDiagramModel(buildGraphView(largeGraph));
    expect(diagram.querySelectorAll('.ecr-dg-node')).toHaveLength(model.linked.length);
    expect(diagram.querySelectorAll('.ecr-dg-edge')).toHaveLength(LargeLinkCount);
    expect(within(screen.getByTestId('dependency-graph-unlinked')).getAllByRole('button')).toHaveLength(model.unlinked.length);
    // jsdom is several times slower than a browser; the limit here is a safeguard against quadratic regressions, the browser measurement is in the report.
    expect(elapsed).toBeLessThan(5000);
  });

  it('порожній граф — порожній стан із поясненням, без рівнів', async () => {
    serve({ graph: { ...graph, nodes: [], edges: [], templateDependencies: [], levels: [] } });
    show();

    expect(await screen.findByText('⟦dependencyGraph.empty.title⟧')).toBeDefined();
    expect(screen.getByText('⟦dependencyGraph.empty.hint⟧')).toBeDefined();
    expect(screen.queryByRole('heading', { name: /dependencyGraph.level/ })).toBeNull();
  });

  it('403 — окремий стан «немає права», перемикачів немає', async () => {
    serve({ graphStatus: 403 });
    show();

    await waitFor(() => expect(screen.queryByRole('switch')).toBeNull());
    expect(await screen.findByRole('alert')).toBeDefined();
    expect(document.body.textContent).toContain('ECR-AUTH-0403');
    // Retrying the request will not grant the permission: there is no retry button (unlike a 500 failure).
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('відмова сервера 500 — помилка з кнопкою повтору, а не порожній екран', async () => {
    serve({ graphStatus: 500 });
    show();

    expect(await screen.findByRole('alert')).toBeDefined();
    expect(screen.queryByRole('switch')).toBeNull();
    expect(screen.getByRole('button')).toBeDefined();
  });
});

describe('monthsOfMask', () => {
  it('біти 1…12 → перелік місяців', () => {
    expect(monthsOfMask(0)).toBe('');
    expect(monthsOfMask((1 << 1) | (1 << 10))).toBe('1, 10');
  });
});
