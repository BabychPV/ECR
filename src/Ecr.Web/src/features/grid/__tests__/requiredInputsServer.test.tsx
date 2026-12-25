import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { DocumentTableDto } from '@/api/types';
import { needsInputCells } from '../needsInput';
import { allNeedsInput, needsInputSummary, resetNeedsInput } from '../needsInputStore';
import { getRequiredInputsFromDocument } from '../requiredInputsBatch';
import { isRequiredInputsRefusal, refreshRequiredInputsAfterSave, requiredInputsKey } from '../requiredInputsServer';
import { SheetTables } from '../SheetTables';

vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId }: { tableInstanceId: number }) => <div data-testid={`grid-${String(tableInstanceId)}`} />,
}));

/**
 * ✎ DOCUX L6-client (contract doc-ux-server `GET …/tables/{id}/required-inputs`): the counter, F8 and "Submit" see the empty
 * required inputs of ALL rows and ALL tables of the sheet (including those not yet mounted by scrolling); the grid model takes the same
 * list; after saving a row from the list — it is re-read; a submission refusal due to inputs — is not a toast but a jump.
 */
function table(id: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    maxDynamicRows: null,
    sheetCode: 'S',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'S' } },
    sheetOrdinal: 0,
    tableCode: `T${String(id)}`,
    tableDefId: id * 10,
    tableInstanceId: id,
    tableNameL10n: { values: { en: `T${String(id)}` } },
    tableOrdinal: id,
  } as unknown as DocumentTableDto;
}

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

afterEach(() => {
  resetNeedsInput();
  vi.unstubAllGlobals();
});

describe('required-inputs сервера', () => {
  it.each([
    ['a sheet copy just added', 9],
    ['a table of another template version the document was moved to', 21],
  ])('F58: a table the document list does not know yet (%s) - saving its row is not an error', async (_case, added) => {
    vi.stubGlobal('fetch', vi.fn(async () => json({ periodKey: 202606, tables: [{ tableInstanceId: 7, total: 0, truncated: false, cells: [] }] })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    // The list of the document was read before the table was there.
    await client.fetchQuery({ queryKey: requiredInputsKey(1, 7), queryFn: () => getRequiredInputsFromDocument(client, 1, 202606, 7) });
    await client.fetchQuery({ queryKey: requiredInputsKey(1, added), queryFn: () => getRequiredInputsFromDocument(client, 1, 202606, added) });
    expect(client.getQueryData(requiredInputsKey(1, added))).toBeNull();

    // Runs inside the save, after the server's 200: a throw here is shown as "The server rejected this change".
    expect(() => refreshRequiredInputsAfterSave(client, 1, added, ['r1'], ['A'])).not.toThrow();
  });

  it('незмонтовані таблиці аркуша — їхні порожні обов’язкові входи в обході аркуша (Submit, F8); обрізаний перелік — «не перевірено до кінця»', async () => {
    // ✎ perf-missing-inputs-panel: ONE document request per period for all tables (before — one request per table).
    const fetched: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        fetched.push(url);
        if (url.endsWith('/documents/1/required-inputs?periodKey=202609')) {
          return json({ periodKey: 202609, tables: [
            { tableInstanceId: 7, total: 2, truncated: false, cells: [
              { rowKey: 'r1', columnCode: 'FUEL', level: 'block', methodologies: ['M1'], message: 'm', derived: false },
              { rowKey: 'r9', columnCode: 'QTY', level: 'warn', methodologies: ['M2'], message: 'm', derived: false },
            ] },
            // Response ceiling: table 8's list is truncated — it is "not fully checked".
            { tableInstanceId: 8, total: 900, truncated: true, cells: [] },
          ] });
        }
        throw new Error(`unexpected ${url}`);
      }),
    );
    // There is no scroll observer — no table is mounted.
    vi.stubGlobal('IntersectionObserver', class { observe(): void {} unobserve(): void {} disconnect(): void {} });

    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <SheetTables documentId={1} periodKey={202609} readOnly={false} tables={[table(7), table(8)]} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await waitFor(() => expect(needsInputSummary()).toMatchObject({ count: 2, blocking: 1, unmountedTables: 1 }));
    expect(allNeedsInput().map((entry) => `${String(entry.table.tableInstanceId)}:${entry.cell.rowKey}:${entry.cell.level}`)).toEqual(['7:r1:block', '7:r9:warn']);
    // Mutation "request per table back" — red: there is one request, and it is a document request, not a table one.
    expect(fetched.filter((url) => url.includes('required-inputs'))).toEqual(['/api/v1/documents/1/required-inputs?periodKey=202609']);
  });

  it('модель сітки бере перелік сервера (рядки, яких не правили); набране значення знімає позначку одразу', () => {
    const base = {
      columns: [{ code: 'FUEL', isRequired: false }],
      rows: [{ rowKey: 'r1', rowKind: 'Item' }],
      blocked: [],
      warnings: [],
      issues: [],
      editable: () => true,
      server: [{ rowKey: 'r1', columnCode: 'FUEL', level: 'block', methodologies: ['M1'] }],
    };
    expect(needsInputCells({ ...base, shown: [{ __rowKey: 'r1' }] }).map((cell) => `${cell.level}:${cell.source}`)).toEqual(['block:methodology']);
    expect(needsInputCells({ ...base, shown: [{ __rowKey: 'r1', FUEL: 'Diesel' }] })).toHaveLength(0);
  });

  it('збережено рядок із переліку — перелік таблиці перечитується; інший рядок — ні', () => {
    const client = new QueryClient();
    client.setQueryData(requiredInputsKey(1, 7), { tableInstanceId: 7, total: 1, truncated: false, cells: [{ rowKey: 'r1', columnCode: 'A', level: 'block', methodologies: [], message: '', derived: false }] });
    refreshRequiredInputsAfterSave(client, 1, 7, ['r2']);
    expect(client.getQueryState(requiredInputsKey(1, 7))?.isInvalidated).toBe(false);
    refreshRequiredInputsAfterSave(client, 1, 7, ['r1']);
    expect(client.getQueryState(requiredInputsKey(1, 7))?.isInvalidated).toBe(true);
  });

  it('perf-missing-inputs-panel: таблиці, що питають разом, ділять ОДИН запит документа; таблиці немає в переліку — null («не перевірено»)', async () => {
    const fetchSpy = vi.fn(async () =>
      json({ periodKey: 202609, tables: [{ tableInstanceId: 7, total: 0, truncated: false, cells: [] }] }),
    );
    vi.stubGlobal('fetch', fetchSpy);
    const client = new QueryClient();
    const [seven, missing] = await Promise.all([
      getRequiredInputsFromDocument(client, 1, 202609, 7),
      getRequiredInputsFromDocument(client, 1, 202609, 99),
    ]);
    expect(seven).toMatchObject({ tableInstanceId: 7, total: 0 });
    expect(missing).toBeNull();
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it('perf-missing-inputs-panel: після збереження (інвалідовано лише таблицю) — запит таблиці; «перечитати все» (і документ) — знову один запит документа', async () => {
    const fetched: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        fetched.push(url);
        return url.includes('/tables/')
          ? json({ tableInstanceId: 7, total: 0, truncated: false, cells: [] })
          : json({ periodKey: 202609, tables: [{ tableInstanceId: 7, total: 1, truncated: false, cells: [] }] });
      }),
    );
    const client = new QueryClient();
    const options = { queryKey: requiredInputsKey(1, 7), queryFn: () => getRequiredInputsFromDocument(client, 1, 202609, 7) };
    await client.fetchQuery(options);
    // A row from the list was saved: `refreshRequiredInputsAfterSave` invalidates only the table.
    await client.invalidateQueries({ queryKey: requiredInputsKey(1, 7), exact: true });
    await client.fetchQuery(options);
    // Submission refusal: `refreshAllRequiredInputs` invalidates the document too.
    await client.invalidateQueries({ queryKey: ['required-inputs', 1] });
    await client.fetchQuery(options);
    expect(fetched).toEqual([
      '/api/v1/documents/1/required-inputs?periodKey=202609',
      '/api/v1/documents/1/tables/7/required-inputs',
      '/api/v1/documents/1/required-inputs?periodKey=202609',
    ]);
  });
  it('R3 F2 AC-5: збережено колонку статусу (Running ↔ Inactive) — перелік перечитується, навіть якщо рядка в ньому не було', () => {
    const client = new QueryClient();
    client.setQueryData(requiredInputsKey(1, 7), { tableInstanceId: 7, total: 0, truncated: false, cells: [], exclusionColumns: ['Land_Status'] });
    refreshRequiredInputsAfterSave(client, 1, 7, ['r9'], ['Volume']);
    expect(client.getQueryState(requiredInputsKey(1, 7))?.isInvalidated).toBe(false);
    refreshRequiredInputsAfterSave(client, 1, 7, ['r9'], ['Land_Status']);
    expect(client.getQueryState(requiredInputsKey(1, 7))?.isInvalidated).toBe(true);
  });

  it('відмова подання через порожні входи — розпізнана (ECR-SUB-4221 validationBlocked, ECR-CALC-0437); інші — ні', () => {
    const refusal = (code: string, messageKey: string): EcrApiError =>
      new EcrApiError({ status: 422, title: 't', errorCode: code, extensions2: { messageKey } } as never);
    expect(isRequiredInputsRefusal(refusal('ECR-SUB-4221', 'err.ECR-SUB-4221.validationBlocked'))).toBe(true);
    expect(isRequiredInputsRefusal(refusal('ECR-CALC-0437', 'x'))).toBe(true);
    expect(isRequiredInputsRefusal(refusal('ECR-SUB-4221', 'err.ECR-SUB-4221.orphanedRows'))).toBe(false);
    expect(isRequiredInputsRefusal(new Error('x'))).toBe(false);
  });
});
