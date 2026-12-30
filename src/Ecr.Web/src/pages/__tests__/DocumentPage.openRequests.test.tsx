import type { JSX } from 'react';
import { cleanup, render, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { compactSlice } from '@/features/grid/sliceFetch';
import { createQueryClient } from '@/app/queryClient';
import { DocumentPage } from '@/pages/DocumentPage';
import { testTheme } from '@/test/render';

/**
 * perf-doc-open-requests: WHAT opening a document asks the server for. A year document opened by a link to a month used to load that
 * month completely (card, tables, slice, panels) and then the year anchor again; the check result was read twice (month and year).
 *
 * Mutations: `anchorPending = false` in `DocumentPage` — "nothing but the card and the table list" is red;
 * `enabled: panelsReady` of the check removed — "once" is red; the summary of the list asked for on the page of a document — the first test is red;
 * one part of the opening not put into the cache — the test of a link without a month is red; put without a look at the time of what is
 * there — the test of a late answer is red.
 */
vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({ CalculationResultsPanel: (): JSX.Element => <div /> }));
vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: (): JSX.Element => <div /> }));
vi.mock('@/features/import/ImportPanel', () => ({ ImportPanel: (): JSX.Element => <div /> }));

const SlowEnvTimeout = 60_000;
const Anchor = 209901;
const Month = 209910;
const requested: string[] = [];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/** Each period has its own table instances, so a slice request shows which period it belongs to. */
const instanceOf = (periodKey: number, index: number): number => periodKey * 100 + index;

function sliceOf(tableInstanceId: number): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey: Math.floor(tableInstanceId / 100), tableInstanceId,
    columns: [{
      id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false,
      isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
    }],
    rows: [{ rowKey: 'R1', ordinal: 1, rowKind: 'Fixed', label: null, rowVersion: 'AA==', cells: {}, isOrphaned: false, style: null, defaults: null }],
  } as unknown as TableSliceDto;
}

function tablesOf(periodKey: number, count: number): unknown[] {
  return Array.from({ length: count }, (_, index) => ({
    allowsDynamicRows: false, maxDynamicRows: null, sheetCode: `S${String(index % 5)}`, sheetDefId: 1 + (index % 5),
    sheetNameL10n: { values: { en: `Sheet ${String(index % 5)}` } }, sheetOrdinal: index % 5, tableCode: `T${String(index)}`,
    tableDefId: index + 1, tableInstanceId: instanceOf(periodKey, index), tableNameL10n: { values: { en: `Table ${String(index)}` } }, tableOrdinal: index,
  }));
}

/** The month the server opens a link without a month on. */
const opensOn = (layout: string): number => (layout === 'YearWithMonthColumns' ? Anchor : Month);
let openingStatus = 200;
let openingDelayMs = 0;
let openingHasMonth = true;
let cardStatus = 200;
let openingAnswered = false;

const calendarOf = (current: number | null): unknown => ({
  projectId: 1, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC', policy: {},
  periods: Array.from({ length: 12 }, (_, index) => Anchor + index).map((key) => ({
    id: key, periodKey: key, state: 'Open', isCurrent: key === current, year: 2099, sequence: key % 100, startsAt: '2099-01-01T00:00:00Z',
    endsAt: '2099-12-31T00:00:00Z', periodEnd: '2099-12-31', graceEndsAt: null, reopenedUntil: null,
  })),
});

const cardOf = (layout: string, businessKey = 'DOC-0001'): unknown => ({
  businessKey, createdAt: '2099-01-01T00:00:00Z', id: 1, nameL10n: { values: {} }, projectId: 1, sheetCount: 5,
  sheetStates: { S0: 'Draft', S1: 'Draft', S2: 'Draft', S3: 'Draft', S4: 'Draft' }, hasLateEdits: false, templateLayout: layout,
});

function answer(url: string, layout: string, tableCount: number): Response {
  const periodKey = Number(/periodKey=(\d+)/.exec(url)?.[1] ?? Anchor);
  if (url.includes('/api/v1/me')) {
    return json({
      denies: [], grants: { 'Project:1': 'Manage' }, isSimulation: false, language: 'en', mustChangePassword: false,
      permissions: ['Document.View', 'Calculation.View'], simulatedForUserId: null, userId: 1, userName: 'tester',
    });
  }
  if (url.includes('/projects/1/periods')) return json(calendarOf(Month));
  if (url.endsWith('/opening')) {
    const opened = opensOn(layout);

    return openingStatus === 200
      ? json(openingHasMonth
        ? { periodKey: opened, calendar: calendarOf(Month), document: cardOf(layout, 'DOC-OF-OPENING'), tables: tablesOf(opened, tableCount) }
        : { periodKey: null, calendar: calendarOf(null), document: null, tables: [] })
      : json({ status: openingStatus, code: 'ECR-SYS-0500', title: 'x' }, openingStatus);
  }
  if (url.includes('/validation')) return json({ documentId: 1, periodKey, messages: [], validated: true });
  if (url.includes('/calculation-issues')) return json({ items: [], tables: [], formulaErrors: [], sourceIssues: [], formulaErrorTotal: 0 });
  if (url.includes('/submission-target')) {
    const target = { targetPeriodKey: periodKey, nextPeriodKey: null, periods: [], monthStates: [], monthTables: [], monthColumns: [], monthColumnCodes: null };
    const sheets = [...url.matchAll(/sheetDefId=(\d+)/g)].map((match) => Number(match[1]));

    return json(url.includes('/submission-targets/') ? sheets.map((sheetDefId) => ({ sheetDefId, sheetCopyId: null, target })) : target);
  }
  if (url.includes('/tables/status')) return json([]);
  if (/\/tables\?/.test(url)) return json(tablesOf(periodKey, tableCount));
  const slice = /\/tables\/(\d+)\/compact/.exec(url);
  if (slice !== null) return json(compactSlice(sliceOf(Number(slice[1]))));
  if (/\/documents\/1(\?|$)/.test(url)) {
    return cardStatus === 200 ? json(cardOf(layout)) : json({ status: cardStatus, errorCode: 'ECR-DOC-0404', title: 'x' }, cardStatus);
  }

  return json(null);
}

/** Opens the document as a person does and waits until it asks for nothing more. */
async function open(search: string, layout: string, tableCount = 5): Promise<readonly string[]> {
  requested.length = 0;
  // Without the observer the shown table is mounted at once (jsdom has no layout).
  vi.stubGlobal('IntersectionObserver', undefined);
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    requested.push(url.replace('/api/v1/', ''));

    // The calendar comes after the card and the tables, as on the live system: until then the anchor month is not known.
    if (url.includes('/periods')) await new Promise((resolve) => setTimeout(resolve, 400));

    if (url.endsWith('/opening') && openingDelayMs > 0) {
      await new Promise((resolve) => setTimeout(resolve, openingDelayMs));
      openingAnswered = true;
    }

    return answer(url, layout, tableCount);
  }));
  const client = createQueryClient();
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[`/documents/1${search}`]}>
        <QueryClientProvider client={client}>
          <Routes>
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
  await waitFor(() => expect(
    cardStatus === 200
      ? requested.some((url) => url.endsWith('/compact') || url.includes('/compact?rows'))
      : document.querySelector('[role="alert"], h1') !== null,
  ).toBe(true), { timeout: 30_000 });
  let seen = -1;
  for (let turn = 0; turn < 8 && seen !== requested.length; turn += 1) {
    seen = requested.length;
    await new Promise((resolve) => setTimeout(resolve, 1500));
  }

  return [...requested];
}

const duplicates = (urls: readonly string[]): string[] => urls.filter((url, index) => urls.indexOf(url) !== index);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  openingStatus = 200;
  openingDelayMs = 0;
  openingHasMonth = true;
  cardStatus = 200;
  openingAnswered = false;
});

describe('opening a document: which requests go', () => {
  it('year document by a link to a month: nothing but the card and the table list is asked for that month', async () => {
    const urls = await open(`?periodKey=${String(Month)}`, 'YearWithMonthColumns');

    const ofMonth = urls.filter((url) => url.includes(`periodKey=${String(Month)}`) || url.includes(`/tables/${String(Month)}`));
    expect(ofMonth.sort()).toEqual([`documents/1/tables?periodKey=${String(Month)}`, `documents/1?periodKey=${String(Month)}`]);
    // F389: the summary of the whole list is the dearest question of the list; the page of a document has nothing to ask it for.
    expect(urls.filter((url) => url.startsWith('documents/summary'))).toEqual([]);
    // The anchor itself is loaded completely, as when it is opened directly.
    const ofAnchor = (all: readonly string[]): string[] => all.filter((url) => !ofMonth.includes(url)).map((url) => url.replace(/submission-targets?.*/, 'targets'));
    cleanup();
    const direct = await open(`?periodKey=${String(Anchor)}`, 'YearWithMonthColumns');
    expect([...new Set(ofAnchor(urls))].sort()).toEqual([...new Set(ofAnchor(direct))].sort());
  }, SlowEnvTimeout);

  it.each([
    ['year', 'YearWithMonthColumns', Anchor, '&year=true'],
    ['copy per month', 'PerMonthCopies', Month, ''],
  ])('%s: the check result is read once, and no request goes twice', async (_name, layout, periodKey, year) => {
    const urls = await open(`?periodKey=${String(periodKey)}`, layout);

    expect(urls.filter((url) => url.includes('/validation'))).toEqual([`documents/1/validation?periodKey=${String(periodKey)}${year}`]);
    expect(duplicates(urls)).toEqual([]);
  }, SlowEnvTimeout);

  it.each([
    ['year', 'YearWithMonthColumns'],
    ['copy per month', 'PerMonthCopies'],
  ])('C06, %s: a link without a month asks once for the month, the calendar, the card and the tables, and then for the table', async (_name, layout) => {
    const opened = opensOn(layout);
    const urls = await open('', layout);

    const ofDocument = urls.filter((url) => url.startsWith('documents/1') || url.startsWith('projects/1/periods'));
    expect(ofDocument[0]).toBe('documents/1/opening');
    // Which of them goes first is the matter of `requestLane`, which is off in vitest and has a test of its own.
    expect(ofDocument.filter((url) => /\/compact/.test(url) && !url.includes('submission-targets'))[0]).toMatch(new RegExp(`^documents/1/tables/${String(opened)}\\d\\d/compact`));
    expect(urls.filter((url) => /^(documents\/1(\/tables)?(\?|$)|projects\/1\/periods)/.test(url))).toEqual([]);
    expect(duplicates(urls)).toEqual([]);
  }, SlowEnvTimeout);

  it('C06: the read of the opening fails: the page finds the month by itself', async () => {
    openingStatus = 500;
    const urls = await open('', 'PerMonthCopies');

    expect(urls).toContain(`documents/1/tables?periodKey=${String(Month)}`);
    expect(urls.filter((url) => url.endsWith('/opening'))).toHaveLength(1);
    // Today is no month of this project: the nearest one, January, is not where the link leads.
    expect(urls.filter((url) => url.includes(String(Anchor)))).toEqual([]);
  }, SlowEnvTimeout);

  it('C06: a late answer does not put older parts over what the page has read meanwhile', async () => {
    openingDelayMs = 12_000;
    await open('', 'PerMonthCopies');
    await waitFor(() => expect(openingAnswered).toBe(true), { timeout: 30_000 });
    await new Promise((resolve) => setTimeout(resolve, 300));

    expect(document.body.textContent).toContain('DOC-0001');
    expect(document.body.textContent).not.toContain('DOC-OF-OPENING');
  }, SlowEnvTimeout);

  it('C06: no current month: the calendar that came is not asked for again', async () => {
    openingHasMonth = false;
    const urls = await open('', 'PerMonthCopies');

    expect(urls.filter((url) => url.startsWith('projects/1/periods'))).toEqual([]);
  }, SlowEnvTimeout);

  it('C06: a document that is not there: the person sees the refusal, not the grey field of a page that waits', async () => {
    openingStatus = 404;
    cardStatus = 404;
    await open('', 'PerMonthCopies');

    expect(document.querySelector('[data-document-period-pending]')).toBeNull();
    expect(document.querySelector('[role="alert"], h1')).not.toBeNull();
  }, SlowEnvTimeout);

  it('the number of requests does not grow with the number of tables', async () => {
    const few = await open(`?periodKey=${String(Anchor)}`, 'YearWithMonthColumns', 5);
    cleanup();
    const many = await open(`?periodKey=${String(Anchor)}`, 'YearWithMonthColumns', 50);

    expect(many.length).toBe(few.length);
  }, SlowEnvTimeout);
});
