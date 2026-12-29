import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { ReactElement } from 'react';
import type { SourceEntityStatus } from '@/api/types';
import { SetupTab } from './SetupTab';
import { SourceEntityActiveToggle } from '@/features/integration/SourceEntityActiveToggle';
import { SourceEntityPage } from '@/features/integration/SourceEntityPage';
import type { DataSource } from '@/features/integration/dataSourceApi';
import { testTheme } from '@/test/render';

/**
 * fx-source-entity-active-toggle (людина 16.12): окрему сутність збору вимикають і вмикають з інтерфейсу —
 * `PUT /api/v1/sources/{id}/active`. Вимкнена — сіра з чипом «Inactive», «Read now» недоступна; сутність, з якої читає
 * зовнішній розрахунок, вимикається лише після підтвердження з назвою розрахунку.
 *
 * Правило загальне: сутності двох різних з'єднань, коди — вигадані в тесті.
 */
configure({ asyncUtilTimeout: 10_000 });

const Base = {
  displayName: null,
  entityPath: null,
  lastRun: null,
  oldestGap: '2026-12-01T00:00:00Z',
  onMissingInSource: 'MarkOrphaned',
  registryDefId: null,
  transport: 'PiSqlClient',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
  ownerEntityId: null,
  keyAttribute: null,
} as const;

const Active = { ...Base, id: 31, code: 'Unit_X_Element', dataSourceId: 7, dataSourceCode: 'CONN-A', isActive: true, kind: 'Element' };
const Inactive = { ...Base, id: 32, code: 'Unit_Y_Element', dataSourceId: 7, dataSourceCode: 'CONN-A', isActive: false, kind: 'Element' };
const OtherConnection = { ...Base, id: 41, code: 'Other_View_V', dataSourceId: 8, dataSourceCode: 'CONN-B', isActive: true, kind: 'TemplateView' };

let puts: { url: string; body: unknown }[] = [];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function serve(entities: readonly object[] = [Active, Inactive, OtherConnection]): void {
  puts = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (init?.method === 'PUT') {
        const body = JSON.parse(String(init.body)) as { isActive: boolean };
        puts.push({ url: path, body });
        return json({ id: Number(path.split('/')[4]), isActive: body.isActive });
      }
      if (path === '/api/v1/sources') return json(entities);
      if (path === '/api/v1/registries') return json([]);
      if (path === '/api/v1/data-sources') return json([]);
      return json(null);
    }),
  );
}

function wrap(node: ReactElement): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{node}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('fx-source-entity-active-toggle', () => {
  it('вкладка Entities: вимкнена сутність сіра з чипом, кнопка «Switch on»; вимкнення іншої — PUT {isActive:false}', async () => {
    serve();
    wrap(<SetupTab source={{ code: 'CONN-A', id: 7, transport: 'PiSqlClient' } as unknown as DataSource} />);

    const row = await screen.findByText((_, el) => el?.getAttribute('data-entity-row') === 'Unit_Y_Element');
    expect(row.getAttribute('data-entity-active')).toBe('false');
    expect(row.getAttribute('aria-label')).toContain('sources.inactive');
    expect(row.querySelector('[data-entity-inactive="Unit_Y_Element"]')).not.toBeNull();
    expect(within(row).getByText('⟦sources.entityActive.activate⟧')).toBeTruthy();
    expect(document.querySelector('[data-entity-inactive="Unit_X_Element"]')).toBeNull();

    fireEvent.click(document.querySelector('[data-entity-active-toggle="Unit_X_Element"]') as HTMLElement);
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({ url: '/api/v1/sources/31/active', body: { isActive: false } });
  });

  it('AC-U: сутність іншого зʼєднання вмикається тим самим шляхом — PUT {isActive:true}', async () => {
    serve([{ ...OtherConnection, isActive: false }]);
    wrap(<SetupTab source={{ code: 'CONN-B', id: 8, transport: 'PiSqlClient' } as unknown as DataSource} />);

    fireEvent.click(await screen.findByText((_, el) => el?.getAttribute('data-entity-active-toggle') === 'Other_View_V'));
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({ url: '/api/v1/sources/41/active', body: { isActive: true } });
  });

  it('сутність зовнішнього розрахунку: підтвердження з назвою розрахунку, скасування нічого не шле', async () => {
    serve();
    wrap(<SourceEntityActiveToggle entity={Active as unknown as SourceEntityStatus} calcLabel="CALC_FLARES" />);

    fireEvent.click(screen.getByText('⟦sources.entityActive.deactivate⟧'));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('sources.entityActive.confirmCalc');
    expect(dialog.textContent).toContain('CALC_FLARES');
    expect(puts).toHaveLength(0);

    fireEvent.click(within(dialog).getByTestId('confirm-cancel'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts).toHaveLength(0);

    fireEvent.click(screen.getByText('⟦sources.entityActive.deactivate⟧'));
    fireEvent.click(within(await screen.findByRole('dialog')).getByTestId('confirm-verb'));
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({ url: '/api/v1/sources/31/active', body: { isActive: false } });
  });

  it('сторінка сутності: вимкнена — чип, «Read now» недоступна, кнопка «Switch on»', async () => {
    serve();
    wrap(
      <SourceEntityPage
        entity={Inactive as unknown as SourceEntityStatus}
        context={{ connectionNames: new Map(), schedules: new Map() }}
        canManage
        canSchedule={false}
        mayCollect
        collecting={false}
        onCollect={() => undefined}
        onDeleted={() => undefined}
      />,
    );

    const page = await screen.findByText((_, el) => el?.getAttribute('data-source-entity-page') === 'Unit_Y_Element');
    expect(page.querySelector('[data-entity-inactive="Unit_Y_Element"]')).not.toBeNull();
    expect((page.querySelector('[data-entity-collect]') as HTMLButtonElement).disabled).toBe(true);
    expect(within(page).getByText('⟦sources.entityActive.activate⟧')).toBeTruthy();
  });
});
