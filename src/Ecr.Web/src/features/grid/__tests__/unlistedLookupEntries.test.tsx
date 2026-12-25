import type { ReactNode } from 'react';
import { describe, expect, it, vi, beforeEach } from 'vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { renderHook, waitFor } from '@testing-library/react';
import { h } from '@revolist/revogrid';
import type { ColumnDto, RegistryEntryDto, TableSliceDto } from '@/api/types';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';
import { lookupCellDisplay } from '../LookupCellEditor';
import { unlistedEntryLabel, unlistedIdsOf, unlistedLabelsOf, useUnlistedLookupLabels } from '../unlistedLookupEntries';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch,
}));

/**
 * PS-P2 (D-PS-6): a closed reference entry that is not in the list for the date, while the cell
 * holds its id - shows the name with a "closed" mark, not the raw id.
 */

function entry(id: number, display: string): RegistryEntryDto {
  return { id, code: `E${String(id)}`, display, parentEntryId: null, validFrom: null, validTo: null };
}

function detail(id: number, name: string, validTo: string | null) {
  return {
    id,
    code: `E${String(id)}`,
    displayL10n: { values: { en: name, ru: name, kz: name } },
    parentEntryId: null,
    validFrom: null,
    validTo,
    values: {},
  };
}

describe('unlistedIdsOf', () => {
  it('віддає лише числові id, яких немає в переліку; без дублів, за зростанням', () => {
    const entries = [entry(1, 'A'), entry(2, 'B')];

    expect(unlistedIdsOf([1, '2', '9', 9, 5, null, '', 'abc', 1.5, 0, -3], entries)).toEqual([5, 9]);
  });

  it('перелік ще їде (undefined) — нічого не добирається', () => {
    expect(unlistedIdsOf([9], undefined)).toEqual([]);
  });

  it('gives every value, however many: what is left out would stand as «…» for good', () => {
    const many = Array.from({ length: 500 }, (_, i) => i + 1);

    expect(unlistedIdsOf(many, [])).toHaveLength(500);
  });
});

describe('unlistedEntryLabel', () => {
  it('запис із кінцем чинності — назва з позначкою «закрито»', () => {
    expect(unlistedEntryLabel(detail(5, 'Старий', '2026-01-01'))).toBe('⟦grid.lookupClosedEntry (name=Старий)⟧');
  });

  it('без кінця чинності — просто назва', () => {
    expect(unlistedEntryLabel(detail(5, 'Майбутній', null))).toBe('Майбутній');
  });
});

describe('lookupCellDisplay з підписами закритих', () => {
  it('запис у переліку — назва; закритий — підпис; невідомий — «…», а не номер', () => {
    const entries = [entry(1, 'Казахстан')];
    const unlisted = new Map([[5, 'Старий (закрито)']]);

    expect(lookupCellDisplay(1, entries, unlisted)).toBe('Казахстан');
    expect(lookupCellDisplay(5, entries, unlisted)).toBe('Старий (закрито)');
    // Never the identifier (owner 23.12, fx-head-preview-raw-codes): «…» until its name is there.
    expect(lookupCellDisplay(7, entries, unlisted)).toBe('…');
    expect(unlistedLabelsOf(Object.assign(new Map(), { refused: [{ registryId: 1, id: 7 }] })).get(1)?.get(7)).toBe('⟦grid.nameUnknown⟧');
  });
});

describe('gridColumns — закритий запис у комірці', () => {
  const lookupColumn: ColumnDto = {
    id: 1,
    code: 'C1',
    header: 'Країна',
    dataType: 'Lookup',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: 7,
    unitId: null,
    unitSymbol: null,
  };
  const slice: TableSliceDto = {
    tableInstanceId: 1,
    periodKey: 202609,
    columns: [lookupColumn],
    rows: [],
    cellPermissions: {},
    cellConfirmations: {},
  };

  it('cellTemplate показує підпис закритого запису, а перелік вибору його не містить', () => {
    const entries = [entry(1, 'Казахстан')];
    const columns = gridColumns(
      slice,
      false,
      NoLocalFlags,
      {},
      { blocked: new Map(), warning: new Map() },
      new Map(),
      new Map([[7, entries]]),
      new Map(),
      new Set(),
      null,
      null,
      new Set(),
      new Map([[7, new Map([[5, 'Старий (закрито)']])]]),
    );
    const template = columns.find((c) => c.prop === 'C1')?.cellTemplate as (
      hh: unknown,
      props: { value?: unknown },
    ) => unknown;

    expect(template(h, { value: 5 })).toBe('Старий (закрито)');
    expect(template(h, { value: 1 })).toBe('Казахстан');
    // Choice: the `entries` list did not change - the closed one is not there.
    expect(entries.map((e) => e.id)).toEqual([1]);
  });
});

describe('useUnlistedLookupLabels', () => {
  // In braces: a function that is returned would be called as the cleanup of the test.
  beforeEach(() => {
    apiFetch.mockReset();
  });

  /** One client for all renders of a test. */
  function keptWrapper() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    return ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  }

  let wrapper = keptWrapper();
  beforeEach(() => {
    wrapper = keptWrapper();
  });

  /** Names of the asked entries, as the server gives them; an id above 1000 is not given. */
  function answerNames(): void {
    apiFetch.mockImplementation((url: string) =>
      Promise.resolve(
        new URL(url, 'http://x').searchParams.getAll('ids').map(Number).filter((id) => id <= 1000).map((id) => detail(id, `Entry ${String(id)}`, '2026-01-01')),
      ),
    );
  }

  const idsUpTo = (last: number): number[] => Array.from({ length: last }, (_, i) => i + 1);

  it('добирає закритий запис за id', async () => {
    answerNames();
    const requests = [{ registryId: 7, code: 'COUNTRY', ids: [5] }];

    const { result } = renderHook(() => useUnlistedLookupLabels(requests), { wrapper });

    await waitFor(() => expect(result.current.get(7)?.get(5)).toBe('⟦grid.lookupClosedEntry (name=Entry 5)⟧'));
    expect(apiFetch.mock.calls).toEqual([['/api/v1/registries/COUNTRY/entries/names?ids=5']]);
  });

  it('asks the names of a screen in one request; an entry that is not given is told in words', async () => {
    answerNames();
    const requests = [{ registryId: 7, code: 'COUNTRY', ids: [...idsUpTo(100), 5000] }];

    const { result } = renderHook(() => useUnlistedLookupLabels(requests), { wrapper });

    await waitFor(() => expect(result.current.get(7)?.get(100)).toBe('⟦grid.lookupClosedEntry (name=Entry 100)⟧'));
    expect(result.current.get(7)?.get(5000)).toBe('⟦grid.nameUnknown⟧');
    expect(apiFetch).toHaveBeenCalledTimes(1);
  });

  it('more names than one request may ask for go in several requests, and all come', async () => {
    answerNames();
    const requests = [{ registryId: 7, code: 'COUNTRY', ids: idsUpTo(450) }];

    const { result } = renderHook(() => useUnlistedLookupLabels(requests), { wrapper });

    await waitFor(() => expect(result.current.get(7)?.size).toBe(450));
    expect(apiFetch.mock.calls.map(([url]) => String(url).split('ids=').length - 1)).toEqual([100, 100, 100, 100, 50]);
    // A web server in front takes 2,048 characters of a query by default; identifiers may have ten digits.
    const longest = Math.max(...apiFetch.mock.calls.map(([url]) => String(url).split('ids=').length - 1)) * '&ids=1234567890'.length;
    expect(longest).toBeLessThan(2_048);
  });

  it('one answer that failed by chance is asked again; a refusal is not', async () => {
    answerNames();
    apiFetch.mockImplementationOnce(() => Promise.reject(Object.assign(new Error('busy'), { problem: { status: 503 } })));
    const { result } = renderHook(() => useUnlistedLookupLabels([{ registryId: 7, code: 'COUNTRY', ids: [5, 6] }]), { wrapper });
    await waitFor(() => expect(result.current.get(7)?.get(6)).toBe('⟦grid.lookupClosedEntry (name=Entry 6)⟧'), { timeout: 5000 });
    expect(result.current.get(7)?.get(5)).toBe('⟦grid.lookupClosedEntry (name=Entry 5)⟧');
    expect(apiFetch).toHaveBeenCalledTimes(2);

    apiFetch.mockReset();
    apiFetch.mockImplementation(() => Promise.reject(Object.assign(new Error('no right'), { problem: { status: 403 } })));
    const refused = renderHook(() => useUnlistedLookupLabels([{ registryId: 8, code: 'OTHER', ids: [5] }]), { wrapper });
    await waitFor(() => expect(refused.result.current.get(8)?.get(5)).toBe('⟦grid.nameUnknown⟧'), { timeout: 5000 });
    await new Promise((done) => setTimeout(done, 1_500));
    expect(apiFetch).toHaveBeenCalledTimes(1);
  });

  it('keeps the names: when more rows come, only the new ones are asked', async () => {
    answerNames();
    const { result, rerender } = renderHook(({ requests }) => useUnlistedLookupLabels(requests), {
      wrapper: keptWrapper(),
      initialProps: { requests: [{ registryId: 7, code: 'COUNTRY', ids: idsUpTo(3) }] },
    });
    await waitFor(() => expect(result.current.get(7)?.size).toBe(3));

    rerender({ requests: [{ registryId: 7, code: 'COUNTRY', ids: idsUpTo(5) }] });
    await waitFor(() => expect(result.current.get(7)?.size).toBe(5));

    expect(apiFetch.mock.calls.at(-1)).toEqual(['/api/v1/registries/COUNTRY/entries/names?ids=4&ids=5']);
    expect(apiFetch).toHaveBeenCalledTimes(2);
  });

  it('право з ролі на проєкт документа — запит несе accessDocumentId', async () => {
    answerNames();
    const requests = [{ registryId: 7, code: 'COUNTRY', ids: [5] }];

    const { result } = renderHook(() => useUnlistedLookupLabels(requests, 96), { wrapper });

    await waitFor(() => expect(result.current.get(7)?.get(5)).toBe('⟦grid.lookupClosedEntry (name=Entry 5)⟧'));
    expect(apiFetch).toHaveBeenCalledWith('/api/v1/registries/COUNTRY/entries/names?ids=5&accessDocumentId=96');
  });
});
