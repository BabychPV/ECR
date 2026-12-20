import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import type { ComponentProps, JSX } from 'react';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * Live defect (2026-09-23, human's screenshot): typing in the "Add sheet" dialog on
 * a version with 91 tables - seconds per character. Cause: the dialog draft was
 * PAGE state (`useState` in `TemplateVersionPage` + `onChange={setSheetDraft}`),
 * so every keystroke re-rendered the whole structure tree. Measured
 * on the stand: ~212 thousand React fibers per character, median 6.4 s (dev) / 2.0 s
 * (prod) from keypress to frame; after - 317 fibers and ~31 ms.
 *
 * ⛔ The spy is on the root of the structure tree (`CtorTree`, UI-36; before that - the `Accordion`
 * of sheets), not on the page: the assertion is exactly that typing does not touch the tree.
 *
 * ⛔ Mutation proof: returning the "Add sheet" draft to the page
 * (`onChange={setSheetDraft}` instead of the local `LocalDraft`) makes this test
 * red - the tree render counter grows on every character.
 */

const renders = vi.hoisted(() => ({ tree: 0 }));

vi.mock('@/features/templates/ctor/CtorTree', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/templates/ctor/CtorTree')>();
  const Real = actual.CtorTree;

  function SpyTree(props: ComponentProps<typeof Real>): JSX.Element {
    renders.tree += 1;
    return <Real {...props} />;
  }

  return { ...actual, CtorTree: SpyTree };
});

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'sheets.add': 'Add sheet',
  'sheets.code': 'Sheet code',
  'sheets.name': 'Sheet name',
  'sheets.save': 'Save sheet',
  'tableDef.add': 'Add table',
  'tableDef.code': 'Table code',
  'tableDef.name': 'Table name',
  'tableDef.save': 'Save table',
};

function structureDto(): unknown {
  return {
    isEditable: true,
    presentationRevision: 0,
    groupRules: [],
    templateVersionId: 1,
    sheets: [
      {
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
            rowMode: 'Dynamic',
            rows: [],
            columns: [
              {
                id: 42,
                code: 'C1',
                dataType: 'Decimal',
                displayFormat: null,
                headerL10n: { values: { en: 'Column one' } },
                isHidden: false,
                isReadOnly: false,
                isRequired: false,
                ordinal: 1,
                unitSymbol: null,
                formulaExpression: null,
                formulaDialect: null,
              },
            ],
          },
        ],
      },
    ],
  };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

let fetchMock: ReturnType<typeof vi.fn>;

function stubFetch(): void {
  fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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
    if (url.includes('/api/v1/languages')) {
      return json([{ code: 'en', nameNative: 'English', ordinal: 1, isDefault: true }]);
    }
    if (init?.method === 'PUT') {
      return json({});
    }
    if (url.includes('/structure')) {
      return json(structureDto());
    }
    if (url.includes('/versions?limit=')) {
      return json({ items: [], nextCursor: null, totalCount: null });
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
  renders.tree = 0;
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPage(entry = '/admin/templates/1/versions/1'): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <Routes>
            <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Types text character by character - each character as a separate event, like a human. */
function typeInto(input: HTMLElement, text: string): void {
  let value = '';
  for (const ch of text) {
    value += ch;
    fireEvent.change(input, { target: { value } });
  }
}

function putBody(pathPart: string): unknown {
  const call = fetchMock.mock.calls.find(
    ([input, init]) => String(input).includes(pathPart) && (init as RequestInit | undefined)?.method === 'PUT',
  );
  expect(call, `PUT на ${pathPart}`).toBeDefined();
  return JSON.parse(String((call?.[1] as RequestInit).body));
}

describe('TemplateVersionPage — друк у діалозі не перерендерює дерево структури', () => {
  it('«Add sheet»: набір коду й назви не рендерить дерево, а збереження везе введене', async () => {
    // UI-36: "Add sheet" - in the version overview (tree root).
    renderPage('/admin/templates/1/versions/1?node=root');
    await screen.findByTestId('ctor-tree');

    fireEvent.click(await screen.findByRole('button', { name: 'Add sheet' }));
    const dialog = await screen.findByRole('dialog');
    const code = await within(dialog).findByRole('textbox', { name: /Sheet code/ });
    const name = await within(dialog).findByRole('textbox', { name: /Sheet name · English/ });

    const before = renders.tree;
    typeInto(code, 'NEWSHEET');
    typeInto(name, 'New sheet');

    // The form really updates on every character - otherwise "zero renders
    // of the tree" would also be true for a broken field.
    expect((code as HTMLInputElement).value).toBe('NEWSHEET');
    expect((name as HTMLInputElement).value).toBe('New sheet');
    expect(renders.tree - before).toBe(0);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save sheet' }));

    await waitFor(() => {
      expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/sheets/NEWSHEET'))).toBe(true);
    });
    expect(putBody('/sheets/NEWSHEET')).toMatchObject({ nameL10n: { en: 'New sheet' } });
  });

  it('«Add table»: те саме для сусіднього діалогу', async () => {
    // UI-36: "Add table" - in the sheet overview.
    renderPage('/admin/templates/1/versions/1?node=s:SHEET');
    await screen.findByTestId('ctor-tree');
    fireEvent.click(await screen.findByRole('button', { name: 'Add table' }));
    const dialog = await screen.findByRole('dialog');
    const code = await within(dialog).findByRole('textbox', { name: /Table code/ });
    const name = await within(dialog).findByRole('textbox', { name: /Table name · English/ });

    const before = renders.tree;
    typeInto(code, 'NEWTBL');
    typeInto(name, 'New table');

    expect((code as HTMLInputElement).value).toBe('NEWTBL');
    expect(renders.tree - before).toBe(0);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save table' }));

    await waitFor(() => {
      expect(
        fetchMock.mock.calls.some(([input]) => String(input).includes('/sheets/SHEET/tables/NEWTBL')),
      ).toBe(true);
    });
    expect(putBody('/sheets/SHEET/tables/NEWTBL')).toMatchObject({ nameL10n: { en: 'New table' } });
  });
});
