import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { TableResultsDto } from '@/api/types';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { emptyColumnDraft, type ColumnDraft } from '../column';
import { saveColumn } from '../columnApi';
import { ColumnResultField } from '../ColumnResultField';

/** fx-column-shows-result: the author chooses the result of a month column; the form says what will happen with the column. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);
const name = (en: string) => ({ values: { en } });
const column = (columnCode: string, monthNumber: number, result: string | null, isChosen: boolean, headerGroupId: number | null = null) => ({
  columnCode,
  columnNameL10n: name(`Column ${columnCode}`),
  monthNumber,
  headerGroupId,
  headerGroupNameL10n: headerGroupId === null ? null : name('Gases'),
  result,
  isChosen,
});

const Results: TableResultsDto = {
  canChoose: true,
  available: [
    { result: 'CO2', unitCode: 't', methodologyNameL10n: name('Burning of gas') },
    { result: 'SOOT', unitCode: 't', methodologyNameL10n: name('Burning of gas') },
    { result: 'SOOT', unitCode: 't', methodologyNameL10n: name('Burning of oil') },
  ],
  columns: [column('JAN', 1, 'CO2', true, 5), column('FEB', 2, null, false, 5), column('MAR', 3, null, false, 5), column('CO2_M04', 4, 'CO2', false)],
};

const Units = [{ id: 1, code: 't', dimensionCode: 'Mass' }, { id: 2, code: 'kg_per_m3', dimensionCode: 'MassPerVolume' }];

const latest: { draft: ColumnDraft | null } = { draft: null };

function Harness({ code, month }: { readonly code: string; readonly month: number | null }): JSX.Element {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false } } }));
  const [draft, setDraft] = useState<ColumnDraft>({
    ...emptyColumnDraft(1),
    code,
    headerL10n: { en: code },
    dataType: 'Calculated',
    monthNumber: month,
    isNew: false,
  });
  latest.draft = draft;
  return (
    <TestProviders>
      <QueryClientProvider client={client}>
        <ColumnResultField templateVersionId={7} tableId={9} draft={draft} disabled={false} onChange={setDraft} />
        <button type="button" onClick={() => setDraft({ ...draft, monthNumber: 6 })}>
          June
        </button>
        <button type="button" onClick={() => setDraft({ ...draft, monthNumber: null })}>
          No month
        </button>
      </QueryClientProvider>
    </TestProviders>
  );
}

const state = (): string | null | undefined => document.querySelector('[data-result-state]')?.getAttribute('data-result-state');
const field = (): HTMLInputElement => screen.getByRole('textbox', { name: 'Shows result' });

async function open(code: string, month: number | null, results: TableResultsDto = Results): Promise<void> {
  fetchMock.mockImplementation((path: string) => Promise.resolve((path === '/api/v1/units' ? Units : results) as never));
  render(<Harness code={code} month={month} />);
  await screen.findByRole('textbox', { name: 'Shows result' });
}

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('ColumnResultField', () => {
  it('says what happens with each choice: nothing, one methodology, several, a name nobody has', async () => {
    await open('FEB', 2);
    expect(state()).toBe('none');

    fireEvent.change(field(), { target: { value: 'co2' } });
    expect(state()).toBe('connects');
    expect(document.body.textContent).toContain('connected to “Burning of gas” by itself');

    fireEvent.change(field(), { target: { value: 'SOOT' } });
    expect(state()).toBe('several');
    expect(document.body.textContent).toContain('Burning of gas, Burning of oil');

    fireEvent.change(field(), { target: { value: 'DUST' } });
    expect(state()).toBe('unknown');
    expect(document.body.textContent).toContain('stays empty until such a methodology is published');
    expect(document.body.textContent).not.toContain('⟦');
  });

  it('the list names the unit of a result as every page does; a unit of no catalogue by its code', async () => {
    await open('NEW', 3, {
      ...Results,
      available: [
        { result: 'DENSITY', unitCode: 'kg_per_m3', methodologyNameL10n: name('Burning of gas') },
        { result: 'OTHER', unitCode: 'made_up', methodologyNameL10n: name('Burning of gas') },
      ],
    });
    fireEvent.click(field());

    await waitFor(() => expect(screen.getByText('DENSITY, kg/m³')).toBeTruthy());
    expect(screen.getByText('OTHER, made_up')).toBeTruthy();
  });

  it('an empty field works by the code of the column, and an untouched one sends nothing', async () => {
    await open('CO2_M04', 4);

    expect(field().value).toBe('');
    expect(field().placeholder).toBe('By the code of the column: CO2');
    expect(state()).toBe('connects');
    expect(latest.draft?.result).toBeNull();
  });

  it('another column with the same result in the same month is named', async () => {
    await open('NEW', 1);
    fireEvent.change(field(), { target: { value: 'CO2' } });

    expect(state()).toBe('taken');
    expect(document.body.textContent).toContain('January: “CO2” is already shown by the column “Column JAN”');
  });

  it('one press gives the result to the other months of the group; a group with a month twice does not offer it', async () => {
    await open('FEB', 2);
    fireEvent.change(field(), { target: { value: 'DUST' } });
    expect(document.querySelector('[data-result-group]')?.getAttribute('data-result-group')).toBe('2');
    fireEvent.click(screen.getByRole('button', { name: 'Set the same result for them' }));
    expect(latest.draft?.result).toEqual({ name: 'DUST', wholeGroup: true });
    expect(screen.getByRole('status').textContent).toContain('They get the same result when you save');
    expect(screen.queryByRole('button', { name: /same result/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(latest.draft?.result).toEqual({ name: 'DUST', wholeGroup: false });
    expect(screen.getByRole('button', { name: 'Set the same result for them' })).toBeTruthy();
    cleanup();

    await open('FEB', 2, { ...Results, columns: [column('FEB', 2, null, false, 5), column('FEB_2', 2, null, false, 5)] });
    fireEvent.change(field(), { target: { value: 'DUST' } });
    expect(document.querySelector('[data-result-group]')).toBeNull();
  });

  it('a stored choice follows the month of the column, and goes away with it', async () => {
    await open('JAN', 1);
    expect(field().value).toBe('CO2');
    fireEvent.click(screen.getByRole('button', { name: 'June' }));
    await waitFor(() => expect(latest.draft?.result).toEqual({ name: 'CO2', wholeGroup: false }));
    cleanup();

    await open('JAN', 1);
    fireEvent.click(screen.getByRole('button', { name: 'No month' }));
    await waitFor(() => expect(latest.draft?.result).toEqual({ name: '', wholeGroup: false }));
    expect(field().disabled).toBe(true);
    expect(field().placeholder).toBe('Choose a month first');
  });

  it('there is no field in a table without months in columns', async () => {
    fetchMock.mockImplementation((path: string) => Promise.resolve((path === '/api/v1/units' ? Units : { canChoose: false, available: [], columns: [] }) as never));
    render(<Harness code="FEB" month={2} />);
    await waitFor(() => expect(document.querySelector('[data-column-result="pending"]')).toBeNull());
    expect(screen.queryByRole('textbox')).toBeNull();
  });

  it('the choice is written after the column, and only when it was touched', async () => {
    fetchMock.mockResolvedValue({} as never);
    const draft: ColumnDraft = { ...emptyColumnDraft(1), code: 'FEB', dataType: 'Calculated', monthNumber: 2 };
    await saveColumn(7, 9, draft);
    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual(['/api/v1/template-versions/7/tables/9/columns/FEB']);

    fetchMock.mockClear();
    await saveColumn(7, 9, { ...draft, result: { name: ' CO2 ', wholeGroup: true } });
    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
      '/api/v1/template-versions/7/tables/9/columns/FEB',
      '/api/v1/template-versions/7/tables/9/columns/FEB/result',
    ]);
    expect(fetchMock.mock.calls[1]?.[1]?.body).toBe('{"result":"CO2","wholeGroup":true}');
  });
});
