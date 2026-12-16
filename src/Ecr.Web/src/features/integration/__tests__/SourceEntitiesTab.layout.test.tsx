import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { SourceEntitiesTab } from '@/features/integration/SourceEntitiesTab';
import type { DataSource } from '@/features/integration/dataSourceApi';
import { testTheme } from '@/test/render';

/**
 * ux-sources-panel (людина 16.12, «це вікно … не зручне»): вкладка Entities на сторінці з'єднання — один рядок на
 * сутність, «не прив'язана» пояснено ОДИН раз над таблицею, а не в кожному рядку; назва веде на сторінку сутності,
 * «Feeds» — на картку зовнішнього розрахунку, що читає сутність.
 */
configure({ asyncUtilTimeout: 10_000 });

const Source = { code: 'PI-AIR', id: 7, transport: 'PiSqlClient' } as unknown as DataSource;

const Row = {
  dataSourceCode: 'PI-AIR',
  dataSourceId: 7,
  displayName: null,
  entityPath: null,
  isActive: true,
  keyAttribute: null,
  lastRun: null,
  oldestGap: null,
  onMissingInSource: 'MarkOrphaned',
  registryDefId: null,
  transport: 'PiSqlClient',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
  ownerEntityId: null,
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function serve(entities: unknown[], permissions: string[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (path === '/api/v1/sources') return json(entities);
      if (path === '/api/v1/registries') return json([{ id: 3, code: 'FLARES', nameL10n: { en: 'Flares' } }]);
      if (path === '/api/v1/calc-subjects') {
        return json({ canApprove: false, canRun: false, items: [{ id: 501, code: 'FLARE_CALC', methodologyCode: 'GHG-FL-3' }] });
      }
      if (path === '/api/v1/calc-subjects/501/pipeline') return json({ steps: [{ order: 1 }] });
      if (path === '/api/v1/calc-subjects/501/stream') return json({ sourceEntityId: 22 });
      if (path === '/api/v1/me') {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'me',
        });
      }
      return json(null);
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <SourceEntitiesTab source={Source} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const rowOf = (code: string): HTMLElement =>
  document.querySelector<HTMLElement>(`[data-entity-row="${code}"]`) as HTMLElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SourceEntitiesTab: розкладка сторінки з\'єднання', () => {
  const entities = [
    { ...Row, id: 21, code: 'FLARE_STACKS', displayName: 'Flare stacks', kind: 'ElementTemplate', registryDefId: 3 },
    { ...Row, id: 22, code: 'FLARE_EF', displayName: 'Flaring events', kind: 'EventTemplate', entityPath: '\\\\AF\\Plant\\Flaring' },
    { ...Row, id: 23, code: 'BH2', displayName: 'Boiler house 2', kind: 'Element' },
  ];

  it('«не прив\'язана» — один раз над таблицею, у рядках її немає', async () => {
    serve(entities, ['Integration.View', 'Integration.Manage', 'Calculation.View']);
    show();

    await waitFor(() => expect(rowOf('BH2')).not.toBeNull());
    expect(document.querySelectorAll('[data-entities-unbound-note]')).toHaveLength(1);
    expect(document.querySelectorAll('[data-entity-registry-note]')).toHaveLength(0);
    // Причина «спершу прив'яжіть довідник» — не текстом у кожному рядку, а прочерком із підказкою.
    expect(screen.queryAllByText(/piflow\.missingPolicyUnbound/).filter((node) => node.closest('tbody') !== null)).toHaveLength(0);
    expect(rowOf('BH2').querySelector('[data-entity-missing-unbound="BH2"]')?.getAttribute('title')).toContain('piflow.missingPolicyUnbound');
  });

  it('усі прив\'язані — пояснення немає зовсім', async () => {
    serve([entities[0]], ['Integration.View', 'Integration.Manage']);
    show();

    await waitFor(() => expect(rowOf('FLARE_STACKS')).not.toBeNull());
    expect(document.querySelector('[data-entities-unbound-note]')).toBeNull();
  });

  it('назва — посилання на сторінку сутності, шлях у PI — у підказці; код поруч', async () => {
    serve(entities, ['Integration.View', 'Integration.Manage']);
    show();

    await waitFor(() => expect(rowOf('FLARE_EF')).not.toBeNull());
    const link = rowOf('FLARE_EF').querySelector<HTMLAnchorElement>('[data-entity-open="FLARE_EF"]');
    expect(link?.getAttribute('href')).toBe('/?entity=22');
    expect(link?.getAttribute('title')).toBe('\\\\AF\\Plant\\Flaring');
    expect(rowOf('FLARE_EF').textContent).toContain('FLARE_EF');
  });

  it('«Feeds»: розрахунок, що читає сутність, — посилання на його картку з методологією', async () => {
    serve(entities, ['Integration.View', 'Integration.Manage', 'Calculation.View']);
    show();

    const open = await waitFor(() => {
      const node = rowOf('FLARE_EF')?.querySelector<HTMLAnchorElement>('[data-entity-feeds-open="FLARE_CALC"]');
      expect(node).toBeTruthy();
      return node as HTMLAnchorElement;
    });
    expect(open.getAttribute('href')).toBe('/admin/external-calculations?panel=subject-501');
    expect(rowOf('FLARE_EF').textContent).toContain('GHG-FL-3');
    // Сутність, яку не читає жоден розрахунок, — прочерк.
    expect(rowOf('BH2').querySelector('[data-entity-feeds]')?.getAttribute('data-entity-feeds')).toBe('');
  });

  it('без Calculation.View — назва розрахунку текстом, без посилання на сторінку, куди немає доступу', async () => {
    serve(entities, ['Integration.View', 'Integration.Manage']);
    show();

    await waitFor(() => expect(rowOf('FLARE_EF')?.textContent).toContain('FLARE_CALC'));
    expect(document.querySelector('[data-entity-feeds-open]')).toBeNull();
  });
});
