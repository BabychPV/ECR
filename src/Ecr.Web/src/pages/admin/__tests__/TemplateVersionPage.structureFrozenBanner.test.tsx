import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * Audit pass 8, lane7, item 11: a published version correctly does not allow editing the
 * structure, but the ONLY explanation ("Clone version" freezes the structure…)
 * lived ONLY inside the clone dialog, which one has to guess to open.
 * The `· Fixed` label next to a table is about something ELSE (the way rows are formed, not the freeze
 * state) and misleadingly looked like an explanation.
 *
 * ⛔ Mutation proof: the banner appears EXACTLY when
 * `structure.data?.isEditable === false` (and the `Template.Edit` permission is present -
 * a banner about the possibility of editing says nothing to someone who cannot
 * edit). Rolling back to "no banner at all" or to "banner always visible"
 * will turn one of the two tests below red.
 */
const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'version.publish': 'Publish',
  'version.deprecate': 'Withdraw from use',
  'version.clone': 'Clone version',
  'version.relations': 'Table relations',
  'periodRules.title': 'Period access rules',
  'version.structureFrozen':
    'This published version is frozen: structural changes go through "Clone version".',
};

function structureDto(isEditable: boolean) {
  return {
    isEditable,
    presentationRevision: 0,
    sheets: [],
    templateVersionId: 1,
  };
}

function versionsPage(status: 'Draft' | 'Published') {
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

function stubFetch(status: 'Draft' | 'Published', isEditable: boolean): void {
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
        return new Response(JSON.stringify(structureDto(isEditable)), {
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
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
      unobserve() {}
      disconnect() {}
    },
  );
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

describe('TemplateVersionPage: банер про заморожену структуру (аудит-пас 8, lane7, п.11)', () => {
  it('Published, isEditable=false — банер про заморожену структуру видно НА сторінці', async () => {
    stubFetch('Published', false);
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    expect(
      await screen.findByText(
        'This published version is frozen: structural changes go through "Clone version".',
      ),
    ).not.toBeNull();
  });

  it('Draft, isEditable=true — банера немає: структуру можна редагувати напряму', async () => {
    stubFetch('Draft', true);
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();

    // Wait for the queries to settle before asserting absence.
    await screen.findByText('Publish');
    expect(
      screen.queryByText(
        'This published version is frozen: structural changes go through "Clone version".',
      ),
    ).toBeNull();
  });
});
