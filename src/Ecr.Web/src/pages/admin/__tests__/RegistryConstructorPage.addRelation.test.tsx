import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RegistryDefinitionDto, SaveRegistryDefinitionDto } from '@/api/types';
import { RegistryConstructorPage } from '@/pages/admin/RegistryConstructorPage';
import { chooseOption } from '@/test/mantineSelect';
import { testTheme } from '@/test/render';

/**
 * S4: a relation is added and, until it is published, removed on the Relations tab; every row says where it comes from.
 *
 * Mutations: `emptyField()` without 'Lookup' in `onAddRelation`: no form appears; `linkOnly` dropped: the type can be changed.
 */
const Definition: RegistryDefinitionDto = {
  id: 4,
  code: 'PERMIT',
  nameL10n: { values: { en: 'Permits' } },
  isTemporal: false,
  sourceKind: 'Local',
  definitionVersion: 3,
  dataRevision: 1,
  fields: [
    {
      id: 41, code: 'Number', nameL10n: { values: { en: 'Permit number' } }, dataType: 'String', isRequired: true,
      isScopeField: true, lookupRegistryDefId: null, unitId: null,
    },
    {
      id: 42, code: 'Substance', nameL10n: { values: { en: 'Substance link' } }, dataType: 'Lookup', isRequired: false,
      isScopeField: false, lookupRegistryDefId: 5, unitId: null,
    },
  ],
  relations: [
    {
      kind: 'Cascade', fieldCode: 'Substance', targetRegistryDefId: 5, targetRegistryCode: 'SUBSTANCE',
      linkKind: null, linkCount: null,
    },
  ],
  rules: [],
  mappings: [],
};

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: string;
}

function mockServer(permissions: string[], simulation = false, definition: RegistryDefinitionDto = Definition): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      if (init?.method !== undefined && init.method !== 'GET') sent.push({ method: init.method, path, body: String(init.body) });

      if (path.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: {} });
      }

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [], grants: {}, isSimulation: simulation, language: 'en', mustChangePassword: false,
          permissions, simulatedForUserId: null, userId: 9, userName: 'tester',
        });
      }

      if (path.endsWith('/definition')) {
        return json(definition);
      }

      if (path.endsWith('/api/v1/registries')) {
        return json([
          { id: 5, code: 'SUBSTANCE', nameL10n: { values: { en: 'Substances' } }, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'Master' },
          { id: 6, code: 'SITE', nameL10n: { values: { en: 'Sites' } }, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'Master' },
        ]);
      }

      if (path.endsWith('/definition/draft')) {
        return json({ definitionVersion: 3, draft: null });
      }

      if (path.endsWith('/history')) {
        return json({ items: [], part: null });
      }

      return json(null);
    }),
  );

  return sent;
}

async function openRelations(): Promise<void> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/registries/PERMIT/definition']}>
          <Routes>
            <Route path="/admin/registries/:code/definition" element={<RegistryConstructorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  await screen.findByText('Permit number');
  fireEvent.click(await screen.findByRole('tab', { name: /registries\.tabRelations/ }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const form = (): HTMLElement | null => document.querySelector<HTMLElement>('[data-registry-field-form]');

describe('RegistryConstructorPage: relations are edited on their tab', () => {
  it('adds a relation: code, name and target go into the draft as a Lookup field', async () => {
    const sent = mockServer(['Registry.View', 'Registry.EditDefinition']);
    await openRelations();
    fireEvent.click(await screen.findByRole('button', { name: /registries\.addRelation/ }));

    const fields = within(form()!);
    expect(fields.queryByRole('textbox', { name: /registries\.dataType/ })).toBeNull();
    fireEvent.change(fields.getByRole('textbox', { name: /registries\.code/ }), { target: { value: 'Site' } });
    fireEvent.change(fields.getByRole('textbox', { name: /registries\.name/ }), { target: { value: 'Site of the permit' } });
    await chooseOption(fields.getByRole('textbox', { name: /registries\.lookup/ }), 'Sites (SITE)');
    fireEvent.change(screen.getByRole('textbox', { name: /registries\.reason/ }), { target: { value: 'new link' } });
    fireEvent.click(screen.getByRole('button', { name: /registries\.saveDraft/ }));

    await waitFor(() => expect(sent.some((one) => one.path.endsWith('/definition/draft'))).toBe(true));
    const body = JSON.parse(sent.find((one) => one.path.endsWith('/definition/draft'))!.body) as { definition?: SaveRegistryDefinitionDto } & SaveRegistryDefinitionDto;
    expect((body.definition ?? body).fields.at(-1)).toMatchObject({ id: null, code: 'Site', dataType: 'Lookup', lookupRegistryDefId: 6 });
  });

  it('a relation that is not published yet can be removed; a published one says why it stays, with a link to the records', async () => {
    mockServer(['Registry.View', 'Registry.EditDefinition']);
    await openRelations();
    fireEvent.click(await screen.findByRole('button', { name: /registries\.addRelation/ }));
    fireEvent.click(within(form()!).getByRole('button', { name: /registries\.removeField/ }));
    expect(form()).toBeNull();

    expect(screen.getByText(/registries\.relationsRemoveHint/)).toBeTruthy();
    expect(screen.getByRole('link', { name: /registries\.relationsOpenRecords/ }).getAttribute('href')).toBe('/admin/registries/PERMIT/entries');
    expect(screen.getByText(/registries\.relationSource\.field/)).toBeTruthy();
  });

  // A required field does not accept an empty value, so «leave it empty» would be advice that the next save refuses.
  it('advice for a required relation is its own, and names the field', async () => {
    const substance = Definition.fields[1]!;
    const required = { ...substance, isRequired: true };
    const site = { ...substance, id: 43, code: 'Site' };
    const link = Definition.relations[0]!;
    mockServer(['Registry.View', 'Registry.EditDefinition'], false, { ...Definition, fields: [Definition.fields[0]!, required] });
    await openRelations();
    expect((await screen.findByText(/registries\.relationsRequiredHint/)).textContent).toContain('fields=Substance');
    expect(screen.queryByText(/registries\.relationsLeaveEmptyHint/)).toBeNull();
    cleanup();

    mockServer(['Registry.View', 'Registry.EditDefinition'], false, {
      ...Definition,
      fields: [Definition.fields[0]!, required, site],
      relations: [link, { ...link, fieldCode: 'Site' }],
    });
    await openRelations();
    expect((await screen.findByText(/registries\.relationsRequiredHint/)).textContent).toContain('fields=Substance');
    expect(screen.getByText(/registries\.relationsLeaveEmptyHint/).textContent).toContain('fields=Site');
  });

  it('without the right nothing can be added', async () => {
    mockServer(['Registry.View']);
    await openRelations();
    await screen.findByText('SUBSTANCE');

    expect(screen.queryByRole('button', { name: /registries\.addRelation/ })).toBeNull();
  });
});
