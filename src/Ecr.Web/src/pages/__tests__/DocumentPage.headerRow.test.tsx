import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPage } from '@/pages/DocumentPage';

/**
 * ✎ integ-ux-inspector-textsize-required AC-4 (людина 29.11, doc 96 Other Equipment: «▸ Document header · Area …» —
 * «тут змістити на одну строку з issues»): згорнута шапка і кнопки «N on this sheet · Discussion · History» — діти
 * ОДНОГО рядка (`[data-doc-headrow]`; розкладка — `docHeadRow.css`, знімки 1440/1280 — e2e). Без фіксу червоний: шапка й
 * кнопки стояли окремими рядками сторінки.
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: (): JSX.Element => <div data-testid="grid-stub" />,
}));

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div data-testid="calc-stub" />,
}));

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const SlowEnvTimeout = 400_000;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DocumentPage: шапка документа в одному рядку з Issues (AC-4)', () => {
  // ✎ doc-header-redesign: той самий рядок тепер — ряд «Next step» шапки (`document-head-tools` праворуч), окремого
  // рядка `[data-doc-headrow]` над сіткою для них немає (він лишається лише для розгорнутої шапки).
  it('згорнута шапка і Issues — у рядку 2 шапки перед діями; «Document header» з Discussion · History — рядком під ним', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes('/api/v1/me')) {
          return jsonResponse({
            denies: [], grants: { 'Project:1': 'Write' }, isSimulation: false, language: 'en', mustChangePassword: false,
            permissions: ['Document.View'], simulatedForUserId: null, userId: 1, userName: 'tester',
          });
        }
        if (url.includes('/tables/status')) return jsonResponse([]);
        if (url.includes('/validation')) return jsonResponse({ title: 'Not found', status: 404, detail: 'x', errorCode: 'ECR-DOC-0404' }, 404);
        if (url.endsWith('/api/v1/documents/1/header')) {
          return jsonResponse({
            version: 'H1',
            fields: [{ code: 'AREA', dataType: 'String', headerFieldDefId: 1, isRequired: false, label: { values: { en: 'Area' } }, value: 'Area 015' }],
          });
        }
        if (url.includes('/tables')) {
          return jsonResponse([
            {
              allowsDynamicRows: false, maxDynamicRows: null, sheetCode: 'GEN', sheetDefId: 1, sheetNameL10n: { values: { en: 'General' } },
              sheetOrdinal: 0, tableCode: 'T1', tableDefId: 1, tableInstanceId: 1, tableNameL10n: { values: { en: 'Table 1' } }, tableOrdinal: 0,
            },
          ]);
        }
        if (url.includes('/api/v1/projects')) return jsonResponse({ items: [{ id: 1, code: 'PRJ', status: 'Active' }], nextCursor: null, totalCount: 1 });
        if (url.includes('/api/v1/documents/1')) {
          return jsonResponse({
            businessKey: 'DOC-0001', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: { values: {} }, projectId: 1, sheetCount: 1,
            sheetStates: { GEN: 'Draft' }, projectStatus: 'Active',
          });
        }
        return jsonResponse(null);
      }),
    );

    render(
      <MantineProvider>
        <MemoryRouter initialEntries={['/documents/1?periodKey=202401']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <Routes>
              <Route path="/documents/:id" element={<DocumentPage />} />
            </Routes>
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    const toggle = await screen.findByTestId('document-header-toggle', {}, { timeout: SlowEnvTimeout });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    const panel = await screen.findByTestId('document-header-panel', {}, { timeout: SlowEnvTimeout });

    const tools = await screen.findByTestId('document-head-tools', {}, { timeout: SlowEnvTimeout });
    // Кнопки інспектора — лінивий чанк: спершу на своєму місці, щойно є місце в шапці — порталом у нього.
    await waitFor(
      () => {
        const found = tools.querySelector<HTMLElement>('[data-inspector-triggers]');
        expect(found).not.toBeNull();
        return found as HTMLElement;
      },
      { timeout: SlowEnvTimeout },
    );
    // ✎ fx-dochead-legend-popup: «Document header» — окремий рядок під рядом «Next step», не в блоці кнопок.
    const headerRow = screen.getByTestId('document-head-header-row');
    expect(headerRow.contains(screen.getByTestId('document-header-toggle'))).toBe(true);
    expect(tools.contains(screen.getByTestId('document-header-toggle'))).toBe(false);
    // ✎ doc-head-a2: кнопки інспектора — у рядку 2 (стан · Issues/Discussion/History · дії), «Document header» — під ним.
    const toolbar = screen.getByTestId('document-head');
    expect(tools.compareDocumentPosition(headerRow) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(toolbar.contains(tools)).toBe(true);
    expect(tools.compareDocumentPosition(screen.getByTestId('document-actions')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    // ✎ fx-doc-discussion-history-placement (людина 21.12, 22.12): історія (і Discussion) — у рядку «Document header», а не біля Issues.
    // За місцем, а не за підписом: каталогу текстів у цьому файлі немає.
    await waitFor(() => expect(headerRow.querySelector('[data-inspector-row="header"] button')).not.toBeNull(), { timeout: 30_000 });
    // The place of «Changed since the submission» is there without the discussion too, before everything else of this row.
    expect(headerRow.querySelector('[data-inspector-row="header"]')?.firstElementChild?.hasAttribute('data-head-changes')).toBe(true);
    expect(tools.querySelector('[data-inspector-issues]')).not.toBeNull();
    expect(tools.querySelectorAll('button')).toHaveLength(1);
    // Тіло шапки — у рядку під шапкою документа; згорнуте — рядок без видимого вмісту.
    expect((panel.parentElement as HTMLElement).hasAttribute('data-doc-headrow')).toBe(true);
  }, SlowEnvTimeout);
});
