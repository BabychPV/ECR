import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { routes } from '@/app/routes';
import type { SourceEntityStatus } from '@/api/types';
import { SourceEntityPage } from '@/features/integration/SourceEntityPage';
import { testTheme } from '@/test/render';

/**
 * Людина (Live): сторінка сутності завжди відкривалась на «Подіях» (зіставлення подій PI → таблиця документа). Сутність,
 * що пише в зовнішній розрахунок чи реєстр, зіставлень подій не має — людина бачила лише «немає зіставлень подій».
 * Тепер «Події» є лише в сутності, що не йде в розрахунок/реєстр (там вони — типова вкладка); інакше — одразу
 * «Історія читання», а посилання на «Дані PI» цієї сутності — у меню «More actions» (F294).
 *
 * Мутації: безумовна вкладка «Події» — тести розрахунку й реєстру падають (вкладка є й активна); прибрати посилання —
 * падає перевірка `data-source-entity-pi-data`; сховати «Події» для всіх — падає тест сутності документа. Коди — вигадані.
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
  gapOverDays: null,
  target: null,
} as const;

/** Пише в таблицю документа (не розрахунок і не реєстр). */
const DocumentEntity = { ...Base, id: 21, code: 'Doc_Event_Template', kind: 'EventTemplate' };
/** Інша сутність документа (не розрахунок і не реєстр): AC-U — те саме правило на іншій сутності. */
const SecondDocumentEntity = { ...Base, id: 24, code: 'Other_Event_Template', kind: 'EventTemplate' };
/** З неї читає зовнішній розрахунок 501. */
const CalcEntity = { ...Base, id: 22, code: 'Calc_Element', kind: 'Element', target: { kind: 'Calculation', id: 501, code: 'FLARE_CALC', nameL10n: null, methodologyId: 9, methodologyCode: 'GHG-FL-3' } };
/** Пише в реєстр 3. */
const RegistryEntity = { ...Base, id: 23, code: 'Registry_View', kind: 'TemplateView', registryDefId: 3, target: { kind: 'Registry', id: 3, code: 'FLARES', nameL10n: { values: { en: 'Flares' } }, methodologyId: null, methodologyCode: null } };
const All = [DocumentEntity, CalcEntity, RegistryEntity, SecondDocumentEntity] as unknown as SourceEntityStatus[];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/** Зіставлення подій по сутностях: ключ — id сутності; немає ключа — зіставлень немає. */
function serve(mapsByEntity: Readonly<Record<number, number>> = { 21: 1 }): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (path === '/api/v1/sources') return json([DocumentEntity, CalcEntity, RegistryEntity, SecondDocumentEntity]);
      if (path === '/api/v1/registries') return json([{ id: 3, code: 'FLARES', nameL10n: { en: 'Flares' } }]);
      if (path === '/api/v1/data-sources') return json([]);
      const mapsOf = /\/api\/v1\/sources\/(\d+)\/raw-data\/events\/maps$/.exec(path);
      if (mapsOf !== null) {
        const id = Number(mapsOf[1]);
        const maps = Array.from({ length: mapsByEntity[id] ?? 0 }, (_, index) => ({ mapId: 900 + index, code: `MAP_${String(index)}` }));
        return json({ sourceEntityId: id, code: 'X', displayName: null, maps, periods: [] });
      }
      // Панель «Події» (коли вона показана) читає ще й події та видалення — порожні відповіді.
      if (path.includes('/raw-data/events')) return json({ items: [], isTruncated: false, nextCursor: null, hasMore: false });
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
            entity={All.find((row) => row.id === entityId) as SourceEntityStatus}
            context={{ connectionNames: new Map(), schedules: new Map() }}
            canManage
            canSchedule={false}
            mayCollect={false}
            collecting={false}
            onCollect={() => undefined}
            onDeleted={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const tab = (value: string): HTMLElement | null => document.querySelector(`[data-sources-tab="${value}"]`);

async function expectPiDataLink(entityId: number): Promise<void> {
  fireEvent.click(document.querySelector('[data-source-entity-more]') as HTMLElement);
  const link = await waitFor(() => {
    const node = document.querySelector('[data-source-entity-pi-data]');
    expect(node).not.toBeNull();

    return node as HTMLElement;
  });
  expect(link.getAttribute('href')).toBe(`${routes.adminPiData.path}?entity=${String(entityId)}`);
  expect(link.textContent).toContain('sources.entityPage.openPiData');
}

async function expectReadsOnly(entityId: number): Promise<void> {
  expect(tab('events')).toBeNull();
  expect(document.querySelector('[data-source-entity-events]')).toBeNull();
  await waitFor(() => expect(tab('runs')?.getAttribute('aria-selected')).toBe('true'));
  await waitFor(() => expect(document.querySelector('[data-collection-runs-panel]')).not.toBeNull());
  await expectPiDataLink(entityId);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('сторінка сутності джерела: вкладки «Події» / «Читання»', () => {
  it('сутність зовнішнього розрахунку: «Подій» немає, активні «Читання» з посиланням на «Дані PI»', async () => {
    serve();
    renderPage(22);

    await screen.findByText('FLARE_CALC');
    await waitFor(() => expect(tab('events')).toBeNull());
    await expectReadsOnly(22);
  });

  it('сутність реєстру: «Подій» немає, активні «Читання» з посиланням на «Дані PI»', async () => {
    serve();
    renderPage(23);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === 'Registry_View');
    await expectReadsOnly(23);
  });

  it('сутність, що пише в таблицю документа: «Події» є й типові; «Читання» з посиланням відкриваються кліком', async () => {
    serve();
    renderPage(21);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === 'Doc_Event_Template');
    await waitFor(() => expect(tab('events')).not.toBeNull());
    expect(tab('events')?.getAttribute('aria-selected')).toBe('true');
    expect(document.querySelector('[data-source-entity-events]')).not.toBeNull();

    fireEvent.click(tab('runs') as HTMLElement);
    await waitFor(() => expect(tab('runs')?.getAttribute('aria-selected')).toBe('true'));
    await expectPiDataLink(21);
  });

  // ✎ fx-live-b87-meds AC-1/AC-U (тестер b87): «Події» показувались і для сутності без жодного зіставлення подій («This entity has
  // no event mappings»). Тепер вкладка є лише коли сервер віддав хоча б одне зіставлення — для будь-якої сутності.
  it.each([
    { entityId: 21, code: 'Doc_Event_Template', maps: { 21: 0, 24: 3 } },
    { entityId: 24, code: 'Other_Event_Template', maps: { 21: 2, 24: 0 } },
  ])('сутність $code без зіставлень подій: вкладки «Події» немає, активні «Читання»', async ({ entityId, code, maps }) => {
    serve(maps);
    renderPage(entityId);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === code);
    await waitFor(() => expect(fetch).toHaveBeenCalledWith(expect.stringContaining(`/api/v1/sources/${String(entityId)}/raw-data/events/maps`), expect.anything()));
    await waitFor(() => expect(tab('events')).toBeNull());
    await expectReadsOnly(entityId);
  });

  it.each([
    { entityId: 21, code: 'Doc_Event_Template', maps: { 21: 1, 24: 0 } },
    { entityId: 24, code: 'Other_Event_Template', maps: { 21: 0, 24: 2 } },
  ])('сутність $code зі зіставленнями подій: «Події» є й типові', async ({ entityId, code, maps }) => {
    serve(maps);
    renderPage(entityId);

    await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === code);
    await waitFor(() => expect(tab('events')).not.toBeNull());
    await waitFor(() => expect(tab('events')?.getAttribute('aria-selected')).toBe('true'));
  });
});
