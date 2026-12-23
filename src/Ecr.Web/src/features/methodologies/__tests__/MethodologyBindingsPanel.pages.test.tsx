import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { MethodologyBindingsPanel } from '../MethodologyContentPanels';

/**
 * perf-methodology-bindings-list: a methodology collects thousands of bindings (every template version keeps its own copies).
 * The panel says how many there are and draws them in portions; the order is the one of the server.
 */
const Strings: Record<string, string> = {
  'methodologies.bindings': 'Bindings',
  'common.shownOf': 'Showing {shown} of {total}',
  'list.allShown': 'All {shown} shown',
  'documents.more': 'Load more',
  'methodologies.bindingSearch': 'Find',
  'methodologies.bindingSearchNone': 'None of {count} contains {text}',
  'methodologies.bindingSearchFound': '{found} of {count} match',
  'methodologies.bindingSearchClear': 'Clear the search',
};

const binding = (n: number): Record<string, unknown> => ({
  id: n,
  tableDefId: 1,
  columnDefId: n,
  methodologyId: 1,
  outputCode: `OUT_${String(n)}`,
  matchJson: '{}',
  isActive: true,
  tableCode: 'T_MAIN',
  tableNameL10n: null,
  columnCode: `C_${String(n)}`,
});

async function show(count: number): Promise<void> {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const body = url.includes('/ui-strings/')
        ? { languageCode: 'en', revision: 1, strings: Strings }
        : Array.from({ length: count }, (_, i) => binding(i + 1));

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MethodologyBindingsPanel methodologyId={1} editable={false} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByText('OUT_1');
}

const outputs = (): string[] =>
  [...document.querySelectorAll('tbody tr')].map((row) => row.children[2]?.textContent ?? '');

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyBindingsPanel: a long list', () => {
  it('draws the first portion, says how many there are, and adds the next one in the same order', async () => {
    // No automatic loading: the button is the way of the keyboard.
    vi.stubGlobal('IntersectionObserver', undefined);
    await show(250);

    expect(outputs()).toHaveLength(100);
    expect(screen.getByText('Showing 100 of 250')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    expect(outputs()).toHaveLength(200);

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    expect(outputs()).toEqual(Array.from({ length: 250 }, (_, i) => `OUT_${String(i + 1)}`));
    expect(screen.getByText('All 250 shown')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  }, 30_000);

  it('finds a binding that stands at the very end, by any column of the row', async () => {
    vi.stubGlobal('IntersectionObserver', undefined);
    await show(250);
    const search = screen.getByRole('searchbox', { name: 'Find' });

    fireEvent.change(search, { target: { value: ' out_250 ' } });
    await waitFor(() => expect(outputs()).toEqual(['OUT_250']));
    fireEvent.change(search, { target: { value: 'c_24' } });
    await waitFor(() => expect(outputs()).toHaveLength(11));

    fireEvent.change(search, { target: { value: 'nothing like it' } });
    expect(await screen.findByText('None of 250 contains nothing like it')).toBeTruthy();
    expect(outputs()).toEqual([]);

    fireEvent.change(search, { target: { value: '' } });
    await waitFor(() => expect(outputs()).toHaveLength(100));
  }, 30_000);

  // A forgotten search must not look like the full list.
  it('a found list says how many of all bindings match and clears the search', async () => {
    vi.stubGlobal('IntersectionObserver', undefined);
    await show(250);
    const search = screen.getByRole('searchbox', { name: 'Find' });
    const footer = (): string => document.querySelector('[data-infinite-status]')?.textContent ?? '';

    fireEvent.change(search, { target: { value: 'c_24' } });
    await waitFor(() => expect(footer()).toBe('11 of 250 match'));

    // More matches than one portion: both numbers.
    fireEvent.change(search, { target: { value: 'out_' } });
    await waitFor(() => expect(footer()).toBe('Showing 100 of 250. 250 of 250 match'));

    fireEvent.change(search, { target: { value: 'nothing like it' } });
    await screen.findByText('None of 250 contains nothing like it');
    fireEvent.click(screen.getByRole('button', { name: 'Clear the search' }));
    await waitFor(() => expect(outputs()).toHaveLength(100));
    expect(footer()).toBe('Showing 100 of 250');
    expect(document.activeElement).toBe(search);
    expect(screen.queryByRole('button', { name: 'Clear the search' })).toBeNull();
  }, 30_000);

  it('draws a short list at once', async () => {
    vi.stubGlobal('IntersectionObserver', undefined);
    await show(3);

    expect(outputs()).toEqual(['OUT_1', 'OUT_2', 'OUT_3']);
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  }, 30_000);
});
