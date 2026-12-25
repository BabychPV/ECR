import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ColumnDto, RowDto } from '@/api/types';
import { copiedTextOf, unnamedColumnOf } from '../../listClipboard';
import { namesForCopy } from '../copyNames';

/** Rows a copy reads by itself may hold entries that no list has (closed): their names are read too, never «…» or a number. */
const column = { code: 'PERMIT', header: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 8 } as ColumnDto;
const rows = [{ cells: { PERMIT: 31 } }, { cells: { PERMIT: 39 } }, { cells: { PERMIT: 40 } }, { cells: {} }] as unknown as RowDto[];
const names = { entries: new Map([[8, [{ id: 31, code: 'A', display: 'Open one', parentEntryId: null, validFrom: null, validTo: null }]]]), units: undefined, unlisted: new Map() };
const asked: string[] = [];

/** One request for all names; the entry 40 is gone, so it is not in the answer. */
function serve(status: number): void {
  asked.length = 0;
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    asked.push(String(input));
    const body = status === 200 ? [{ id: 39, code: 'C', displayL10n: { values: { en: 'Closed one' } }, validFrom: null, validTo: '2026-01-31' }] : { title: 'x', status };

    return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }));
  }));
}

const read = () => namesForCopy(new QueryClient(), [column], rows, [{ id: 8, code: 'PERMITS' }], names, null);

afterEach(() => vi.unstubAllGlobals());

describe('the names of a copy', () => {
  it('those that are in no list are read; an entry that is gone is said as in its cell', async () => {
    expect(unnamedColumnOf([column], rows, names)).toBe('Permit');
    serve(200);
    const all = await read();
    expect(asked).toEqual(['/api/v1/registries/PERMITS/entries/names?ids=39&ids=40']);
    expect(rows.map((row) => copiedTextOf(column, all)(row.cells['PERMIT']))).toEqual(['Open one', '⟦grid.lookupClosedEntry (name=Closed one)⟧', '⟦grid.nameUnknown⟧', '']);
    expect(unnamedColumnOf([column], rows, all)).toBeNull();
  });

  it('101 names go in two requests, and each entry is asked for once', async () => {
    const sent: number[][] = [];
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const ids = new URL(String(input), 'http://localhost').searchParams.getAll('ids').map(Number);
      sent.push(ids);
      const body = ids.map((id) => ({ id, code: `C${String(id)}`, displayL10n: { values: { en: `Closed ${String(id)}` } }, validFrom: null, validTo: '2026-01-31' }));

      return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }));
    const wanted = Array.from({ length: 101 }, (_, index) => 1000 + index);

    // Every entry stands in two rows.
    const many = [...wanted, ...wanted].map((id) => ({ cells: { PERMIT: id } })) as unknown as RowDto[];
    const all = await namesForCopy(new QueryClient(), [column], many, [{ id: 8, code: 'PERMITS' }], names, null);

    expect(sent.map((ids) => ids.length)).toEqual([100, 1]);
    expect(sent.flat()).toEqual(wanted);
    expect(many.map((row) => copiedTextOf(column, all)(row.cells['PERMIT']))).toEqual(
      [...wanted, ...wanted].map((id) => `⟦grid.lookupClosedEntry (name=Closed ${String(id)})⟧`));
  });

  it('no right to the registry: each of its entries is said as in its cell', async () => {
    serve(403);
    const all = await read();
    expect(rows.map((row) => copiedTextOf(column, all)(row.cells['PERMIT']))).toEqual(['Open one', '⟦grid.nameUnknown⟧', '⟦grid.nameUnknown⟧', '']);
  });

  it('the server does not answer: the copy fails and says so, it gives no half of the names', async () => {
    serve(500);
    await expect(read()).rejects.toThrow();
  });
});
