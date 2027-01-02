import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { renderHook, waitFor } from '@testing-library/react';
import type { JSX, ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { describeCatalogue, findInCatalogue } from '@/features/methodologyScript/api';
import type { CatalogueItemDto } from '../types';
import { useScriptCatalogue } from '../useScriptCatalogue';

/* F400: the editor asks the catalogue for all pages once, and for fields only of what is named or stopped at. Invented data. */
vi.mock('@/features/methodologyScript/api', () => ({ findInCatalogue: vi.fn(), describeCatalogue: vi.fn() }));

const names = { en: 'Demo', ru: 'Демо', kz: 'Демо' };
const registry = (code: string): CatalogueItemDto => ({
  address: `registry/${code}`, kind: 'registry', code, names, ownerNames: null, grain: 'entry', time: 'none', registryCode: code,
  script: { state: 'yes', insert: `REGCOUNT("${code}", true)`, reason: null }, dataset: { state: 'join', insert: null, reason: null },
});
const depth = {
  code: 'Depth', names, dataType: 'Number', unitCode: 'm', isKey: false, monthNumber: null, linksTo: null, role: null, sourceName: null, perSubstance: null,
};

function render(text: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { readonly children: ReactNode }): JSX.Element => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  return renderHook((props: { readonly text: string }) => useScriptCatalogue(props.text), { wrapper, initialProps: { text } });
}

beforeEach(() => {
  vi.mocked(findInCatalogue).mockReset();
  vi.mocked(describeCatalogue).mockReset();
  vi.mocked(findInCatalogue).mockImplementation((cursor) =>
    Promise.resolve({ items: [registry(cursor === null ? 'FIRST' : 'SECOND')], nextCursor: cursor === null ? 'registry/FIRST' : null, total: 2, notShown: 0, incomplete: false }),
  );
  vi.mocked(describeCatalogue).mockImplementation((addresses) =>
    Promise.resolve(addresses.map((address) => ({ address, found: true, item: registry(address.slice('registry/'.length)), fields: [depth], links: [] }))),
  );
});

describe('useScriptCatalogue', () => {
  it('reads every page, and describes only the registries the script names', async () => {
    const { result, rerender } = render('');
    await waitFor(() => expect(result.current.entries.map((entry) => entry.code)).toEqual(['FIRST', 'SECOND']));
    expect(describeCatalogue).not.toHaveBeenCalled();

    rerender({ text: 'var a = REGSUM("SECOND", ROW.Depth > 0, ROW.Depth) + REGCOUNT("MISSING", true);' });
    await waitFor(() => expect(result.current.entries[1]?.fields.map((field) => field.code)).toEqual(['Depth']));
    expect(vi.mocked(describeCatalogue).mock.calls).toEqual([[['registry/SECOND']]]);
    expect(result.current.entries[0]?.fields).toEqual([]);

    // More typing asks nothing new.
    rerender({ text: 'var ab = REGSUM("SECOND", ROW.Depth > 0, ROW.Depth);' });
    expect(describeCatalogue).toHaveBeenCalledTimes(1);
    expect(findInCatalogue).toHaveBeenCalledTimes(2);
  });

  it('a script that names more registries than one question takes has the fields of all of them', async () => {
    const codes = Array.from({ length: 120 }, (_, index) => `R${String(index)}`);
    vi.mocked(findInCatalogue).mockResolvedValue({ items: codes.map(registry), nextCursor: null, total: 120, notShown: 0, incomplete: false });
    const { result } = render(codes.map((code) => `REGCOUNT("${code}", true)`).join(' + '));

    await waitFor(() => expect(result.current.entries.filter((entry) => entry.fields.length === 1)).toHaveLength(120));
    expect(vi.mocked(describeCatalogue).mock.calls.map(([addresses]) => addresses.length)).toEqual([50, 50, 20]);
    expect(findInCatalogue).toHaveBeenCalledTimes(1);
  });

  it('a thing is described once, and stays as it is known when its fields cannot be read', async () => {
    const { result } = render('');
    await waitFor(() => expect(result.current.entries).toHaveLength(2));
    const [first, second] = result.current.entries;
    expect((await result.current.describe(first!)).fields).toHaveLength(1);
    await result.current.describe(first!);
    expect(describeCatalogue).toHaveBeenCalledTimes(1);

    vi.mocked(describeCatalogue).mockRejectedValueOnce(new Error('gone'));
    expect(await result.current.describe(second!)).toBe(second);
  });

  it('without an answer the editor knows of nothing', async () => {
    vi.mocked(findInCatalogue).mockRejectedValue(new Error('refused'));
    const { result } = render('REGSUM("FIRST", ROW.');
    await waitFor(() => expect(findInCatalogue).toHaveBeenCalled());
    expect(result.current.entries).toEqual([]);
  });
});
