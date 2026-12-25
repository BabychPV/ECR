import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RegistryDefinitionDto } from '@/api/types';
import { RegistryConstructorPage } from '@/pages/admin/RegistryConstructorPage';
import { testTheme } from '@/test/render';

/**
 * The constructor's "Relations" tab and the `Registry.EditDefinition` permission (`FR-8.12`, portion 1).
 *
 * â›” This is a PAGE-LEVEL check: the `RegistryRelations` component itself merely obediently follows
 * `canEdit`, and what exactly is passed to it is decided by the page. Without the definition permission the relation target picker
 * (`select`) must not exist â€” the server would reject with `403` anyway.
 *
 * Mutation proof: `canEdit={true}` on `RegistryRelations` in the page turns the test
 * "without the permission â€” read-only" red.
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

function mockServer(permissions: string[], simulation = false): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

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
        return json(Definition);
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

  // âš  The string catalog here is empty â€” the tab is looked up by key, not by translation.
  await screen.findByText('Permit number');
  fireEvent.click(await screen.findByRole('tab', { name: /registries\.tabRelations/ }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistryConstructorPage: вкладка «Зв\'язки» й право на опис', () => {
  it('з правом Registry.EditDefinition — вибір цілі зв\'язку є', async () => {
    mockServer(['Registry.View', 'Registry.EditDefinition']);
    await openRelations();

    await waitFor(() => {
      expect(screen.getByRole('textbox', { name: /registries.relationTargetFor/ })).toBeDefined();
    });
  });

  it('без права — лише читання: цілі зв\'язку видно, вибору немає', async () => {
    mockServer(['Registry.View']);
    await openRelations();

    // âš  First wait for the target itself: an empty screen would make "no select" green on any code.
    await screen.findByText('SUBSTANCE');

    expect(screen.queryByRole('textbox', { name: /registries.relationTargetFor/ })).toBeNull();
  });

  it('L9-18: під симуляцією — лише читання, хоч права цілі є; вкладка «Використання» лишається', async () => {
    // â›” Mutation proof: restore `mayEdit = can(...)` without `isSimulation` â€” the target picker appears, the test goes red.
    mockServer(['Registry.View', 'Registry.EditDefinition'], true);
    await openRelations();

    await screen.findByText('SUBSTANCE');
    // âš  The profile (`/me`) must have had time to load: before it there is no permission and "no picker" would be green on any code.
    await screen.findByRole('tab', { name: /registries\.tabUsage/ });

    expect(screen.queryByRole('textbox', { name: /registries.relationTargetFor/ })).toBeNull();
  });
});
