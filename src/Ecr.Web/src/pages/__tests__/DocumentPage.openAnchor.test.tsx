import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentPage } from '@/pages/DocumentPage';
import { readDocumentPagePartsFirst } from '@/test/documentPageParts';
import { testTheme } from '@/test/render';

readDocumentPagePartsFirst();

/**
 * ⚡ b32 docopen-followup (AC-1): документ без `?periodKey` спершу вантажив ПЕРІОД-ЗАМІНУ (календарний місяць, у проді 202612) —
 * ~40 запитів (картка, таблиці, перевірка, submission-target ×20, …) — і лише після календаря переходив на якір року. Тепер
 * сторінка спершу з'ясовує період (картка без періоду + календар проєкту), а запити за періодом іде вже за кінцевим.
 *
 * Мутація: прибрати очікування періоду в `DocumentPage` (`if (false && unresolved && !settled)`) — обидва тести червоні; `gateYear = false`
 * (якір року не береться) — червоний «рік».
 */

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div data-testid="calc-stub" />,
}));

vi.mock('@/features/import/ImportPanel', () => ({
  ImportPanel: (): JSX.Element => <button type="button">import-stub</button>,
}));

const SlowEnvTimeout = 400_000;
const Current = 210002;
const Anchor = 210001;

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const requested: string[] = [];

function mockFetch(layout: string): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);

      if (url.includes('/api/v1/me')) {
        return jsonResponse({
          denies: [], grants: { 'Project:1': 'Manage' }, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: ['Document.View'], simulatedForUserId: null, userId: 1, userName: 'tester',
        });
      }
      if (url.includes('/api/v1/projects?')) return jsonResponse({ items: [], nextCursor: null, totalCount: 0 });
      if (url.includes('/api/v1/projects/1/periods')) {
        return jsonResponse({
          projectId: 1, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC', policy: {},
          periods: [Anchor, Current].map((periodKey) => ({
            id: periodKey, periodKey, state: 'Open', isCurrent: periodKey === Current, year: 2100,
            sequence: periodKey % 100, startsAt: '2100-01-01T00:00:00Z', endsAt: '2100-12-31T00:00:00Z',
            periodEnd: '2100-12-31', graceEndsAt: null, reopenedUntil: null,
          })),
        });
      }
      // The server names the month of a link without one; the page asks nothing by a month before that answer.
      if (url.includes('/api/v1/documents/1/opening')) {
        return jsonResponse({ calendar: null, document: null, periodKey: layout === 'YearWithMonthColumns' ? Anchor : Current, tables: null });
      }
      if (url.includes('/validation')) return jsonResponse({ documentId: 1, periodKey: Anchor, messages: [], validated: false });
      if (url.includes('/tables/status')) return jsonResponse([]);
      if (url.includes('/tables')) return jsonResponse([]);
      if (url.includes('/api/v1/documents/1')) {
        return jsonResponse({
          businessKey: 'DOC-0001', createdAt: '2099-01-01T00:00:00Z', id: 1, nameL10n: { values: {} }, projectId: 1,
          sheetCount: 1, sheetStates: {}, hasLateEdits: false, templateLayout: layout,
        });
      }

      return jsonResponse(null);
    }),
  );
}

function LocationProbe(): JSX.Element {
  return <div data-testid="search">{useLocation().search}</div>;
}

function show(initial: string, layout: string): void {
  mockFetch(layout);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[initial]}>
        <QueryClientProvider client={client}>
          <LocationProbe />
          <Routes>
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Ключ календарного місяця зараз — той, яким сторінка користувалась як періодом-заміною. */
function wallClockPeriod(): number {
  const now = new Date();
  return now.getUTCFullYear() * 100 + now.getUTCMonth() + 1;
}

const periodRequests = (key: number): string[] => requested.filter((url) => url.includes(`periodKey=${String(key)}`));

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DocumentPage: без ?periodKey запити за періодом-заміною не йдуть', () => {
  it(
    'рік: перший набір запитів одразу за якорем року поточного періоду',
    async () => {
      show('/documents/1', 'YearWithMonthColumns');

      await waitFor(() => expect(screen.getByTestId('search').textContent).toBe(`?periodKey=${String(Anchor)}`), {
        timeout: SlowEnvTimeout,
      });
      await waitFor(() => expect(requested).toContain(`/api/v1/documents/1/tables?periodKey=${String(Anchor)}`), {
        timeout: SlowEnvTimeout,
      });

      expect(periodRequests(wallClockPeriod())).toEqual([]);
      expect(periodRequests(Current)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'копія на місяць: запити одразу за поточним періодом проєкту',
    async () => {
      show('/documents/1', 'PerMonthCopies');

      await waitFor(() => expect(requested).toContain(`/api/v1/documents/1/tables?periodKey=${String(Current)}`), {
        timeout: SlowEnvTimeout,
      });

      expect(periodRequests(wallClockPeriod())).toEqual([]);
    },
    SlowEnvTimeout,
  );
});
