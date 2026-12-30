import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentHeaderPanel } from '@/features/documents/DocumentHeaderPanel';
import { useRequiredHeader } from '@/features/documents/header/headSignals';
import { headSlotRef, useHeaderRow, useHeadSlot } from '@/features/documents/header/headSlots';
import { testTheme } from '@/test/render';

/**
 * F387: "Discussion · History" left the "Document header" row for the status row, though the row was there. One panel took the place of
 * another in one commit (the page is mounted anew when the language changes, its data are in the cache): the new one said "present", and
 * the old one took it back after it. Whoever says something takes back only its own word, and before the next one speaks.
 */
function Seen(): JSX.Element {
  return <output>{`${String(useHeaderRow())} ${String(useRequiredHeader()?.missing ?? 0)} ${useHeadSlot('headerTools')?.id ?? 'none'}`}</output>;
}

const fields = [{ code: 'OPERATOR', dataType: 'String', headerFieldDefId: 1, isRequired: true, label: { values: { en: 'Operator' } }, value: null }];

function page(client: QueryClient, key: string, shown = true): JSX.Element {
  return (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <Seen />
        {shown && <DocumentHeaderPanel key={key} documentId={31} canEdit collapsible />}
        {shown && <div key={`tools-${key}`} id={`tools-${key}`} ref={headSlotRef.headerTools} />}
      </QueryClientProvider>
    </MantineProvider>
  );
}

const settle = (): Promise<void> => act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });
const seen = (): string | null => screen.getByRole('status').textContent;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('F387: the places of the head after one page takes the place of another', () => {
  it('the row, the empty required fields and the place of the buttons are those of the new page, and nothing is left after the last one', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) =>
      new Response(JSON.stringify(String(input).endsWith('/header') ? { fields, version: 'V1' } : null), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } });
    const { rerender } = render(page(client, 'a'));
    await waitFor(() => expect(seen()).toBe('present 1 tools-a'), { timeout: 20_000 });

    rerender(page(client, 'b'));
    await settle();
    expect(seen()).toBe('present 1 tools-b');

    rerender(page(client, 'b', false));
    await settle();
    expect(seen()).toBe('null 0 none');
  }, 60_000);
});
