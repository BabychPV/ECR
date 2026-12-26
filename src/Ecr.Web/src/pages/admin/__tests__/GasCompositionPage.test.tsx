import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { GasCompositionPage } from '../GasCompositionPage';

/**
 * The "Gas composition" page (D-NEW): list, search, one-time FLERT import band (only while there are no streams) and the stream drawer with
 * the version scale.
 *
 * ⛔ Proof: remove the ``import.available`` condition in ``GasCompositionPage.tsx`` — "no import band when streams exist"
 * is red; remove ``canImport`` from the band actions — "no button without import permission" is red.
 */
configure({ asyncUtilTimeout: 10_000 });

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const Stream = {
  id: 11,
  streamId: 9130,
  number: '416',
  name: 'Units 331-332 flare',
  isOnshore: true,
  isSour: true,
  isHmb: true,
  hidden: false,
  caseCount: 2,
  versionCount: 2,
  latestFrom: '2022-01-01',
  deviatingVersions: 1,
  lowSumVersions: 0,
  noCompositionVersions: 0,
};

const Detail = {
  id: 11,
  streamId: 9130,
  number: '416',
  name: 'Units 331-332 flare',
  isOnshore: true,
  isSour: true,
  isHmb: true,
  hmbDoc: null,
  group: 1,
  hidden: false,
  canEdit: true,
  cases: [
    {
      name: 'Units 900-901 - SOR Rev A',
      versions: [
        {
          id: 101,
          validFrom: '2022-01-01',
          validTo: null,
          temperatureC: '45',
          densityOp: null,
          mwHysys: null,
          z: null,
          ruleParse: null,
          legacyTypeId: 1581,
          legacyCompositionId: 15810,
          flertAliases: 'Carbon_Monoxide=0.0169820000000000',
          sum: '99.9999999992626091',
          noComposition: false,
          components: [{ code: 'Methane', molPct: '99.9999999992626091' }],
          locks: [],
        },
      ],
    },
  ],
};

function serve(options: { streams?: unknown[]; available?: boolean; canImport?: boolean; lastRun?: unknown; tolerance?: string | null; lowSumBelow?: string } = {}): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
    if (url.includes('/api/v1/me')) {
      return json({
        denies: [],
        grants: {},
        isSimulation: false,
        language: 'en',
        mustChangePassword: false,
        permissions: ['GasComposition.View', 'GasComposition.Edit'],
        simulatedForUserId: null,
        userId: 1,
        userName: 'tester',
      });
    }
    if (url.endsWith('/api/v1/gas-composition/import') && init?.method === 'POST') return json({ jobId: 'job-1' }, 202);
    if (url.endsWith('/api/v1/gas-composition/streams')) {
      return json({
        streams: options.streams ?? [Stream],
        canEdit: true,
        canImport: options.canImport ?? true,
        import: { available: options.available ?? false, lastRun: options.lastRun ?? null },
        sumCheck: { registryCode: 'CASES', ruleCode: options.tolerance === null ? null : 'PARTS_SUM', tolerance: options.tolerance === undefined ? '0.5' : options.tolerance, lowSumBelow: options.lowSumBelow ?? '90' },
      });
    }
    if (url.endsWith('/api/v1/gas-composition/streams/11')) return json(Detail);
    if (url.endsWith('/api/v1/gas-composition/components')) {
      return json([{ code: 'Methane', names: {}, formula: 'CH4', mw: null, group: 'hydrocarbon' }]);
    }
    return json(null);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/gas-composition']}>
          <GasCompositionPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('D-NEW: сторінка «Склад газу»', () => {
  it('перелік: номер, назва і позначка Σ; технічного Id у колонках немає', async () => {
    serve();
    await loadCatalog('en', 'private');
    show();

    const name = await screen.findByRole('button', { name: Stream.name });
    const row = name.closest('tr')!;
    // ⛔ LUX AC-18: Stream_ID is a technical number, not a column (stays in the search and the drawer subtitle).
    expect(within(row).queryByText('317')).toBeNull();
    expect(screen.queryByRole('columnheader', { name: 'Id' })).toBeNull();
    expect(within(row).getByText('416')).toBeTruthy();
    expect(within(row).getByText(Catalog['gasComposition.sumDeviating']!.replace('{count}', '1'))).toBeTruthy();
    expect(screen.queryByTestId('gas-import')).toBeNull();
  });

  it('names the limit of an incomplete sum that is in force', async () => {
    serve({ streams: [{ ...Stream, lowSumVersions: 1 }], lowSumBelow: '92.50' });
    await loadCatalog('en', 'private');
    show();

    const row = (await screen.findByRole('button', { name: Stream.name })).closest('tr')!;
    expect(within(row).getByText('Σ < 92.5 %: 1')).toBeTruthy();
    expect(screen.getByText('Σ below 92.5 %')).toBeTruthy();
  });

  it('without an active rule the page says that Σ is not compared, and does not call a stream OK', async () => {
    serve({ streams: [{ ...Stream, deviatingVersions: 0 }], tolerance: null });
    await loadCatalog('en', 'private');
    show();

    const banner = await screen.findByTestId('gas-sum-not-checked');
    expect(banner.textContent).toBe(Catalog['gasComposition.sumNotChecked']!.replace('{registry}', 'CASES'));
    const row = (await screen.findByRole('button', { name: Stream.name })).closest('tr')!;
    expect(within(row).queryByText(Catalog['gasComposition.sumOk']!)).toBeNull();
  });

  it('номер «NULL» (літерал з імпорту) показується прочерком, а не словом NULL', async () => {
    // ⛔ LUX AC-17: the data holds the string "NULL"; the source is fixed in the importer, and the display is protected for already stored ones too.
    serve({ streams: [{ ...Stream, number: 'NULL' }] });
    await loadCatalog('en', 'private');
    show();

    const name = await screen.findByRole('button', { name: Stream.name });
    const row = name.closest('tr')!;
    expect(within(row).queryByText('NULL')).toBeNull();
    expect(within(row).getAllByText('—').length).toBeGreaterThan(0);
  });

  it('«Sour» — окремий фільтр «Gas type» (Sour/Sweet), а не частина «Location»', async () => {
    serve();
    await loadCatalog('en', 'private');
    show();

    await screen.findByRole('button', { name: Stream.name });
    expect(screen.getByRole('textbox', { name: Catalog['gasComposition.location']! })).toBeTruthy();
    expect(screen.getByRole('textbox', { name: Catalog['gasComposition.gasType']! })).toBeTruthy();
  });

  it('смуга імпорту — лише поки потоків немає; кнопка ставить задачу', async () => {
    const fetchMock = serve({ streams: [], available: true });
    await loadCatalog('en', 'private');
    show();

    const banner = await screen.findByTestId('gas-import');
    fireEvent.click(within(banner).getByRole('button', { name: Catalog['gasComposition.import.button']! }));
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([url, init]) => String(url).endsWith('/gas-composition/import') && (init as RequestInit | undefined)?.method === 'POST')).toBe(true),
    );
  });

  it('B30 AC-3: причина відмови імпорту — текст каталогу за кодом, а не сире речення журналу сервера (FlertSyncRunDto.message)', async () => {
    // ⛔ `message` is the first note of the log (`FlertMappingIssue.Detail`, written in Ukrainian for the operator); the page does not
    // show it: only `reason` speaks in the reader's language via the key `gasComposition.import.reason.*`.
    const raw = 'Рядок відхилено writer-ом — пропущено.';
    serve({
      streams: [],
      available: true,
      lastRun: {
        startedAt: '2026-11-24T10:00:00Z',
        finishedAt: '2026-11-24T10:00:05Z',
        status: 'Failed',
        reason: 'writerRejected',
        sourceRows: 10,
        added: 0,
        updated: 0,
        deactivated: 0,
        reactivated: 0,
        issueCount: 1,
        message: raw,
      },
    });
    await loadCatalog('en', 'private');
    show();

    const banner = await screen.findByTestId('gas-import');
    expect(banner.textContent).not.toContain(raw);
    expect(banner.textContent).toContain(Catalog['gasComposition.import.reason.writerRejected']!);
  });

  it('no-hardcode-sources AC-2: імпорт без налаштувань називає ключ, якого бракує, а не голий «Degraded»', async () => {
    serve({
      streams: [],
      available: true,
      lastRun: {
        startedAt: '2026-12-14T10:00:00Z',
        finishedAt: '2026-12-14T10:00:01Z',
        status: 'Degraded',
        reason: 'notConfigured',
        sourceRows: 0,
        added: 0,
        updated: 0,
        deactivated: 0,
        reactivated: 0,
        issueCount: 0,
        message: 'Flert:Sync:DataSourceCode',
      },
    });
    await loadCatalog('en', 'private');
    show();

    const banner = await screen.findByTestId('gas-import');
    expect(Catalog['gasComposition.import.reason.notConfigured']).toContain('{key}');
    expect(banner.textContent).toContain(
      Catalog['gasComposition.import.reason.notConfigured']!.replace('{key}', 'Flert:Sync:DataSourceCode'));
  });

  it('без права імпорту кнопки немає, а пояснення є', async () => {
    serve({ streams: [], available: true, canImport: false });
    await loadCatalog('en', 'private');
    show();

    const banner = await screen.findByTestId('gas-import');
    expect(within(banner).queryByRole('button', { name: Catalog['gasComposition.import.button']! })).toBeNull();
    expect(within(banner).getByText(Catalog['gasComposition.import.noRight']!)).toBeTruthy();
  });

  it('шторка потоку: кейс, чинна версія, Σ і значення дублів FLERT у редакторі', async () => {
    serve();
    await loadCatalog('en', 'private');
    show();

    fireEvent.click(await screen.findByRole('button', { name: Stream.name }));
    const detail = await screen.findByTestId('gas-stream-detail');
    expect(within(detail).getByText('Units 900-901 - SOR Rev A')).toBeTruthy();
    const row = within(detail).getByTestId('gas-version-row');
    // The action month in the interface language, not an ISO date.
    expect(within(row).getByText(/January 2022/)).toBeTruthy();
    expect(within(row).getByText(Catalog['gasComposition.current']!)).toBeTruthy();

    fireEvent.click(within(row).getByRole('button', { name: Catalog['gasComposition.edit']! }));
    expect(await screen.findByText(/Carbon_Monoxide=0\.0169820000000000/)).toBeTruthy();
  });
});
