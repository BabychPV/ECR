import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * fx-admin-polish AC-0 / AC-1 (B-11, B-12): "Publish" of a version without sheets is disabled with an explanation (nothing to publish);
 * the "Rows excluded when" block is not shown above a table without columns.
 *
 * ⛔ Mutation: remove `disabled={noSheets}` - the first test is red; remove the condition `table.columns.length > 0` - the third.
 */

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'version.publish': 'Publish',
  'version.publishNoSheets': 'Add at least one sheet first.',
  'rowExclusion.title': 'Rows excluded when',
  'workflow.reason': 'Reason',
};

const json = { 'Content-Type': 'application/json' };

function structure(sheets: unknown[]): unknown {
  return { isEditable: true, presentationRevision: 0, groupRules: [], sheets, templateVersionId: 1 };
}

const sheetWith = (columns: unknown[]): unknown => ({
  id: 1,
  code: 'SHEET',
  nameL10n: { values: { en: 'Sheet' } },
  isMandatory: true,
  isVisible: true,
  ordinal: 1,
  sheetGroup: null,
  tables: [
    {
      id: 10,
      code: 'TBL',
      nameL10n: { values: { en: 'Table' } },
      layoutKind: 'Static',
      maxDynamicRows: null,
      ordinal: 1,
      rowMode: 'Fixed',
      rows: [],
      columns,
    },
  ],
});

function stubFetch(body: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const ok = (data: unknown): Response => new Response(JSON.stringify(data), { status: 200, headers: json });

      if (url.includes('/ui-strings/')) return ok({ languageCode: 'en', revision: 1, strings: SeededStrings });
      if (url.includes('/me')) {
        return ok({ userId: 0, userName: 'test', language: 'en', permissions: ['Template.Publish', 'Template.Edit', 'Template.View'], isSimulation: false });
      }
      if (url.includes('/structure')) return ok(body);
      if (url.includes('/versions?limit=')) {
        return ok({
          items: [{ id: 1, version: '1.0.0.0', status: 'Draft', presentationRevision: 0, clonedFromVersionId: null, publishedAt: null }],
          nextCursor: null,
          totalCount: null,
        });
      }

      return ok([]);
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/templates/1/versions/1']}>
          <Routes>
            <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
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

describe('TemplateVersionPage: fx-admin-polish', () => {
  it('B-11: версія без аркушів — «Publish» вимкнено', async () => {
    stubFetch(structure([]));
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');
    show();

    await waitFor(() => {
      const publish = screen.getByTestId('version-publish') as HTMLButtonElement;
      expect(publish.disabled).toBe(true);
      // The explanation of why it is disabled is on the wrapper (`title`).
      expect(publish.parentElement?.getAttribute('title')).toBe('Add at least one sheet first.');
    });
  });

  it('B-11: є аркуш — «Publish» активна', async () => {
    stubFetch(structure([sheetWith([])]));
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');
    show();

    const publish = (await screen.findByTestId('version-publish')) as HTMLButtonElement;
    await waitFor(() => {
      expect(publish.disabled).toBe(false);
    });
  });

  it('B-12: таблиця без колонок — блоку «Rows excluded when» немає', async () => {
    stubFetch(structure([sheetWith([])]));
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');
    show();

    await screen.findByTestId('ctor-table');
    expect(screen.queryByTestId('row-exclusion-editor')).toBeNull();
  });
});
