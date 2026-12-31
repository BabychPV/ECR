import type { JSX, ReactNode } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPage } from '@/pages/DocumentPage';
import { testTheme } from '@/test/render';

/**
 * F397: the tabs of the sheets stand under the page until the grid has loaded, and in the panel of the grid after that. They are the same
 * elements all the time: a tab that is pressed or has the focus at that moment is not lost.
 */

const grid = vi.hoisted(() => {
  let arrive = (): void => undefined;
  const arrived = new Promise<void>((resolve) => {
    arrive = resolve;
  });
  return { arrive, arrived };
});

vi.mock('@/features/grid/SheetWorkspace', async () => {
  await grid.arrived;
  return {
    SheetWorkspace: ({ bottomBar, tables }: { bottomBar?: (scroll: ReactNode) => ReactNode; tables: readonly { tableCode: string }[] }): JSX.Element => (
      <div data-testid="grid-panel" data-table={tables[0]?.tableCode}>
        {bottomBar?.(<div data-testid="grid-scroll" />)}
      </div>
    ),
  };
});

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div />,
}));

vi.mock('@/features/import/ImportPanel', () => ({
  ImportPanel: (): JSX.Element => <button type="button">import-stub</button>,
}));

const SlowEnvTimeout = 400_000;
const Period = 202401;

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function mockFetch(): void {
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
          ...['GEN', 'AIR'].map((code, index) => ({
            allowsDynamicRows: false,
            maxDynamicRows: null,
            sheetCode: code,
            sheetDefId: index + 1,
            sheetNameL10n: { values: { en: `Sheet ${code}` } },
            sheetOrdinal: index,
            tableCode: `T_${code}`,
            tableDefId: index + 1,
            tableInstanceId: index + 1,
            tableNameL10n: { values: { en: `Table ${code}` } },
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
          sheetCount: 2,
          sheetStates: { GEN: 'Draft', AIR: 'Draft' },
          hasLateEdits: false,
        });
      }

      return jsonResponse(null);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPage(): void {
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

it(
  'the tabs stay the same elements when the grid appears; a press in between opens the sheet',
  async () => {
    mockFetch();
    renderPage();

    const strip = await screen.findByRole('tablist', undefined, { timeout: SlowEnvTimeout });
    const first = screen.getByRole('tab', { name: /Sheet GEN/ });
    const second = screen.getByRole('tab', { name: /Sheet AIR/ });
    expect(screen.queryByTestId('grid-panel')).toBeNull();

    // The button goes down before the grid is there, and up after it.
    second.focus();
    fireEvent.pointerDown(second);
    fireEvent.mouseDown(second);
    await act(async () => {
      grid.arrive();
      await grid.arrived;
    });
    const panel = await screen.findByTestId('grid-panel', undefined, { timeout: SlowEnvTimeout });

    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet GEN/ })).toBe(first);
    expect(screen.getByRole('tab', { name: /Sheet AIR/ })).toBe(second);
    // A browser gives no click to an element that moved under a press: the tabs go into the panel after it.
    expect(panel.contains(strip)).toBe(false);
    expect(strip.closest('.doc-sheet-bar')?.contains(screen.getByTestId('grid-scroll'))).toBe(true);
    expect(document.activeElement).toBe(second);

    fireEvent.pointerUp(second);
    fireEvent.mouseUp(second);
    fireEvent.click(second);
    expect(second.getAttribute('aria-selected')).toBe('true');
    expect(screen.getByTestId('grid-panel').getAttribute('data-table')).toBe('T_AIR');
    await waitFor(() => {
      expect(screen.getByTestId('grid-panel').contains(strip)).toBe(true);
    });
    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet AIR/ })).toBe(second);
    expect(document.activeElement).toBe(second);
  },
  SlowEnvTimeout,
);
