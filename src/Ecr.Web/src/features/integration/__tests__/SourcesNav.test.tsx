import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { JSX } from 'react';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { findConnectionPage } from './connectionPage';

/**
 * Перелік З'ЄДНАНЬ на `/admin/sources` (директива №15 §3 `UI-09`).
 *
 * ⛔ Рендериться ВСЯ сторінка, а не сам компонент: доказ у тому, що з'єднання
 * дійшли до маршруту. До цього кроку `listDataSources` не мав жодного
 * споживача, і на `/admin/sources` не було ЖОДНОГО рядка з'єднання — саме це
 * й червоніє на коді до зміни.
 */
const Connections = [
  {
    catalog: 'ProdAF',
    code: 'PI-MAIN',
    collectionSchedules: 3,
    endpoint: 'https://pi.example.invalid/piwebapi',
    hasSecret: false,
    id: 7,
    isActive: true,
    maxParallel: 4,
    nameL10n: { en: 'Main PI server' },
    rowVersion: 'AAAAAAAAB9E=',
    secondaryEndpoint: null,
    sourceEntities: 1250,
    transport: 'PiWebApi',
  },
  {
    catalog: null,
    code: 'LAB-OLD',
    collectionSchedules: 0,
    endpoint: 'https://lab.example.invalid/api',
    hasSecret: false,
    id: 8,
    isActive: false,
    maxParallel: 1,
    nameL10n: { en: 'Old lab feed' },
    rowVersion: 'AAAAAAAAC7g=',
    secondaryEndpoint: null,
    sourceEntities: 2,
    transport: 'Rest',
  },
];

const entityOf = (id: number): Record<string, unknown> => ({
  code: `ITEM_${String(id)}`,
  dataSourceCode: 'PI-MAIN',
  dataSourceId: 7,
  displayName: null,
  entityPath: null,
  id,
  isActive: true,
  lastRun: null,
  oldestGap: null,
  registryDefId: null,
  transport: 'PiWebApi',
});

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** `/api/v1/data-sources` — за вибором тесту; решта — порожнє, профіль — повний. */
function respond(dataSources: () => Response, entities: readonly unknown[] = []): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Integration.View', 'Integration.Manage'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (path.endsWith('/api/v1/data-sources')) return dataSources();

      if (path.endsWith('/api/v1/sources')) return json(entities);

      return json(null);
    }),
  );
}

/** Показує поточний `?…` адреси — щоб перевіряти стан шухляди, а не вгадувати. */
function Location(): JSX.Element {
  const location = useLocation();

  return <output data-testid="location">{location.search}</output>;
}

function show(entry = '/admin/sources'): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <SourcesPage />
          <Location />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** З'єднання в переліку ліворуч (F294) за кодом. */
function connectionRow(code: string): HTMLElement {
  const row = document.querySelector<HTMLElement>(`[data-sources-nav] [data-nav-connection="${code}"]`);
  expect(row, `рядок з'єднання ${code}`).not.toBeNull();

  return row as HTMLElement;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("SourcesPage: перелік з'єднань (UI-09)", () => {
  it("кожне з'єднання — посилання з назвою, транспортом і кількістю того, що з нього читається", async () => {
    respond(() => json(Connections), Array.from({ length: 1250 }, (_, index) => entityOf(index + 1)));
    show();

    await waitFor(() => expect(connectionRow('PI-MAIN').textContent).toContain('sources.page.items'));

    const row = connectionRow('PI-MAIN');
    expect(within(row).getByText('Main PI server')).toBeTruthy();
    expect(row.textContent).toContain('PI Web API');
    // ⛔ Лічильник — число з роздільником розрядів, а не сире `1250`.
    expect(row.textContent).toContain('1,250');
    expect(connectionRow('LAB-OLD').textContent).toContain('Old lab feed');
  });

  it("код і лічильник розкладів — на сторінці з'єднання", async () => {
    respond(() => json(Connections));
    show('/admin/sources?panel=PI-MAIN&tab=connection');

    const page = await findConnectionPage('PI-MAIN');
    expect(within(page).getByText('PI-MAIN')).toBeTruthy();
    const pairs = await waitFor(() => {
      const list = page.querySelector('dl');
      expect(list).not.toBeNull();
      return list as HTMLElement;
    });
    expect(pairs.textContent).toMatch(/sources\.schedules⟧3/);
  });

  it("неактивне з'єднання названо словом (його чує й читалка), активне — ні", async () => {
    respond(() => json(Connections));
    show();

    await screen.findByText('Old lab feed');

    expect(connectionRow('LAB-OLD').textContent).toMatch(/inactive/i);
    expect(connectionRow('PI-MAIN').textContent).not.toMatch(/inactive/i);
  });

  it.each([
    ['Rejected', 'sources.credentialsRejected'],
    ['Unreadable', 'sources.credentialsUnreadable'],
  ])('P-1126-SRCCRED: %s — коротко в переліку, повний текст і шлях до з\'єднання над тим, що читається', async (state, key) => {
    respond(() => json(Connections.map((source) => (source.id === 7 ? { ...source, credentialsState: state } : source))));
    show();

    await screen.findByText('Old lab feed');

    expect(document.querySelector('[data-nav-connection="PI-MAIN"] [data-nav-credentials]')?.textContent).toBe(`⟦${key}Badge⟧`);
    // З'єднання без вади мовчить.
    expect(document.querySelectorAll('[data-nav-credentials]')).toHaveLength(1);
    const notice = document.querySelector('[data-refused-connection="PI-MAIN"]') as HTMLElement;
    expect(notice.textContent).toContain(`⟦${key}⟧`);
    expect(within(notice).getByRole('link').getAttribute('href')).toBe('/admin/sources?panel=PI-MAIN');
  });

  it("L10: відмова переліку — не «з'єднань немає»", async () => {
    // ⚠ Без `errorCode`: клієнт сам ставить запасний, а вигаданий код тут
    // зачепив би сторож кодів помилок клієнта (`ClientErrorCodeTests`).
    respond(() => json({ title: 'Server error', status: 500, correlationId: 'c-1' }, 500));
    show();

    const pane = document.querySelector<HTMLElement>('[data-sources-pane]') as HTMLElement;
    await waitFor(() => expect(within(pane).getByRole('alert')).toBeTruthy());
    expect(document.body.textContent ?? '').not.toContain('sources.connectionsEmpty');
  });

  it("L2: з'єднання закрите за замовчуванням і відкривається посиланням", async () => {
    respond(() => json(Connections));
    show();

    await screen.findByText('Main PI server');

    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByTestId('location').textContent).toBe('');

    // Посилання, а не клац по рядку: воно досяжне з клавіатури й відкривається в новій вкладці.
    fireEvent.click(screen.getByRole('link', { name: /Main PI server/ }));

    await waitFor(() => expect(screen.getByTestId('location').textContent).toBe('?panel=PI-MAIN'));
    // ux-sources-panel: замість шухляди — повноширинна сторінка з'єднання за тим самим `?panel=`.
    expect(await findConnectionPage('PI-MAIN')).toBeTruthy();
  });

  it("застарілий ?panel= без такого з'єднання не відкриває порожньої шухляди", async () => {
    respond(() => json(Connections));
    show('/admin/sources?panel=GONE');

    await screen.findByText('Main PI server');

    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
