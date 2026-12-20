import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * Live-view defect (2026-09-23): the "Formula" button on a column or row
 * where a formula is already saved, on RE-opening showed an EMPTY
 * editor - `TemplateVersionPage.tsx` always built
 * `emptyFormulaDraft(table.id, 'Column'|'Row', target)`, never asking
 * whether a formula already exists. The formula was in fact stored on the server (`PUT` works) -
 * the problem is client-only: `GET …/structure` now carries
 * `formulaExpression`/`formulaDialect` on every column and row
 * (`GetTemplateStructureHandler.cs`), and the button must read them BEFORE
 * building the draft.
 *
 * ⛔ Mutation proof: on the unfixed code (`onClick` always
 * `emptyFormulaDraft`, without checking `column.formulaExpression`/
 * `row.formulaExpression`) the formula editor textarea shows an empty
 * string instead of the saved expression - verified manually by restoring the old
 * `onClick` (RED), the fix returns GREEN.
 */

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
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
            rowMode: 'Fixed',
            rows: [
              {
                rowKey: 'R1',
                ordinal: 1,
                rowKind: 'Item',
                label: 'Row with formula',
                parentRowKey: null,
                isReadOnly: false,
                formulaExpression: '[C1] + [C2]',
                formulaDialect: 'Template',
              },
              {
                rowKey: 'R2',
                ordinal: 2,
                rowKind: 'Item',
                label: 'Row without formula',
                parentRowKey: null,
                isReadOnly: false,
                formulaExpression: null,
                formulaDialect: null,
              },
            ],
            columns: [
              {
                // A column on which a formula is ALREADY saved - the main case.
                id: 42,
                code: 'TOTAL',
                dataType: 'Formula',
                displayFormat: null,
                headerL10n: { values: { en: 'Total' } },
                isHidden: false,
                isReadOnly: false,
                isRequired: false,
                ordinal: 1,
                unitSymbol: null,
                formulaExpression: 'A + B',
                formulaDialect: 'Template',
              },
              {
                // A Formula-type column WITHOUT a formula - the regression must not break
                // this case: the editor must open empty.
                id: 43,
                code: 'EMPTY',
                dataType: 'Formula',
                displayFormat: null,
                headerL10n: { values: { en: 'Empty' } },
                isHidden: false,
                isReadOnly: false,
                isRequired: false,
                ordinal: 2,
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

function versionsPage(): unknown {
  return {
    items: [
      {
        id: 1,
        version: '1.0.0.0',
        status: 'Draft',
        presentationRevision: 0,
        clonedFromVersionId: null,
        publishedAt: null,
      },
    ],
    nextCursor: null,
    totalCount: null,
  };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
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
        return json(structureDto());
      }
      if (url.includes('/versions?limit=')) {
        return json(versionsPage());
      }

      return json([]);
    }),
  );
}

// ⛔ `ExpressionEditor` inside `FormulaEditor` pulls in Monaco and the
// live `POST /expressions/validate` - the same workaround as
// `FormulaEditor.placementIdentity.test.tsx`. The fake Monaco holds the field value
// in a `<textarea>` labeled `ariaLabel`, and its text is the main
// assertion of this test.
vi.mock('@/features/expressions/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/expressions/api')>();
  return {
    ...actual,
    expressionMetadata: vi.fn().mockResolvedValue({
      functions: [],
      constants: [],
      formulas: [],
      arguments: [],
      headers: [],
      sources: [],
    }),
    validateExpression: vi.fn().mockResolvedValue({ diagnostics: [], resultType: 'Number', skippedChecks: [] }),
  };
});

vi.mock('@/features/expressions/monaco', () => {
  const model = { getValue: () => '', dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-template',
    applyGrammar: () => {},
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    create: (host: HTMLElement, options: { value: string; ariaLabel: string }) => {
      let value = options.value;

      const area = host.ownerDocument.createElement('textarea');
      area.setAttribute('aria-label', options.ariaLabel);
      area.value = options.value;
      host.appendChild(area);

      return {
        getValue: () => value,
        setValue: (next: string) => {
          value = next;
          area.value = next;
        },
        getModel: () => model,
        onDidChangeModelContent: () => {},
        dispose: () => {
          area.remove();
        },
      };
    },
  };
});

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

/** Wait for the workspace of the first table (UI-36: selected by default). */
async function openSheet(): Promise<void> {
  // UI-36: the constructor tree opens the first table of the first sheet right away (mockup `ctor-columns`).
  await screen.findByTestId('ctor-table');
}

function renderPage(): ReturnType<typeof render> {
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

describe('TemplateVersionPage: кнопка "Formula" підвантажує наявний вираз при повторному відкритті', () => {
  it('колонка зі збереженою формулою — редактор показує ЧИННИЙ вираз, а не порожній', async () => {
    stubFetch();
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();
    await openSheet();

    // The first "Formula" button in the DOM - column `TOTAL` (id 42, expression "A + B").
    const formulaButtons = await screen.findAllByRole('button', { name: /formulas\.edit⟧/ });
    fireEvent.click(formulaButtons[0]!);

    await screen.findByRole('dialog');

    // ⛔ Main assertion. On the unfixed code this is an empty string:
    // `onClick` always built `emptyFormulaDraft`, ignoring
    // `column.formulaExpression`, which `GET …/structure` already brings.
    await waitFor(() => {
      const field = screen.getByLabelText(/formulas\.expression⟧/) as HTMLTextAreaElement;
      expect(field.value).toBe('A + B');
    });
  });

  it('колонка БЕЗ формули — редактор і далі відкривається порожнім (регресія не зламана)', async () => {
    stubFetch();
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();
    await openSheet();

    // The second "Formula" button in the column list - `EMPTY` (id 43, without a formula).
    const formulaButtons = await screen.findAllByRole('button', { name: /formulas\.edit⟧/ });
    fireEvent.click(formulaButtons[1]!);

    await screen.findByRole('dialog');

    await waitFor(() => {
      const field = screen.getByLabelText(/formulas\.expression⟧/) as HTMLTextAreaElement;
      expect(field.value).toBe('');
    });
  });

  it('рядок зі збереженою формулою — редактор показує ЧИННИЙ вираз', async () => {
    stubFetch();
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPage();
    await openSheet();

    // UI-36: rows - in the "Rows" tab; row R1 (with a formula) - first.
    fireEvent.click(await screen.findByRole('tab', { name: /ctor\.tab\.rows⟧/ }));
    const formulaButtons = await screen.findAllByRole('button', { name: /formulas\.edit⟧/ });
    fireEvent.click(formulaButtons[0]!);

    await screen.findByRole('dialog');

    await waitFor(() => {
      const field = screen.getByLabelText(/formulas\.expression⟧/) as HTMLTextAreaElement;
      expect(field.value).toBe('[C1] + [C2]');
    });
  });
});
