import type { JSX } from 'react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { TableSliceDto } from '@/api/types';
import { recordLostEdits } from '@/features/grid/lostEdits';
import { currentDocumentId, openDocument, pendingSlices, putPendingEdit, resetPending } from '@/features/grid/pendingStore';
import { compactSlice } from '@/features/grid/sliceFetch';
import { DocumentPage } from '@/pages/DocumentPage';

/**
 * The offer to restore lost values and the grid are different chunks. The store of unsaved values is opened on the document by the host that comes with
 * the grid (`DocumentPendingHost`), and opening it clears it: values restored before that would be gone from the page and from the trace at once.
 *
 * Mutation: draw the offer without waiting for the host → the value restored early is lost, red.
 */
const host = vi.hoisted(() => {
  const gate: { open: () => void; ready: Promise<void> } = { open: () => undefined, ready: Promise.resolve() };
  gate.ready = new Promise<void>((resolve) => {
    gate.open = resolve;
  });
  return gate;
});
vi.mock('@/features/grid/DocumentPendingHost', async (importOriginal) => {
  const original = await importOriginal<typeof import('../DocumentPendingHost')>();
  await host.ready;
  return original;
});
vi.mock('@/features/grid/SheetTables', () => ({ SheetTables: (): JSX.Element => <div data-testid="grid-stub" /> }));
vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({ CalculationResultsPanel: (): JSX.Element => <div /> }));

const Owner = 42;
const DocumentId = 7;
const PeriodKey = 202401;
const Restore = { name: '⟦document.restoreEdits.apply⟧' };
const Slow = { timeout: 60_000 };

const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function answer(url: string, init?: RequestInit): Response | Promise<Response> {
  // Not answered on purpose: a restored value is an ordinary unsaved one, and a saved one leaves the store.
  if (init?.method === 'PATCH') return new Promise<Response>(() => undefined);
  if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: {} });
  if (url.endsWith('/api/v1/me')) {
    return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: [], simulatedForUserId: null, userId: Owner, userName: 'operator' });
  }
  const rows = [{ cells: {}, rowKey: 'r1', rowVersion: 'AAA=', label: null, isOrphaned: false, ordinal: 0, rowKind: 'Item' }];
  const table = compactSlice({ columns: [], tableInstanceId: 1, periodKey: PeriodKey, cellPermissions: {}, cellConfirmations: {}, rows } as unknown as TableSliceDto);
  const paging = { totalRows: 1, rowsetToken: 't1' };
  if (/\/tables\/\d+\/compact/u.test(url)) return json({ ...table, ...paging, paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: 200 } });
  if (url.endsWith('/rows/by-keys')) return json({ from: null, page: table, ...paging, rowsetChanged: false });
  if (url.includes('/validation')) return json({ title: 'Not found', status: 404, detail: 'not validated', errorCode: 'ECR-DOC-0404' }, 404);
  if (url.includes('/tables/status')) return json([]);
  if (url.includes('/tables')) {
    return json([
      {
        allowsDynamicRows: false, maxDynamicRows: null, sheetCode: 'GEN', sheetDefId: 1, sheetNameL10n: { values: { en: 'General' } }, sheetOrdinal: 0,
        tableCode: 'T1', tableDefId: 1, tableInstanceId: 1, tableNameL10n: { values: { en: 'Table 1' } }, tableOrdinal: 0,
      },
    ]);
  }
  if (url.includes(`/api/v1/documents/${String(DocumentId)}`)) {
    return json({ businessKey: 'DOC-0007', createdAt: '2026-01-01T00:00:00Z', id: DocumentId, nameL10n: { values: {} }, projectId: 1, sheetCount: 1, sheetStates: { GEN: 'Draft' } });
  }
  return json(null);
}

beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => answer(String(input), init)));
  window.history.replaceState(null, '', `/documents/${String(DocumentId)}`);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  localStorage.clear();
  sessionStorage.clear();
  resetPending();
});

it(
  'a value restored as soon as it is offered stays, however late the grid comes',
  async () => {
    openDocument(DocumentId);
    putPendingEdit(1, PeriodKey, { rowKey: 'r1', columnCode: 'A', value: '5', isEmpty: false, baseVersion: 'AAA=' });
    recordLostEdits(Owner, `/documents/${String(DocumentId)}`);
    // The page is loaded anew: nothing is in memory.
    resetPending();
    // The offer is a chunk too: read before, so that it is not what the test waits for.
    await import('@/features/grid/RestoreEditsBanner');

    render(
      <MantineProvider>
        <MemoryRouter initialEntries={[`/documents/${String(DocumentId)}`]}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <Routes>
              <Route path="/documents/:id" element={<DocumentPage />} />
            </Routes>
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );
    await screen.findByRole('button', { name: '⟦document.validate⟧' }, Slow);
    await new Promise((resolve) => setTimeout(resolve, 1_500));

    // The person presses at the first moment there is something to press.
    const early = screen.queryByRole('button', Restore);
    if (early !== null) {
      fireEvent.click(early);
      await screen.findByTestId('notice-restore-result', {}, Slow);
    }
    host.open();
    await waitFor(() => expect(currentDocumentId()).toBe(DocumentId), Slow);
    if (early === null) {
      fireEvent.click(await screen.findByRole('button', Restore, Slow));
      await screen.findByTestId('notice-restore-result', {}, Slow);
    }

    expect(pendingSlices().flatMap((slice) => slice.edits.map((edit) => [edit.rowKey, edit.columnCode, edit.value]))).toEqual([['r1', 'A', '5']]);
  },
  200_000,
);
