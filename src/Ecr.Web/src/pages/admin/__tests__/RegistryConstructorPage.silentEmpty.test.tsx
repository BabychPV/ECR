import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { RegistryDefinitionDto, RegistryHistoryEntryDto } from '@/api/types';
import { RegistryConstructorPage } from '@/pages/admin/RegistryConstructorPage';
import { testTheme } from '@/test/render';

/**
 * Directive D15 Â§0, rule L10 â€” the same class as #444/#446/#449/#451/#452
 * and #454. On this page it costs twice.
 *
 * â›” History. `entries={history.data ?? []}`, and `RegistryHistory` on zero
 * entries says "no changes". A failure of `GET â€¦/history` was read as
 * an ASSERTION about the change log â€” exactly where people come with the question "who and
 * why changed this". The worst kind of silent emptiness: not "nothing
 * was shown" but "a falsehood about the past was shown".
 *
 * â›” Registries. `(registries.data ?? []).map(...)` â†’ the list of targets for the
 * `Lookup` field consisted of just "â€”". Such a field cannot be saved
 * (`isFieldComplete` requires a target), and the only hint on screen said "the field
 * is incomplete" â€” i.e. it named the wrong cause.
 *
 * âš  `users.data?.items ?? []` on this same page stays as is, and this is not an
 * oversight: the permission to read the user list is a different one (`Security.ManageUsers`),
 * a `403` on it must not hide the history, and `RegistryHistory` shows in
 * such a row a bare identifier with an "unresolved" badge. The emptiness there is
 * NAMED, not silent.
 */

const Definition: RegistryDefinitionDto = {
  id: 4,
  code: 'PERMIT',
  nameL10n: { values: { en: 'Permits' } },
  isTemporal: true,
  sourceKind: 'Local',
  definitionVersion: 3,
  dataRevision: 11,
  fields: [
    {
      id: 41,
      code: 'Number',
      nameL10n: { values: { en: 'Permit number' } },
      dataType: 'String',
      isRequired: true,
      isScopeField: true,
      lookupRegistryDefId: null,
      unitId: null,
    },
  ],
  relations: [],
  rules: [],
  mappings: [],
};

const History: RegistryHistoryEntryDto[] = [
  {
    changedAt: '2026-05-01T10:00:00Z',
    entityType: 'cfg.RegistryDef',
    operation: 'SaveDefinition',
    oldJson: '{}',
    newJson: '{}',
    changeReason: 'ліміт перенесено з Configuration!J3',
    changedByUserId: 9,
  },
];

/** âš  Without `messageKey` the detail does not reach the screen (language decision). */
function refusal(detail: string, errorCode: string, correlationId: string): unknown {
  return {
    type: 'about:blank',
    title: 'Internal Server Error',
    status: 500,
    detail,
    errorCode,
    correlationId,
    messageKey: `err.${errorCode}.unexpected`,
  };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

function mockServer(fail: { registries: boolean; history: boolean }): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: {} });
      }

      // âš  `/api/v1/me` â€” EXACTLY: `includes` would also match `/api/v1/methodologies`.
      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Registry.View', 'Registry.EditDefinition'],
          simulatedForUserId: null,
          userId: 9,
          userName: 'tester',
        });
      }

      if (path.endsWith('/api/v1/users')) {
        return json({ items: [{ id: 9, userName: 'tester', displayName: 'Tester' }], totalCount: 1 });
      }

      // âš  Narrower routes â€” BEFORE the broader one: both start with `/api/v1/registries`.
      if (path.endsWith('/definition')) {
        return json(Definition);
      }

      if (path.endsWith('/history')) {
        return fail.history
          ? json(refusal('журнал змін прочитати не вдалося', 'ECR-SYS-0500', 'cid-hist-1'), 500)
          : json({ items: History });
      }

      if (path.endsWith('/api/v1/registries')) {
        return fail.registries
          ? json(refusal('перелік довідників прочитати не вдалося', 'ECR-SYS-0503', 'cid-reg-1'), 500)
          : json([
              { id: 5, code: 'SUBSTANCE', nameL10n: { values: { en: 'Substances' } }, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'Master' },
            ]);
      }

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/registries/PERMIT/definition']}>
          <Routes>
            <Route
              path="/admin/registries/:code/definition"
              element={<RegistryConstructorPage />}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * âš  The string catalog is not loaded here â€” labels arrive as keys in `âŸ¦â€¦âŸ§`
 * (the same choice as in `features/registries/__tests__/constructor.test.tsx`).
 * So the tab is looked up by key, not by translation.
 */
async function openHistory(): Promise<void> {
  fireEvent.click(await screen.findByRole('tab', { name: /registries\.tabHistory/ }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistryConstructorPage: відмова журналу змін ≠ «змін не було»', () => {
  it('історія не приїхала — причина з кодом, і НЕ «змін не було»', async () => {
    mockServer({ registries: false, history: true });
    show();
    await openHistory();

    const alert = await waitFor(() => screen.getByRole('alert'));

    expect(alert.textContent ?? '').toContain('журнал змін прочитати не вдалося');
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');

    // â›” Main assertion: the failure no longer speaks on behalf of the change log.
    expect(screen.queryByText(/registries\.noHistory/)).toBeNull();
  });

  it('історія приїхала — записи на місці, банера немає', async () => {
    mockServer({ registries: false, history: false });
    show();
    await openHistory();

    // âš  First wait for the entry itself: a request in flight would make the assertion
    // about the absence of the banner green on any code.
    await screen.findByText('ліміт перенесено з Configuration!J3');

    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('RegistryConstructorPage: відмова переліку довідників названа', () => {
  it('довідники не приїхали — причина з кодом просто над полями', async () => {
    mockServer({ registries: true, history: false });
    show();

    const alert = await waitFor(() => screen.getByRole('alert'));

    expect(alert.textContent ?? '').toContain('перелік довідників прочитати не вдалося');
    expect(alert.textContent ?? '').toContain('ECR-SYS-0503');
  });

  it('довідники приїхали — банера немає', async () => {
    mockServer({ registries: false, history: false });
    show();

    // âš  A sign that the definition and the list are already in state: the registry field is drawn.
    await screen.findByText('Permit number');
    await waitFor(() => {
      expect(screen.queryByRole('alert')).toBeNull();
    });
  });
});
