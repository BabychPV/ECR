import type { JSX, ReactNode } from 'react';
import { vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPage } from '@/pages/DocumentPage';
import { testTheme } from '@/test/render';

/**
 * F397: the page of a document whose grid comes when the test says so. A module is loaded once for a file, so each file has one test of that moment.
 */
export const SlowEnvTimeout = 400_000;
const Period = 202401;

export interface TestSheet {
  readonly code: string;
  readonly ordinal: number;
  /** Set for every sheet of a group that has copies. */
  readonly copyOrdinal?: number;
  readonly copyId?: number;
}

let arrive = (): void => undefined;
const arrived = new Promise<void>((resolve) => {
  arrive = resolve;
});

/** Instead of the module of the grid. */
export async function lateGrid(): Promise<Record<string, unknown>> {
  await arrived;
  return {
    SheetWorkspace: ({ bottomBar, tables }: { bottomBar?: (scroll: ReactNode) => ReactNode; tables: readonly { tableCode: string }[] }): JSX.Element => (
      <div data-testid="grid-panel" data-table={tables[0]?.tableCode}>
        {bottomBar?.(<div data-testid="grid-scroll" />)}
      </div>
    ),
  };
}

/** The grid has loaded; its panel. */
export async function gridComes(): Promise<HTMLElement> {
  await act(async () => {
    arrive();
    await arrived;
  });
  return screen.findByTestId('grid-panel', undefined, { timeout: SlowEnvTimeout });
}

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

export function mockFetch(sheets: readonly TestSheet[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return jsonResponse({
          denies: [],
          grants: { 'Project:1': 'Manage' },
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Document.View'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (url.includes('/api/v1/projects?')) {
        return jsonResponse({ items: [], nextCursor: null, totalCount: 0 });
      }

      if (url.includes('/api/v1/projects/1/periods')) {
        return jsonResponse({
          projectId: 1,
          periodKind: 'Monthly',
          currentPeriodMode: 'Auto',
          timeZoneId: 'UTC',
          policy: {},
          periods: [],
        });
      }

      if (url.includes('/validation')) return jsonResponse({ documentId: 1, periodKey: Period, messages: [], validated: false });
      if (url.includes('/tables/status')) return jsonResponse([]);

      if (url.includes('/tables')) {
        return jsonResponse([
          ...sheets.map((sheet, index) => ({
            allowsDynamicRows: false,
            copyOrdinal: sheet.copyOrdinal ?? 1,
            displayNameL10n: null,
            isCopyable: sheet.copyOrdinal !== undefined,
            maxDynamicRows: null,
            sheetCode: sheet.code,
            sheetCopyId: sheet.copyId ?? null,
            sheetDefId: sheet.ordinal,
            sheetNameL10n: { values: { en: `Sheet ${sheet.code}` } },
            sheetOrdinal: sheet.ordinal,
            tableCode: `T${String(index + 1)}`,
            tableDefId: sheet.ordinal,
            tableInstanceId: index + 1,
            tableNameL10n: { values: { en: `Table ${sheet.code}` } },
            tableOrdinal: 0,
          })),
        ]);
      }

      if (url.includes('/api/v1/documents/1')) {
        return jsonResponse({
          businessKey: 'DOC-0001',
          createdAt: '2026-01-01T00:00:00Z',
          id: 1,
          nameL10n: { values: {} },
          projectId: 1,
          sheetCount: sheets.length,
          sheetStates: Object.fromEntries(sheets.map((s) => [s.copyId === undefined ? s.code : `${s.code}#${String(s.copyId)}`, 'Draft'])),
          hasLateEdits: false,
        });
      }

      return jsonResponse(null);
    }),
  );
}

export function renderPage(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[`/documents/1?periodKey=${String(Period)}`]}>
        <QueryClientProvider client={client}>
          <Routes>
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}
