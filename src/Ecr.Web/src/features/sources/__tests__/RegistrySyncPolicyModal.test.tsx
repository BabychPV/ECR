import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';
import { cleanup, render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { findConnectionPage } from '@/features/integration/__tests__/connectionPage';

/**
 * Reference sync policy from AF (`D-212` PR-8): a button in the
 * setup columns of the connection's items → form → `PUT /api/v1/sources/{id}/registry/policy`.
 *
 * ⛔ Requests are caught at the `fetch` level with method and body: the proof is that
 * exactly the chosen policy went to the server, not that the form showed something.
 */

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

let sent: Sent[] = [];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

const Connection = {
  catalog: null,
  code: 'PI-MAIN',
  collectionSchedules: 0,
  endpoint: 'Server=pi-main',
  hasSecret: false,
  id: 7,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: 'Main PI server' },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 2,
  transport: 'PiSqlClient',
};

/** Default policy with which the server creates an entity. */
const Typical = {
  onMissingInSource: 'MarkOrphaned',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
};

/** Row of the `GET /api/v1/sources` list with the current policy, as the server returns it. */
function row(
  id: number,
  code: string,
  registryDefId: number | null,
  policy: Record<string, unknown> = Typical,
): Record<string, unknown> {
  return {
    ...policy,
    code,
    dataSourceCode: 'PI-MAIN',
    dataSourceId: 7,
    displayName: `${code} entity`,
    entityPath: null,
    id,
    isActive: true,
    lastRun: null,
    oldestGap: null,
    registryDefId,
    transport: 'PiSqlClient',
  };
}

/** `SourceEntityDto`: the response to binding and to saving the policy. */
function dto(id: number, registryDefId: number | null, policy: Record<string, unknown>): Record<string, unknown> {
  return {
    id,
    dataSourceId: 7,
    code: 'STACK-1',
    displayName: 'STACK-1 entity',
    entityPath: null,
    sourceKind: 'External',
    registryDefId,
    isActive: true,
    ...policy,
  };
}

const Registries = [
  { id: 70, code: 'PERMITS', nameL10n: { values: { en: 'Permits' } }, isTemporal: true },
  { id: 71, code: 'STACKS', nameL10n: { values: { en: 'Stacks' } }, isTemporal: true },
];

const Stored = {
  onMissingInSource: 'Deactivate',
  validFromAttribute: 'StartDate',
  validToAttribute: 'EndDate',
  validToInclusive: true,
};

/** The policy that lies "in the database" for STACK-1: the list returns it, `PUT` changes it. */
let current: Record<string, unknown> = Typical;

function respond({
  permissions = ['Integration.View', 'Integration.Manage', 'Registry.EditData'],
  grants = {},
  stored = Typical,
  policy = (body: unknown) => {
    current = body as Record<string, unknown>;
    return json(dto(42, 70, current));
  },
}: {
  permissions?: string[];
  grants?: Record<string, string>;
  stored?: Record<string, unknown>;
  policy?: (body: unknown) => Response;
} = {}): void {
  sent = [];
  current = stored;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const path = url.pathname;
      const method = init?.method ?? 'GET';
      const body: unknown = method === 'GET' ? undefined : JSON.parse(String(init?.body ?? 'null'));

      if (method !== 'GET') sent.push({ method, path, body });

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants,
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (path === '/api/v1/data-sources') return json([Connection]);
      if (path === '/api/v1/registries') return json(Registries);
      if (path === '/api/v1/sources') return json([row(42, 'STACK-1', 70, current), row(44, 'LOOSE-1', null)]);
      if (path === '/api/v1/sources/42/registry/policy') return policy(body);
      if (path === '/api/v1/sources/42/registry') {
        return json(dto(42, (body as { registryDefId: number }).registryDefId, Stored));
      }

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/sources?panel=PI-MAIN']}>
          <SourcesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function openEntitiesTab(): Promise<HTMLElement> {
  const drawer = await findConnectionPage();
  fireEvent.click(
    await waitFor(() => {
      const setup = drawer.querySelector<HTMLElement>('[data-columns="setup"]');
      expect(setup).not.toBeNull();
      return setup as HTMLElement;
    }),
  );
  await waitFor(() => expect(drawer.querySelector('[data-entity-row="STACK-1"]')).not.toBeNull());

  return drawer;
}

/** Policy button of entity `code`, or `null` when there is none. */
function policyButton(drawer: HTMLElement, code: string): HTMLElement | null {
  return drawer.querySelector<HTMLElement>(`[data-entity-sync-policy="${code}"]`);
}

async function openPolicy(drawer: HTMLElement): Promise<HTMLElement> {
  const button = await waitFor(() => {
    const found = policyButton(drawer, 'STACK-1');
    expect(found).not.toBeNull();
    return found as HTMLElement;
  });
  fireEvent.click(button);

  return screen.findByRole('dialog', { name: /sources\.syncPolicyTitle/ });
}

function input(form: HTMLElement, selector: string): HTMLInputElement {
  const found = form.querySelector<HTMLInputElement>(selector);
  expect(found).not.toBeNull();
  return found as HTMLInputElement;
}

/**
 * ⛔ Warm-up of the shared date module: the same cause of the `client` gate hang as in
 * `SourceEventsTab.lazy.test.tsx`: the source drawer pulls date fields via
 * `lazy(import('@/shared/dates/DateInputWithStyles'))`, and a click on the tab (a synchronous `act`) that catches this
 * `import()` unfinished spins the render endlessly (A1-02, 2026-10-06: worker at 100 % CPU on this file,
 * the gate failed with code 134). The modules under test are not warmed up.
 */
beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
  await import('@/features/integration/SourceEntitiesTab');
  await import('@/features/sources/RegistrySyncPolicyModal');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('D-212: політика синку довідника з AF', () => {
  it('кнопки немає без права на дані довідника; є з грантом Write саме на цей довідник', async () => {
    respond({ permissions: ['Integration.View', 'Integration.Manage'], grants: { 'Registry:71': 'Write' } });
    show();

    let drawer = await openEntitiesTab();
    // ⛔ A grant on ANOTHER reference does not give the right to the bound one's policy.
    expect(policyButton(drawer, 'STACK-1')).toBeNull();

    cleanup();
    vi.unstubAllGlobals();
    respond({ permissions: ['Integration.View', 'Integration.Manage'], grants: { 'Registry:70': 'Write' } });
    show();

    drawer = await openEntitiesTab();
    await waitFor(() => expect(policyButton(drawer, 'STACK-1')).not.toBeNull());
    // For an unbound entity there is nothing to apply the policy to.
    expect(policyButton(drawer, 'LOOSE-1')).toBeNull();
  });

  it('грант Read на довідник — кнопки немає', async () => {
    respond({ permissions: ['Integration.View', 'Integration.Manage'], grants: { 'Registry:70': 'Read' } });
    show();

    const drawer = await openEntitiesTab();
    await waitFor(() => expect(drawer.querySelector('[data-entity-registry="STACK-1"]')).not.toBeNull());
    expect(policyButton(drawer, 'STACK-1')).toBeNull();
  });

  it('типова політика з рядка переліку; збереження шле PUT з обраним тілом', async () => {
    respond();
    show();

    const form = await openPolicy(await openEntitiesTab());

    expect(input(form, 'input[value="MarkOrphaned"]').checked).toBe(true);
    expect(input(form, 'input[data-sync-policy-valid-from]').value).toBe('');

    fireEvent.click(input(form, 'input[value="Ignore"]'));
    fireEvent.change(input(form, 'input[data-sync-policy-valid-from]'), { target: { value: '  Start ' } });
    fireEvent.change(input(form, 'input[data-sync-policy-valid-to]'), { target: { value: 'End' } });
    fireEvent.click(input(form, 'input[type="checkbox"]'));
    fireEvent.click(within(form).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toEqual({
      method: 'PUT',
      path: '/api/v1/sources/42/registry/policy',
      body: { onMissingInSource: 'Ignore', validFromAttribute: 'Start', validToAttribute: 'End', validToInclusive: true },
    });
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /sources\.syncPolicyTitle/ })).toBeNull());
  });

  it('після перезавантаження форма показує ЧИННУ політику з рядка переліку; порожній атрибут — null, «включно» без кінця — false', async () => {
    // ⛔ No binding response in the session: the policy is known only from `GET /api/v1/sources`.
    respond({ stored: Stored });
    show();

    const form = await openPolicy(await openEntitiesTab());

    expect(input(form, 'input[value="Deactivate"]').checked).toBe(true);
    expect(input(form, 'input[data-sync-policy-valid-from]').value).toBe('StartDate');
    expect(input(form, 'input[data-sync-policy-valid-to]').value).toBe('EndDate');
    expect(input(form, 'input[type="checkbox"]').checked).toBe(true);

    fireEvent.change(input(form, 'input[data-sync-policy-valid-from]'), { target: { value: '   ' } });
    fireEvent.change(input(form, 'input[data-sync-policy-valid-to]'), { target: { value: '' } });
    fireEvent.click(within(form).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toEqual({
      onMissingInSource: 'Deactivate',
      validFromAttribute: null,
      validToAttribute: null,
      validToInclusive: false,
    });
  });

  it('після збереження повторне відкриття показує збережене — перелік перечитано', async () => {
    respond();
    show();

    const drawer = await openEntitiesTab();
    let form = await openPolicy(drawer);
    fireEvent.click(input(form, 'input[value="Ignore"]'));
    fireEvent.change(input(form, 'input[data-sync-policy-valid-to]'), { target: { value: 'Until' } });
    fireEvent.click(within(form).getByRole('button', { name: /common\.save/ }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /sources\.syncPolicyTitle/ })).toBeNull());

    form = await openPolicy(drawer);
    await waitFor(() => expect(input(form, 'input[value="Ignore"]').checked).toBe(true));
    expect(input(form, 'input[data-sync-policy-valid-to]').value).toBe('Until');
  });

  it.each([
    [422, 'ECR-REQ-0422', 'err.ECR-REQ-0422.registrySyncPolicyInvalid', 'Sync policy: an attribute name is too long.'],
    [403, 'ECR-AUTH-0403', 'err.ECR-AUTH-0403.permission', 'Permission Registry.EditData is required.'],
  ])('%i — причина сервера (за messageKey) у формі, форма лишається відкритою', async (status, code, key, text) => {
    respond({
      policy: () =>
        json(
          { title: 'Refused', status, errorCode: code, messageKey: key, detail: text, correlationId: 'c-1' },
          status,
        ),
    });
    show();

    const form = await openPolicy(await openEntitiesTab());
    fireEvent.click(within(form).getByRole('button', { name: /common\.save/ }));

    await waitFor(() =>
      expect(within(form).getAllByRole('alert').some((alert) => alert.textContent?.includes(text))).toBe(true),
    );
    expect(screen.queryByRole('dialog', { name: /sources\.syncPolicyTitle/ })).not.toBeNull();
  });
});
