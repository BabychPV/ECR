import type { ReactElement } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { ReportDatasetsPage } from '../ReportDatasetsPage';
import { json } from './externalCalculationsFixtures';

/**
 * âœŽ integ-calc-pi-4: the "Rows in Report datasets" link (`/admin/report-datasets?calcSubject=<code>`) opens "Create
 * dataset" with the calculation flow as the source. The data is made up.
 *
 * â›” Proof: in `pickMissing` remove the `calcPermitType === undefined` condition â€” "Create" becomes enabled before the permit type loads,
 * the test "until the permit type is loaded" is red; in `SourceTablePicker` remove the reset of an unknown code â€” "unknown code"
 * is red; in `ReportDatasetsPage` remove `setParams` before `navigate` â€” "parameter is removed" is red.
 */
configure({ asyncUtilTimeout: 10_000 });

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const Streams = [
  { code: 'TEST_STREAM_A', isActive: true, methodologyCode: 'TEST_METHOD', methodologyId: 3, name: 'Test stream A', permitTypeCode: 'AIR' },
];

function serve(options: { canEdit: boolean; streamsDelay?: Promise<void> }): void {
  const permissions = options.canEdit ? ['ReportDataset.View', 'ReportDataset.Edit'] : ['ReportDataset.View'];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }
      if (url.endsWith('/api/v1/report-datasets/calc-subjects')) {
        await options.streamsDelay;
        return json(Streams);
      }
      if (url.includes('/api/v1/report-datasets') && init?.method === 'POST') return json({ id: 77 }, 201);
      return json([]);
    }),
  );
}

function Probe(): ReactElement {
  const location = useLocation();
  return <div data-testid="probe">{`${location.pathname}${location.search}`}</div>;
}

function show(path: string): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[path]}>
          <Probe />
          <Routes>
            <Route path="/admin/report-datasets" element={<ReportDatasetsPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const stillNeeded = (): string => document.querySelector('[data-still-needed]')?.textContent ?? '';
const Title = (): string => Catalog['reportDatasets.create.title']!;

describe('integ-calc-pi-4: «Створити набір» з потоком розрахунку з адреси', () => {
  it('з правом на редагування: діалог відкривається з адреси, потік уже вибраний', async () => {
    serve({ canEdit: true });
    await loadCatalog('en', 'private');
    show('/admin/report-datasets?calcSubject=TEST_STREAM_A');
    await screen.findByText(Title());
    const select = (await screen.findByLabelText(Catalog['reportDatasets.pick.calcSubject']!, { exact: false })) as HTMLInputElement;
    await waitFor(() => expect(select.value).toContain('TEST_STREAM_A'));
  });

  it('без права на редагування діалог не відкривається', async () => {
    serve({ canEdit: false });
    await loadCatalog('en', 'private');
    show('/admin/report-datasets?calcSubject=TEST_STREAM_A');
    await screen.findByTestId('probe');
    await new Promise((r) => setTimeout(r, 300));
    expect(screen.queryByText(Title())).toBeNull();
  });

  it('закриття діалогу знімає параметр з адреси', async () => {
    serve({ canEdit: true });
    await loadCatalog('en', 'private');
    show('/admin/report-datasets?calcSubject=TEST_STREAM_A');
    await screen.findByText(Title());
    fireEvent.click(screen.getByRole('button', { name: Catalog['common.cancel']! }));
    await waitFor(() => expect(screen.getByTestId('probe').textContent).toBe('/admin/report-datasets'));
    await waitFor(() => expect(screen.queryByText(Title())).toBeNull());
  });

  it('поки тип дозволу не завантажено, джерело не вважається вибраним ("Ще потрібно" називає таблицю)', async () => {
    let release: () => void = () => undefined;
    serve({ canEdit: true, streamsDelay: new Promise<void>((resolve) => (release = resolve)) });
    await loadCatalog('en', 'private');
    show('/admin/report-datasets?calcSubject=TEST_STREAM_A');
    await screen.findByText(Title());
    await waitFor(() => expect(stillNeeded()).toContain(Catalog['reportDatasets.create.table']!));
    release();
    await waitFor(() => expect(stillNeeded()).not.toContain(Catalog['reportDatasets.create.table']!));
  });

  it('невідомий код з адреси не вибір: «Ще потрібно» лишається', async () => {
    serve({ canEdit: true });
    await loadCatalog('en', 'private');
    show('/admin/report-datasets?calcSubject=NO_SUCH_STREAM');
    await screen.findByText(Title());
    const select = (await screen.findByLabelText(Catalog['reportDatasets.pick.calcSubject']!, { exact: false })) as HTMLInputElement;
    await new Promise((r) => setTimeout(r, 300));
    expect(select.value).toBe('');
    expect(stillNeeded()).toContain(Catalog['reportDatasets.create.table']!);
  });
});
