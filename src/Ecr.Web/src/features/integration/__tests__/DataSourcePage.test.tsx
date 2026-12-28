import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { SourcesPage } from '@/pages/admin/SourcesPage';

/**
 * Сторінка з'єднання (колишня шухляда), вкладка Connection (директива №15 §3 `UI-09`).
 *
 * ⛔ Відкривається АДРЕСОЮ (`?panel=<code>`), а не кліком: стан шухляди живе в
 * адресі, і саме так нею діляться.
 */
function connection(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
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
    sourceEntities: 12,
    transport: 'PiWebApi',
    ...overrides,
  };
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function respond(source: Record<string, unknown>, permissions: string[]): void {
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
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (path.endsWith('/api/v1/data-sources')) return json([source]);
      if (path.endsWith('/api/v1/sources')) return json([]);

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/sources?panel=PI-MAIN&tab=connection']}>
          <SourcesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Сторінка з'єднання (ux-sources-panel: замість шухляди — повноширинна сторінка за тим самим `?panel=`). */
async function findPage(): Promise<HTMLElement> {
  return waitFor(() => {
    const page = document.querySelector<HTMLElement>('[data-connection-page="PI-MAIN"]');
    expect(page).not.toBeNull();
    return page as HTMLElement;
  });
}

/** Підписи пар `KeyValue` на сторінці. */
function labelsIn(drawer: HTMLElement): string[] {
  return Array.from(drawer.querySelectorAll('dt')).map((node) => node.textContent ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("DataSourcePage: вкладка Connection", () => {
  it('показує поля з\'єднання парами «підпис → значення»', async () => {
    respond(connection(), ['Integration.Manage']);
    show();

    const drawer = await findPage();

    expect(within(drawer).getAllByText('https://pi.example.invalid/piwebapi').length).toBeGreaterThan(0);
    expect(within(drawer).getByText('ProdAF')).toBeTruthy();
    // Транспорт — і в шапці сторінки, і в парах вкладки.
    expect(within(drawer).getAllByText('PI Web API').length).toBeGreaterThan(0);

    // ⛔ `secondaryEndpoint: null` — пари немає зовсім, а не прочерк.
    expect(labelsIn(drawer).some((label) => label.includes('sources.secondaryEndpoint'))).toBe(false);
    expect(labelsIn(drawer).some((label) => label.includes('sources.endpoint'))).toBe(true);
  });

  it('hasSecret: false — жодного рядка про секрет; поля секрету немає ніколи', async () => {
    respond(connection({ hasSecret: false }), ['Integration.Manage']);
    show();

    const drawer = await findPage();

    expect(labelsIn(drawer).some((label) => label.includes('sources.hasSecret'))).toBe(false);
    expect(drawer.querySelector('input[type="password"]')).toBeNull();
  });

  it('hasSecret: true — лише ознака, без значення й без поля', async () => {
    respond(connection({ hasSecret: true }), ['Integration.Manage']);
    show();

    const drawer = await findPage();

    expect(labelsIn(drawer).some((label) => label.includes('sources.hasSecret'))).toBe(true);
    expect(drawer.querySelector('input')).toBeNull();
  });

  it('Test connection — лише з Integration.Manage', async () => {
    respond(connection(), ['Integration.View']);
    show();

    const drawer = await findPage();

    // Шухляда вже намальована — отже, профіль і перелік доїхали.
    expect(within(drawer).getByText('ProdAF')).toBeTruthy();
    expect(drawer.querySelector('[data-test-connection]')).toBeNull();
  });

  it('Test connection є, коли право є', async () => {
    respond(connection(), ['Integration.Manage']);
    show();

    const drawer = await findPage();

    expect(await within(drawer).findByRole('button', { name: /sources\.testConnection/ })).toBeTruthy();
  });
});

describe("DataSourcePage: видалення з'єднання — діалог наслідків (integ-source-delete-cascade)", () => {
  function impact(overrides: Record<string, unknown> = {}): Record<string, unknown> {
    return {
      kind: 'DataSource',
      id: 7,
      code: 'PI-MAIN',
      name: 'PI-MAIN',
      version: 'AAAAAAAAB9E=',
      impactHash: 'f00d',
      retentionDays: 30,
      blocker: null,
      blockers: [],
      running: [],
      counts: { 'calc.CalculationResult': 1200, 'ext.RawDataPoint': 50 },
      groups: [
        { kind: 'entities', count: 2, items: [{ code: 'VIEW_A', status: 'Active' }, { code: 'VIEW_B', status: 'Inactive' }] },
        { kind: 'streams', count: 1, items: [{ code: 'CS_1', status: 'Active', detail: '3/1200' }] },
        { kind: 'documents', count: 1, items: [{ code: 'DOC-1', status: 'Draft' }] },
      ],
      ...overrides,
    };
  }

  const calls: { method: string; path: string; init: RequestInit | undefined }[] = [];

  function respondWithImpact(body: Record<string, unknown>): void {
    calls.length = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const path = new URL(String(input), 'http://localhost').pathname;
        calls.push({ method: init?.method ?? 'GET', path, init });

        if (path.endsWith('/api/v1/me')) {
          return json({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Integration.Manage'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          });
        }
        if (path.endsWith('/delete-impact')) return json(body);
        if (path.endsWith('/api/v1/data-sources/7') && init?.method === 'DELETE') {
          return new Response(JSON.stringify({ deletionId: 1, jobId: 'job-1', purgeAfter: '2027-01-16T00:00:00Z' }), {
            status: 202,
            headers: { 'Content-Type': 'application/json' },
          });
        }
        if (path.endsWith('/api/v1/data-sources')) return json([connection({ sourceEntities: 12, collectionSchedules: 3 })]);
        if (path.endsWith('/api/v1/sources')) return json([]);
        if (path.endsWith('/api/v1/source-deletions')) return json([]);

        return json(null);
      }),
    );
  }

  async function openDialog(): Promise<HTMLElement> {
    const page = await findPage();
    // F294: видалення — у меню «More actions» сторінки з'єднання.
    fireEvent.click(await within(page).findByRole('button', { name: /sources\.page\.moreActions/ }));
    const button = await screen.findByRole<HTMLButtonElement>('menuitem', { name: /sources\.deleteConnection/ });

    // ⛔ Раніше кнопку вимикали, щойно є сутності/розклади; тепер усе, що зачепить, показує діалог.
    expect(button.disabled).toBe(false);
    fireEvent.click(button);

    return waitFor(() => {
      const dialog = document.querySelector<HTMLElement>('[data-source-delete-dialog="DataSource"]');
      expect(dialog?.querySelector('[data-source-delete-submit]')).toBeTruthy();
      return dialog as HTMLElement;
    });
  }

  function submit(dialog: HTMLElement): HTMLButtonElement {
    return dialog.querySelector<HTMLButtonElement>('[data-source-delete-submit]')!;
  }

  function fill(dialog: HTMLElement, reason: string, name: string): void {
    fireEvent.change(dialog.querySelector('[data-source-delete-reason]')!, { target: { value: reason } });
    fireEvent.change(dialog.querySelector('[data-source-delete-confirm]')!, { target: { value: name } });
  }

  it('показує групи й лічильники; видалення — лише з причиною і ТОЧНОЮ назвою', async () => {
    respondWithImpact(impact());
    show();
    const dialog = await openDialog();

    expect(dialog.querySelector('[data-source-delete-group="entities"]')?.getAttribute('data-count')).toBe('2');
    expect(dialog.querySelector('[data-source-delete-item="CS_1"]')).toBeTruthy();
    expect(dialog.querySelector('[data-source-delete-allowed]')).toBeTruthy();
    expect(submit(dialog).disabled).toBe(true);

    fill(dialog, 'old server', 'pi-main');
    expect(submit(dialog).disabled).toBe(true);

    fill(dialog, '   ', 'PI-MAIN');
    expect(submit(dialog).disabled).toBe(true);

    fill(dialog, 'old server', 'PI-MAIN');
    expect(submit(dialog).disabled).toBe(false);
  });

  it('DELETE несе If-Match версії перегляду і тіло з назвою, причиною та хешем наслідків', async () => {
    respondWithImpact(impact());
    show();
    const dialog = await openDialog();

    fill(dialog, 'old server', 'PI-MAIN');
    fireEvent.click(submit(dialog));

    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE')).toBe(true));
    const sent = calls.find((c) => c.method === 'DELETE')!;

    expect(sent.path).toBe('/api/v1/data-sources/7');
    expect(new Headers(sent.init?.headers).get('If-Match')).toBe('"AAAAAAAAB9E="');
    expect(JSON.parse(String(sent.init?.body))).toEqual({ confirmName: 'PI-MAIN', reason: 'old server', impactHash: 'f00d' });
  });

  it('блок (погоджене) — перелік видно, кнопка вимкнена навіть із назвою', async () => {
    respondWithImpact(
      impact({
        blocker: 'err.ECR-JOB-0409.sourceDeleteApproved',
        blockers: [{ key: 'err.ECR-JOB-0409.sourceDeleteApproved', items: [{ code: 'CS_1', detail: '2026-03' }] }],
      }),
    );
    show();
    const dialog = await openDialog();

    expect(dialog.querySelector('[data-source-delete-blocker="err.ECR-JOB-0409.sourceDeleteApproved"]')?.textContent).toContain(
      'CS_1 (2026-03)',
    );
    fill(dialog, 'old server', 'PI-MAIN');
    expect(submit(dialog).disabled).toBe(true);
  });

  it('збір чи розрахунок іде зараз — кнопка вимкнена', async () => {
    respondWithImpact(impact({ running: [{ code: 'VIEW_A', status: 'Collecting' }] }));
    show();
    const dialog = await openDialog();

    expect(dialog.querySelector('[data-source-delete-busy]')).toBeTruthy();
    fill(dialog, 'old server', 'PI-MAIN');
    expect(submit(dialog).disabled).toBe(true);
  });
});
