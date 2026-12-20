import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * Human's screenshot (2026-09-23): next to the heading "Template version 1" there was a
 * lone "r0" - the raw `presentationRevision` without a label. It is the edit counter of
 * the presentation layer (the "Appearance" button on a column, `FR-7.2`), and now it is
 * labeled with the same word as the button, and the same "revision" as
 * the notification after an edit (`version.patched`).
 *
 * ⛔ Mutation proof: returning `r{structure.data.presentationRevision}`
 * makes both assertions red.
 */

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'version.titleOf': 'Template version {version}',
  'version.presentationRevision': 'Appearance revision {revision}',
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function stubFetch(): void {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);

    if (url.includes('/ui-strings/')) {
      return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
    }
    if (url.includes('/me')) {
      return json({
        userId: 0,
        userName: 'test',
        language: 'en',
        permissions: ['Template.View', 'Template.Edit', 'Template.Publish'],
        isSimulation: false,
      });
    }
    if (url.includes('/structure')) {
      return json({ isEditable: true, presentationRevision: 3, groupRules: [], templateVersionId: 1, sheets: [] });
    }
    if (url.includes('/versions?limit=')) {
      return json({
        items: [
          {
            id: 1,
            version: '2.3',
            status: 'Draft',
            presentationRevision: 3,
            clonedFromVersionId: null,
            publishedAt: null,
          },
        ],
        nextCursor: null,
        totalCount: null,
      });
    }

    return json([]);
  });
  vi.stubGlobal('fetch', fetchMock);
}

beforeEach(async () => {
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
      unobserve() {}
      disconnect() {}
    },
  );
  stubFetch();
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPage(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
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


describe('TemplateVersionPage — ревізія презентаційного шару в шапці', () => {
  it('показує підписаний лічильник, а не голе «r3»', async () => {
    renderPage();

    const label = await screen.findByText('Appearance revision 3');

    // Located in the page header, next to the version heading.
    // ⛔ X-17: the heading has the version NUMBER (`2.3`), not its identifier (`1`).
    const heading = await screen.findByRole('heading', { name: 'Template version 2.3' });
    const header = heading.closest('header') ?? heading.parentElement?.parentElement?.parentElement;
    expect(header?.contains(label)).toBe(true);

    expect(screen.queryByText(/^r\d+$/)).toBeNull();
  });
});
