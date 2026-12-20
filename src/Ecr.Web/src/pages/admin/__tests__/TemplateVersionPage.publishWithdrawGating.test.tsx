import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * UI audit, lane 7: `lane7-publish-withdraw-buttons-not-state-aware.md` -
 * `editable` here WAS hardcoded to `true` forever: "Publish" and "Withdraw from
 * use" stayed active BOTH at once, including for an already published or
 * withdrawn version, although the server (`ECR-TMPL-0409`) would reject
 * both actions anyway outside their only valid state (`Publish` requires
 * `Draft`, `Deprecate` - exactly `Published`).
 *
 * The test proves: on a `Draft` version EXACTLY "Publish" is visible, on `Published` -
 * EXACTLY "Withdraw from use" - no button is shown in both statuses
 * at once (otherwise "show always" would pass just like the
 * correct fix).
 */

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'version.publish': 'Publish',
  'version.deprecate': 'Withdraw from use',
  'version.discard': 'Discard draft',
  'version.clone': 'Clone version',
  'version.relations': 'Table relations',
  'periodRules.title': 'Period access rules',
};

function structureDto(overrides: Partial<{ isEditable: boolean }> = {}) {
  return {
    isEditable: overrides.isEditable ?? false,
    presentationRevision: 0,
    sheets: [],
    templateVersionId: 1,
  };
}

function versionsPage(status: 'Draft' | 'Published' | 'Deprecated') {
  return {
    items: [
      {
        id: 1,
        version: '1.0.0.0',
        status,
        presentationRevision: 0,
        clonedFromVersionId: null,
        publishedAt: status === 'Draft' ? null : '2026-09-14T00:00:00',
      },
    ],
    nextCursor: null,
    totalCount: null,
  };
}

function stubFetch(status: 'Draft' | 'Published' | 'Deprecated'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return new Response(
          JSON.stringify({ languageCode: 'en', revision: 1, strings: SeededStrings }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/me')) {
        return new Response(
          JSON.stringify({
            userId: 0,
            userName: 'test',
            language: 'en',
            permissions: ['Template.Publish', 'Template.Edit'],
            isSimulation: false,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/structure')) {
        return new Response(JSON.stringify(structureDto()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/versions?limit=')) {
        return new Response(JSON.stringify(versionsPage(status)), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', class {
    observe() {}
    unobserve() {}
    disconnect() {}
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPage() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/templates/1/versions/1']}>
          <Routes>
            <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('TemplateVersionPage: Publish/Withdraw відповідають статусу версії (lane7)', () => {
  it('Draft-версія показує «Publish» і НЕ показує «Withdraw from use»', async () => {
    stubFetch('Draft');
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    expect(await screen.findByText('Publish')).not.toBeNull();
    expect(screen.queryByText('Withdraw from use')).toBeNull();
  });

  it('Published-версія показує «Withdraw from use» і НЕ показує «Publish»', async () => {
    stubFetch('Published');
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    // b4b: rare actions - in the header "More" menu (KIT §1.2).
    fireEvent.click(await screen.findByTestId('version-more'));
    expect(await screen.findByText('Withdraw from use')).not.toBeNull();
    expect(screen.queryByText('Publish')).toBeNull();
    // Discard (DELETE of the version) - only a draft: a published one is not deleted.
    expect(screen.queryByText('Discard draft')).toBeNull();
  });

  it('Draft-версія має в меню «Discard draft», і підтвердження шле DELETE версії', async () => {
    stubFetch('Draft');
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    fireEvent.click(await screen.findByTestId('version-more'));
    fireEvent.click(await screen.findByText('Discard draft'));

    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Discard draft' }));

    const fetchMock = vi.mocked(fetch);
    await waitFor(() => {
      const deletes = fetchMock.mock.calls.filter(
        ([, init]) => (init as RequestInit | undefined)?.method === 'DELETE',
      );
      expect(deletes.map(([url]) => String(url))).toEqual(['/api/v1/template-versions/1']);
    });
  });

  it('Deprecated-версія не показує ні «Publish», ні «Withdraw from use»', async () => {
    stubFetch('Deprecated');
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    // Wait for the queries to settle before asserting absence:
    // "Clone version" does not depend on the version status, so its appearance proves
    // that both `session` and `versionsList` have already arrived.
    fireEvent.click(await screen.findByTestId('version-more'));
    await screen.findByText('Clone version');
    expect(screen.queryByText('Publish')).toBeNull();
    expect(screen.queryByText('Withdraw from use')).toBeNull();
  });
});
