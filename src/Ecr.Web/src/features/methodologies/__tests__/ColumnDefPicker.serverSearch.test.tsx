import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import type { BindingRowDto } from '@/api/types';
import { testTheme } from '@/test/render';
import { ListUrl, pageOf, row, summary, SummaryUrl, templateVersion } from './bindingFixtures';

/**
 * F-03 and F-28 (fourth UX round): column selection searches ON THE SERVER by the entered
 * text and does not ask the server while the dialog is closed.
 *
 * ⛔ Reproduced on the stand: 5991 columns, the list was loaded once
 * (`limit=200`) and filtered in the browser — `EMISSION` did not make it into the
 * first 200, and the binding could not be made from the interface. And the methodology
 * page of a publisher made this same request every time and received `403`.
 */

const Strings: Record<string, string> = {
  'methodologies.bindings': 'Bindings',
  'methodologies.bindShowAll': 'Show all: {count}',
  'methodologies.addBinding': 'Add binding',
  'methodologies.columnDefId': 'Column',
  'methodologies.columnDefIdHint': 'The column that receives the output.',
  'methodologies.columnNotFound': 'No column matches.',
  'methodologies.outputCode': 'Output',
  'methodologies.outputCodeBindingHint': 'The output code of the methodology.',
  'methodologies.matchJson': 'Match',
  'methodologies.bindingMatchHint': 'Narrows the rows.',
  'methodologies.active': 'Active',
  'methodologies.noBindings': 'This methodology has no bindings',
  'methodologies.noBindingsHint': 'Without a binding, the calculation writes nothing.',
  'methodologies.save': 'Save',
  'methodologies.editFormula': 'Edit',
  'common.loading': 'Loading...',
  'state.errorTitle': 'The request failed',
  'state.emptyTitle': 'Nothing here yet',
  'common.retry': 'Retry',
};

const Emission = {
  id: 6017,
  code: 'EMISSION',
  headerL10n: { values: { en: 'Emission' } },
  tableDefId: 193,
  tableCode: 'TBL',
  sheetDefId: 1,
  sheetCode: 'SHEET',
  templateVersionId: 1,
};

function mockApi(rows: BindingRowDto[] = []): { searches: string[] } {
  const searches: string[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      if (url.endsWith(SummaryUrl)) {
        return json(summary(rows.length, rows.length === 0 ? [] : [templateVersion(4)]));
      }

      if (url.includes(ListUrl) && method === 'GET') {
        return json(pageOf(rows, url));
      }

      if (url.includes('/api/v1/column-defs/search') && method === 'GET') {
        const q = new URL(url, 'http://localhost').searchParams.get('q') ?? '';
        searches.push(q);

        // The server filters itself: an empty query gives "the first by code", among which
        // there is no EMISSION — exactly as on the stand.
        return json({ items: q.toUpperCase().includes('EMIS') ? [Emission] : [], part: null });
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );

  return { searches };
}

async function show(): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const { MethodologyBindingsPanel } = await import('../MethodologyContentPanels');

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MethodologyBindingsPanel methodologyId={1} editable />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ColumnDefPicker: серверний пошук колонки (F-03, F-28)', () => {
  /** Mutation: bring back the one-off `limit=200` without `q` — EMISSION does not appear. */
  it('введений текст іде на сервер як q, і знайдена колонка стає варіантом', async () => {
    const { searches } = mockApi();
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Add binding' }));

    const input = await screen.findByLabelText('Column');
    fireEvent.click(input);
    fireEvent.change(input, { target: { value: 'EMIS' } });

    expect(
      await screen.findByRole('option', { name: 'Emission (EMISSION) · SHEET/TBL' }, { timeout: 5000 }),
    ).toBeTruthy();
    expect(searches).toContain('EMIS');
  }, 60000);

  /** Mutation: put the request back into the panel (outside the dialog) — the search fires right after mounting. */
  it('поки діалог закрито, пошук колонок не запитується (F-28)', async () => {
    const { searches } = mockApi();
    await show();

    await screen.findByRole('button', { name: 'Add binding' });
    await waitFor(() => expect(screen.getByText('This methodology has no bindings')).toBeTruthy());

    expect(searches).toHaveLength(0);
  }, 60000);
});

/**
 * L9-40: editing a saved binding showed an EMPTY column field.
 *
 * ⛔ `value` is the column identifier (6017), and the default search (empty `q`)
 * returns the first by code, among which it is absent: without an option with such a `value`
 * Mantine drew the field as if no column were selected.
 *
 * Mutation proof: remove the synthetic `currentLabel` option from `options`
 * → the field is empty, the test is red.
 */
describe('ColumnDefPicker: правка збереженого рядка (L9-40)', () => {
  it('поле колонки показує код колонки й таблиці, хоч пошук її не повернув', async () => {
    mockApi([
      row(5, 'Automatic', { columnDefId: 6017, columnCode: 'EMISSION', tableDefId: 193, tableCode: 'TBL', outputCode: 'OUT' }),
    ]);
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Show all: 1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));

    const input = await screen.findByLabelText<HTMLInputElement>('Column');
    await waitFor(() => expect(input.value).toBe('EMISSION · TBL'));
  }, 60000);
});

