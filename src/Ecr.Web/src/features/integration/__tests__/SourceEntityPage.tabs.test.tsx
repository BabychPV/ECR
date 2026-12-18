import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { routes } from '@/app/routes';
import { SourceEntityPage } from '@/features/integration/SourceEntityPage';
import { testTheme } from '@/test/render';

/**
 * Людина (Live): сторінка сутності завжди відкривалась на «Подіях» (зіставлення подій PI → таблиця документа). Сутність,
 * що пише в зовнішній розрахунок чи реєстр, зіставлень подій не має — людина бачила лише «немає зіставлень подій».
 * Тепер «Події» є лише в сутності, що не йде в розрахунок/реєстр (там вони — типова вкладка); інакше — одразу
 * «Читання», а там посилання на «Дані PI» цієї сутності.
 *
 * Мутації: повернути `defaultValue="events"` і безумовну вкладку — тести розрахунку й реєстру падають (вкладка «Події»
 * є й активна); прибрати посилання — падає перевірка `data-source-entity-pi-data`; сховати «Події» для всіх — падає
 * тест сутності документа. Коди — вигадані в тесті.
 */
configure({ asyncUtilTimeout: 10_000 });

const Base = {
  displayName: null,
  entityPath: null,
  lastRun: null,
  oldestGap: null,
  onMissingInSource: 'MarkOrphaned',
  registryDefId: null,
  transport: 'PiSqlClient',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
  ownerEntityId: null,
  keyAttribute: null,
  dataSourceId: 7,
  dataSourceCode: 'CONN-A',
  isActive: true,
} as const;

/** Пише в таблицю документа (не розрахунок і не реєстр). */
const DocumentEntity = { ...Base, id: 21, code: 'Doc_Event_Template', kind: 'EventTemplate' };
/** З неї читає зовнішній розрахунок 501. */
const CalcEntity = { ...Base, id: 22, code: 'Calc_Element', kind: 'Element' };
/** Пише в реєстр 3. */
const RegistryEntity = { ...Base, id: 23, code: 'Registry_View', kind: 'TemplateView', registryDefId: 3 };

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function serve(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (path === '/api/v1/sources') return json([DocumentEntity, CalcEntity, RegistryEntity]);
      if (path === '/api/v1/registries') return json([{ id: 3, code: 'FLARES', nameL10n: { en: 'Flares' } }]);
      if (path === '/api/v1/data-sources') return json([]);
      if (path === '/api/v1/calc-subjects') {
        return json({ canApprove: false, canRun: false, items: [{ id: 501, code: 'FLARE_CALC', methodologyCode: 'GHG-FL-3' }] });
      }
      if (path === '/api/v1/calc-subjects/501/pipeline') return json({ steps: [{ order: 1 }] });
      if (path === '/api/v1/calc-subjects/501/stream') return json({ sourceEntityId: 22 });
      if (path.endsWith('/raw-data/events/maps')) {
        return json({ sourceEntityId: 21, code: 'Doc_Event_Template', displayName: null, maps: [], periods: [] });
      }
      return json(null);
    }),
  );
}

function renderPage(entityId: number): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <SourceEntityPage
            entityId={entityId}
            canManage
            canSchedule={false}
            mayCollect={false}
            collecting={false}
            onCollect={() => undefined}
            onBack={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const tab = (value: string): HTMLElement | null => document.querySelector(`[data-source-entity-tab="${value}"]`);

function expectReadsOnly(entityId: number): void {
  expect(tab('events')).toBeNull();
  expect(document.querySelector('[data-source-entity-events]')).toBeNull();
  expect(tab('reads')?.getAttribute('aria-selected')).toBe('true');
  expect(document.querySelector('[data-source-entity-reads]')).not.toBeNull();
  const link = document.querySelector('[data-source-entity-pi-data]');
  expect(link?.getAttribute('href')).toBe(`${routes.adminPiData.path}?entity=${String(entityId)}`);
  expect(link?.textContent).toContain('sources.entityPage.openPiData');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('сторінка сутності джерела: вкладки «Події» / «Читання»', () => {
  it('сутність зовнішнього розрахунку: «Подій» немає, активні «Читання» з посиланням на «Дані PI»', async () => {
    serve();
    renderPage(22);

    // Ціль «розрахунок» відома лише після завантаження потоків — чекаємо назву розрахунку в ланцюгу.
    await screen.findByText('FLARE_CALC');
    await waitFor(() => expect(tab('events')).toBeNull());
    expectReadsOnly(22);
  });

  it('сутність реєстру: «Подій» немає, активні «Читання» з посиланням на «Дані PI»', async () => {
    serve();
    renderPage(23);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === 'Registry_View');
    expectReadsOnly(23);
  });

  it('сутність, що пише в таблицю документа: «Події» є й типові; «Читання» з посиланням відкриваються кліком', async () => {
    serve();
    renderPage(21);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === 'Doc_Event_Template');
    // Потоки розрахунків довантажились, а ціль лишилась «не розрахунок» — «Події» не зникають.
    await waitFor(() => expect(fetch).toHaveBeenCalledWith(expect.stringContaining('/api/v1/calc-subjects/501/stream'), expect.anything()));
    expect(tab('events')?.getAttribute('aria-selected')).toBe('true');
    expect(document.querySelector('[data-source-entity-events]')).not.toBeNull();

    fireEvent.click(tab('reads') as HTMLElement);
    await waitFor(() => expect(tab('reads')?.getAttribute('aria-selected')).toBe('true'));
    expect(document.querySelector('[data-source-entity-pi-data]')?.getAttribute('href')).toBe(`${routes.adminPiData.path}?entity=21`);
  });
});
