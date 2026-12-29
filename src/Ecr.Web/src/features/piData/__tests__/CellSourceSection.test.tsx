import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { CellSourceSection } from '../CellSourceSection';
import { testTheme } from '@/test/render';
import type { CellBindingView, CellSourceView } from '../api';
import { piDataHref, rangeOfDates, rangeOfUrl, windowText } from '../cellSourceRange';

/**
 * D-463 «Where this value comes from»: the cell section in the inspector. A cell without a mapping — no section (empty server
 * list); with a mapping — tag, aggregation, period window, a coverage event and the raw points button with a count. An access
 * refusal (404) — no section either: the client decides nothing itself and does not show an «error» where the person has nothing to see.
 */
const Cell = { documentId: 7, tableInstanceId: 70, rowKey: 'R1', columnDefId: 5 };

const Fed: CellSourceView = {
  periodKey: 202601,
  windowPeriodKey: 202601,
  windowMonth: 3,
  periodFromUtc: '2026-02-28T19:00:00Z',
  periodToUtc: '2026-03-31T19:00:00Z',
  sources: [
    {
      mapId: 11,
      sourceEntityId: 3,
      sourceEntityCode: 'STACK_01',
      sourceEntityName: 'Stack 01',
      sourcePath: '\\\\AF\\Plant\\Stack01|CO',
      aggregation: 'Sum',
      sourceUnitCode: 'kg',
      targetUnitCode: 't',
      isActive: false,
      pointCount: 744,
      lastCollection: {
        lastRunId: 90,
        lastRunStatus: 'Succeeded',
        lastRunStartedAt: '2026-02-01T00:00:00Z',
        lastRunFinishedAt: '2026-02-01T00:01:00Z',
        lastSucceededAt: '2026-02-01T00:01:00Z',
      },
      events: [{ id: 1, status: 'PartialCoverage', details: 'old free text', at: '2026-02-01T00:02:00Z' }],
      fold: {
        state: 'Value',
        value: '2294.0000000000000000',
        percentGood: '100',
        storedValue: '2000',
        storedOrigin: 'UserEdit',
        storedAt: '2026-04-01T00:00:00Z',
        comparison: 'ManualEdit',
      },
    },
  ],
  eventSources: [],
};

const requested: string[] = [];

/** `/me` rights: without the integration right — neither range choice nor a link to «PI data». */
let permissions: string[] = [];

/** D-603: binding of M1 «from the 26th of the previous month to the 25th» with a manual value instead of PI. */
const Binding: CellBindingView = {
  bindingId: 31,
  aggregation: 'Sum',
  isStep: false,
  window: { kind: 'Custom', startMonthOffset: -1, startDay: 26, startHour: 0, endMonthOffset: 0, endDay: 26, endHour: 0 },
  localFrom: '2026-12-26T00:00',
  localTo: '2027-01-26T00:00',
  fromUtc: '2026-12-25T19:00:00Z',
  toUtc: '2027-01-25T19:00:00Z',
  timeZoneId: 'Asia/Atyrau',
  allowManualOverride: true,
  piValue: '650.5000',
  percentGood: '98.5',
  pointCount: 31,
  foldedAt: '2027-01-26T01:00:00Z',
  cellValue: '700',
  override: { value: '700', reason: 'Лічильник замінено', setBy: 'Operator', setAt: '2027-01-27T08:00:00Z' },
};

const EmptySeries = {
  fromUtc: Fed.periodFromUtc,
  toUtc: Fed.periodToUtc,
  bucketSeconds: 5357,
  totalPoints: 0,
  numericPoints: 0,
  buckets: [],
};

function serve(status: number, body: unknown): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string) => {
      requested.push(url);
      const payload = url.startsWith('/api/v1/me')
        ? { userId: 1, userName: 'u', permissions }
        : url.includes('/cell-source/series')
        ? EmptySeries
        : url.includes('/cell-source/points')
          ? { items: [], nextCursor: null, totalCount: null }
          : body;
      return new Response(JSON.stringify(payload), { status, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MemoryRouter>
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <CellSourceSection cell={Cell} />
        </QueryClientProvider>
      </MantineProvider>
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  permissions = [];
});

describe('CellSourceSection', () => {
  it('показує тег, згортку, призупинення, подію й кнопку сирих точок — запит рівно цієї комірки', async () => {
    serve(200, Fed);
    show();

    expect(await screen.findByText('\\\\AF\\Plant\\Stack01|CO')).toBeTruthy();
    expect(screen.getByText('Sum')).toBeTruthy();
    expect(screen.getByText('⟦cellSource.paused⟧')).toBeTruthy();
    expect(screen.getByText('kg → t')).toBeTruthy();
    expect(screen.getByText('old free text')).toBeTruthy();
    expect(screen.getByRole('button', { name: /cellSource\.showPoints/ })).toBeTruthy();

    // D-462: a month column — the window is named by month; the by-rule value and the in-cell value with a mismatch flag.
    expect(document.querySelector('[data-cell-source-window="3"]')).not.toBeNull();
    expect(screen.getByText(/cellSource\.windowMonth/)).toBeTruthy();
    expect(screen.getByText('2294 t')).toBeTruthy();
    expect(screen.getByText('2000')).toBeTruthy();
    expect(document.querySelector('[data-cell-source-comparison="ManualEdit"]')?.textContent).toBe('⟦cellSource.compareManualEdit⟧');

    expect(requested[0]).toBe('/api/v1/documents/7/tables/70/cell-source?rowKey=R1&columnDefId=5');
  });

  it('D-465: комірка рядка події PI — подія, атрибут, значення PI, що записав би синк, комірка й порівняння', async () => {
    serve(200, {
      ...Fed,
      sources: [],
      eventSources: [
        {
          mapId: 21,
          sourceEntityId: 4,
          sourceEntityCode: 'FlareEvent',
          sourceEntityName: 'Flare events',
          mapIsActive: true,
          event: {
            linkId: 9,
            mapId: 21,
            eventId: 'EF-GUID-1',
            eventName: 'Flaring May',
            startUtc: '2026-05-20T06:00:00Z',
            startLocal: '2026-05-20T11:00:00+05:00',
            endUtc: null,
            endLocal: null,
            timeZoneId: 'Asia/Atyrau',
            primaryElement: 'FLARE-1',
            sourceModifiedUtc: '2026-05-21T00:00:00Z',
            status: 'Synced',
            reason: null,
            periodKey: 202601,
            row: null,
            rowHidden: false,
            firstSeenAt: '2026-05-21T00:00:00Z',
            lastSeenAt: '2026-10-01T00:00:00Z',
            lastSyncAt: '2026-10-01T00:00:00Z',
            attributes: [],
          },
          attribute: {
            columnDefId: 5,
            columnCode: 'VOL',
            attribute: 'Volume',
            scope: 'Event',
            piValueNumeric: '99',
            piValueText: null,
            piValueTruncated: false,
            piUnit: 'Sm3',
            piChangedAt: '2026-10-01T00:00:00Z',
            expectedValue: '99',
            cellValue: '42',
            cellOrigin: 'UserEdit',
            comparison: 'ManualEdit',
            reason: 'KeptManual',
          },
        },
      ],
    });
    show();

    expect(await screen.findByText('Flaring May')).toBeTruthy();
    expect(document.querySelector('[data-cell-event-source]')).not.toBeNull();
    expect(screen.getByText('EF-GUID-1')).toBeTruthy();
    expect(screen.getByText('99 Sm3')).toBeTruthy();
    expect(screen.getByText('42')).toBeTruthy();
    expect(document.querySelector('[data-pi-event-comparison="ManualEdit"]')).not.toBeNull();
    expect(screen.getByText('⟦piEvents.reasonKeptManual⟧')).toBeTruthy();
    // No collection mapping section: no raw points buttons either.
    expect(screen.queryByRole('button', { name: /cellSource\.showPoints/ })).toBeNull();
  });

  it('комірка без мапінгу — секції немає', async () => {
    serve(200, { ...Fed, sources: [] });
    show();

    await waitFor(() => expect(requested).toHaveLength(1));
    expect(screen.queryByText('⟦cellSource.title⟧')).toBeNull();
  });

  it('відмова доступу (404) — секції немає і без повторів', async () => {
    serve(404, { status: 404, errorCode: 'ECR-DOC-0404', messageKey: 'err.ECR-DOC-0404.document' });
    show();

    await waitFor(() => expect(requested).toHaveLength(1));
    expect(screen.queryByText('⟦cellSource.title⟧')).toBeNull();
  });

  it('кнопка відкриває вікно з графіком і точками періоду цієї комірки', async () => {
    serve(200, Fed);
    show();

    fireEvent.click(await screen.findByRole('button', { name: /cellSource\.showPoints/ }));

    await waitFor(() =>
      expect(requested.some((url) => url.startsWith('/api/v1/documents/7/tables/70/cell-source/series?') && url.includes('mapId=11'))).toBe(true),
    );
    expect(requested.some((url) => url.startsWith('/api/v1/documents/7/tables/70/cell-source/points?'))).toBe(true);
  });

  it('pi-binding-year: a number of the year kept in a closed month — the block says why the cell is not updated', async () => {
    serve(200, { ...Fed, binding: { ...Binding, override: null, closedMonth: 202601 } });
    show();
    expect((await screen.findByText(/cellSource\.yearMonthClosed/)).closest('[data-cell-binding-closed-month]')).not.toBeNull();
    cleanup();

    serve(200, { ...Fed, binding: { ...Binding, override: null } });
    show();
    expect(await screen.findByText(/cellSource\.piValue/)).toBeTruthy();
    expect(screen.queryByText(/cellSource\.yearMonthClosed/)).toBeNull();
  });

  it('D-603: прив\'язана комірка — проміжок вікна, згортка, значення PI проти комірки і ручне значення з причиною', async () => {
    serve(200, { ...Fed, binding: Binding });
    show();

    expect(await screen.findByText('⟦cellSource.binding⟧')).toBeTruthy();
    expect(document.querySelector('[data-cell-binding="31"]')).not.toBeNull();
    // The window end is exclusive: 26.01 00:00 → last day 25.01.
    expect(document.querySelector('[data-cell-binding-window]')?.textContent).toBe(
      '⟦cellSource.bindingWindow (from=26.12.2026, to=25.01.2027)⟧',
    );
    expect(document.querySelector('[data-cell-binding-pi]')?.textContent).toBe('650.5 t');
    expect(document.querySelector('[data-cell-binding-cell]')?.textContent).toBe('700 t');
    expect(document.querySelector('[data-cell-binding-override]')?.textContent).toBe('⟦cellSource.manualOverride⟧');
    expect(screen.getByText('Лічильник замінено')).toBeTruthy();
    expect(screen.getByText(/Operator/)).toBeTruthy();
  });

  it('F145: a cleared cell says that the number of its source comes back; a number of a person and a mapping that is off do not', async () => {
    const [source] = Fed.sources;
    const fold = source?.fold;
    if (source === undefined || fold == null) throw new Error('no source');
    const mapped = (isActive: boolean, storedValue: string | null, state = 'Value', storedOrigin = 'UserEdit'): CellSourceView => ({
      ...Fed,
      sources: [{ ...source, isActive, fold: { ...fold, storedValue, state, storedOrigin } }],
    });
    const bound = (cellValue: string | null, piValue: string | null = '650.5'): CellSourceView => ({
      ...Fed,
      binding: { ...Binding, override: null, cellValue, piValue },
    });
    const ofWindow = (emptyWindow: string): CellSourceView => ({ ...Fed, sources: [], emptyWindow });
    for (const [view, waits] of [
      [mapped(true, null), 'emptyComesBack'],
      [mapped(true, null, 'NoData'), 'emptyStillAsked'],
      [mapped(true, null, 'Value', 'ImportOverwrite'), 'emptyComesBack'],
      [mapped(true, null, 'Value', 'Integration'), null],
      [mapped(true, '2000'), null],
      [mapped(false, null), null],
      [bound(null), 'emptyComesBack'],
      [bound(null, null), 'emptyStillAsked'],
      [bound('700'), null],
      [{ ...Fed, binding: Binding }, null],
      [ofWindow('ComesBack'), 'emptyComesBack'],
      [ofWindow('StillAsked'), 'emptyStillAsked'],
    ] as const) {
      serve(200, view);
      show();
      await waitFor(() => expect(document.querySelector('[data-cell-source]')).not.toBeNull());
      const note = document.querySelector('[data-cell-source-waits]');
      if (waits === null) expect(note).toBeNull();
      else expect(note?.textContent).toContain(`cellSource.${waits}`);
      cleanup();
    }
  });

  it('F145f: an empty cell whose source is switched off is not promised a number', async () => {
    const [source] = Fed.sources;
    const fold = source?.fold;
    if (source === undefined || fold == null) throw new Error('no source');
    const mapped = (id: number, sourceIsActive: boolean, state: string): CellSourceView['sources'][number] => ({
      ...source,
      mapId: id,
      isActive: true,
      sourceIsActive,
      fold: { ...fold, storedValue: null, state },
    });
    const bound = (sourceIsActive: boolean, piValue: string | null): CellSourceView => ({
      ...Fed,
      sources: [{ ...source, sourceIsActive }],
      binding: { ...Binding, override: null, cellValue: null, piValue },
    });
    for (const [view, says] of [
      [{ ...Fed, sources: [mapped(11, false, 'Value')] }, 'emptySourceOff'],
      [{ ...Fed, sources: [mapped(11, false, 'NoData')] }, 'emptySourceOff'],
      [{ ...Fed, sources: [mapped(11, false, 'Value'), mapped(12, true, 'NoData')] }, 'emptyStillAsked'],
      [{ ...Fed, sources: [mapped(11, true, 'Value')] }, 'emptyComesBack'],
      [bound(false, '650.5'), 'emptySourceOff'],
      [bound(false, null), 'emptySourceOff'],
      [bound(true, null), 'emptyStillAsked'],
    ] as const) {
      serve(200, view);
      show();
      await waitFor(() => expect(document.querySelector('[data-cell-source-waits]')).not.toBeNull());
      expect(document.querySelector('[data-cell-source-waits]')?.textContent).toBe(`⟦cellSource.${says}⟧`);
      cleanup();
    }
  });

  it('D-603: без прив\'язки блоку немає', async () => {
    serve(200, Fed);
    show();

    await screen.findByText('\\\\AF\\Plant\\Stack01|CO');
    expect(document.querySelector('[data-cell-binding]')).toBeNull();
  });

  it('D-603: без права інтеграції у вікні точок немає ні вибору діапазону, ні посилання на «Дані з PI»', async () => {
    serve(200, Fed);
    show();

    fireEvent.click(await screen.findByRole('button', { name: /cellSource\.showPoints/ }));
    await waitFor(() => expect(requested.some((url) => url.startsWith('/api/v1/me'))).toBe(true));
    await waitFor(() => expect(document.querySelector('[data-cell-source-modal]')).not.toBeNull());

    expect(document.querySelector('[data-cell-source-range]')).toBeNull();
    expect(document.querySelector('[data-cell-source-pi-data]')).toBeNull();
    expect(requested.some((url) => url.includes('from=') || url.includes('to='))).toBe(false);
  });

  it('D-603: з Integration.View — діапазон перезапитує точки з from/to, посилання веде в «Дані з PI» сутності й тега на показаному проміжку', async () => {
    permissions = ['Integration.View'];
    serve(200, Fed);
    show();

    fireEvent.click(await screen.findByRole('button', { name: /cellSource\.showPoints/ }));
    const link = await screen.findByText('⟦cellSource.openInPiData⟧');
    // Tail B: the shown span is the cell window (UTC dates, end exclusive → last day inclusive).
    expect(link.closest('a')?.getAttribute('href')).toBe(
      `/admin/pi-data?entity=3&tag=${encodeURIComponent('\\\\AF\\Plant\\Stack01|CO').replace(/%20/g, '+')}&from=2026-02-28&to=2026-03-31`,
    );

    // The date fields are filled with the cell window (end exclusive → last day 31.03 inclusive → bound 01.04 00:00Z).
    expect(await screen.findByText('⟦cellSource.rangeFrom⟧')).toBeTruthy();
    expect(requested.some((url) => url.includes('from='))).toBe(false);
    fireEvent.click(await screen.findByRole('button', { name: '⟦cellSource.rangeApply⟧' }));

    await waitFor(() =>
      expect(
        requested.some(
          (url) =>
            url.startsWith('/api/v1/documents/7/tables/70/cell-source/series?') &&
            url.includes('from=2026-02-28T00%3A00%3A00.000Z') &&
            url.includes('to=2026-04-01T00%3A00%3A00.000Z'),
        ),
      ).toBe(true),
    );
    await waitFor(() =>
      expect(
        requested.some((url) => url.startsWith('/api/v1/documents/7/tables/70/cell-source/points?') && url.includes('from=')),
      ).toBe(true),
    );
    // The applied range is also in the link.
    expect(screen.getByText('⟦cellSource.openInPiData⟧').closest('a')?.getAttribute('href')).toContain('&from=2026-02-28&to=2026-03-31');
  });
});

describe('cellSourceRange', () => {
  it('підпис проміжку: опівнічний кінець — попередній день, інакше з годинами', () => {
    expect(windowText('2026-12-26T00:00', '2027-01-26T00:00')).toEqual({ from: '26.12.2026', to: '25.01.2027' });
    expect(windowText('2026-12-26T06:00', '2027-01-26T06:00')).toEqual({ from: '26.12.2026 06:00', to: '26.01.2027 06:00' });
    expect(windowText(null, '2027-01-26T00:00')).toBeNull();
  });

  it('діапазон із дат: кінець включно, не довше 366 діб, не обернений', () => {
    expect(rangeOfDates('2026-01-01', '2026-01-10')).toEqual({
      fromUtc: '2026-01-01T00:00:00.000Z',
      toUtc: '2026-01-11T00:00:00.000Z',
    });
    expect(rangeOfDates('2026-01-01', '2027-01-01')).not.toBeNull();
    expect(rangeOfDates('2026-01-01', '2027-01-02')).toBeNull();
    expect(rangeOfDates('2026-01-01', '2026-12-31')).not.toBeNull();
    expect(rangeOfDates('2026-01-10', '2026-01-01')).toBeNull();
    expect(rangeOfDates('', '2026-01-01')).toBeNull();
  });

  it('посилання на «Дані з PI» — лише параметри, які читає сторінка', () => {
    expect(piDataHref({ sourceEntityId: 5, sourcePath: 'A|B C' })).toBe('/admin/pi-data?entity=5&tag=A%7CB+C');
    expect(piDataHref({ sourceEntityId: 5, sourcePath: 'X' }, null)).toBe('/admin/pi-data?entity=5&tag=X');
    expect(
      piDataHref({ sourceEntityId: 5, sourcePath: 'X' }, { fromUtc: '2025-12-25T19:00:00Z', toUtc: '2026-01-26T00:00:00Z' }),
    ).toBe('/admin/pi-data?entity=5&tag=X&from=2025-12-25&to=2026-01-25');
  });

  it('діапазон з адреси «Даних з PI»: лише дати ISO, `to` включно, у межах стелі', () => {
    expect(rangeOfUrl('2025-12-25', '2026-01-25')).toEqual({
      fromUtc: '2025-12-25T00:00:00.000Z',
      toUtc: '2026-01-26T00:00:00.000Z',
    });
    expect(rangeOfUrl(null, '2026-01-25')).toBeNull();
    expect(rangeOfUrl('2025-12-25T00:00', '2026-01-25')).toBeNull();
    expect(rangeOfUrl('2026-02-01', '2026-01-01')).toBeNull();
    expect(rangeOfUrl('2025-01-01', '2026-06-01')).toBeNull();
  });
});
