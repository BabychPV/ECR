import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourceEntitiesTab } from '@/features/integration/SourceEntitiesTab';
import type { DataSource } from '@/features/integration/dataSourceApi';
import { testTheme } from '@/test/render';
import { MemoryRouter } from 'react-router-dom';

/**
 * PI-FLOW-C2 (AC-8): атрибут ключа вʼюхи / шаблону видно у вкладці Entities і можна змінити після заведення —
 * `PUT /api/v1/sources/{id}/key-attribute`.
 *
 * Мутаційні докази (2026-12-10, відкат): М5 — у `KeyAttributeModal` надсилати `trimmed` без заміни порожнього на
 * `null` → червоніє «порожнє поле знімає ключ»; М6 — показувати рядок ключа для будь-якого виду (без `KeyedKinds.has`)
 * → червоніє «атрибут елемента — без рядка ключа».
 */
configure({ asyncUtilTimeout: 10_000 });

const Source = { code: 'PI-AIR', id: 7, transport: 'PiSqlClient' } as unknown as DataSource;

const Row = {
  dataSourceCode: 'PI-AIR',
  dataSourceId: 7,
  displayName: null,
  entityPath: null,
  isActive: true,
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

const Entities = [
  { ...Row, id: 21, code: 'PermitMetaDataArea_V', kind: 'TemplateView', keyAttribute: 'IssueId' },
  { ...Row, id: 22, code: 'HSE_401_Air', kind: 'EventTemplate', keyAttribute: null },
  { ...Row, id: 23, code: '0001|Name_En', kind: 'Attribute', keyAttribute: null },
];

let puts: { url: string; body: unknown }[] = [];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function serve(): void {
  puts = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (init?.method === 'PUT') {
        puts.push({ url: path, body: JSON.parse(String(init.body)) });
        return json({ id: 21, keyAttribute: null });
      }
      if (path === '/api/v1/sources') return json(Entities);
      if (path === '/api/v1/registries') return json([]);
      if (path === '/api/v1/me') {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Integration.View', 'Integration.Manage'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'me',
        });
      }
      return json(null);
    }),
  );
}

function show(readOnly = false): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <SourceEntitiesTab source={Source} readOnly={readOnly} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PI-FLOW-C2: атрибут ключа у вкладці Entities', () => {
  it('рядок ключа — для вʼюхи й шаблону, з поточним значенням або «за ID PI»; атрибут елемента — без рядка ключа', async () => {
    serve();
    show();

    const view = await screen.findByText((_, el) => el?.getAttribute('data-entity-key') === 'PermitMetaDataArea_V');
    expect(view.textContent).toContain('IssueId');
    const template = document.querySelector('[data-entity-key="HSE_401_Air"]') as HTMLElement;
    expect(template.textContent).toContain('piflow.keyAttributeByPiId');
    expect(document.querySelector('[data-entity-key="0001|Name_En"]')).toBeNull();
  });

  it('зміна: PUT на літеральну адресу з обрізаним значенням; порожнє поле знімає ключ (null)', async () => {
    serve();
    show();

    fireEvent.click(await screen.findByText((_, el) => el?.getAttribute('data-entity-key-edit') === 'PermitMetaDataArea_V'));
    const dialog = await screen.findByRole('dialog');
    const input = dialog.querySelector('[data-key-attribute-input]') as HTMLInputElement;
    expect(input.value).toBe('IssueId');

    fireEvent.change(input, { target: { value: ' PermitNo ' } });
    fireEvent.click(within(dialog).getByText((_, el) => el?.hasAttribute('data-key-attribute-save') === true));
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toEqual({ url: '/api/v1/sources/21/key-attribute', body: { keyAttribute: 'PermitNo' } });

    fireEvent.click(await screen.findByText((_, el) => el?.getAttribute('data-entity-key-edit') === 'PermitMetaDataArea_V'));
    const again = await screen.findByRole('dialog');
    fireEvent.change(again.querySelector('[data-key-attribute-input]') as HTMLInputElement, { target: { value: '   ' } });
    fireEvent.click(within(again).getByText((_, el) => el?.hasAttribute('data-key-attribute-save') === true));
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]?.body).toEqual({ keyAttribute: null });
  });

  it('лише перегляд — без кнопки зміни ключа', async () => {
    serve();
    show(true);

    await screen.findByText((_, el) => el?.getAttribute('data-entity-key') === 'PermitMetaDataArea_V');
    expect(document.querySelector('[data-entity-key-edit]')).toBeNull();
  });
});
